using OriApps.MeetTape.Api;
using OriApps.MeetTape.Audio;
using OriApps.MeetTape.Desktop;
using OriApps.MeetTape.Diagnostics;
using OriApps.MeetTape.Sessions;
using OriApps.MeetTape.Settings;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace OriApps.MeetTape.Processing;

public sealed class ProcessingJobs : IDisposable
{
    private static readonly string[] ProcessingStages = ["prepare", "transcribe", "assemble", "summary"];
    private volatile LoadedConfiguration config;
    private volatile string[] meetingsRoots;
    internal IReadOnlyList<string> MeetingsRoots => meetingsRoots;
    private readonly Func<bool> captureActive;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly ChatApiClient api;
    private readonly LocalTranscriptionClient localAsr;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly Func<long> timestamp;
    private readonly Dictionary<string, (RetryProgress Retry, long ObservedAt, bool CapExpired)> observedRetries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime LastWriteTimeUtc, long Length)> completedSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> blocked = new(StringComparer.OrdinalIgnoreCase);
    private readonly object sessionGate = new();
    private readonly Dictionary<string, (CancellationTokenSource Cancellation, TaskCompletionSource Completion)> activeSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> cancelingSessions = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? cancellation;
    private Task operation = Task.CompletedTask;
    internal Task ExportCompletion { get; private set; } = Task.CompletedTask;
    private volatile bool stopExports;

    public Task Completion => operation;
    public event Action<OperationNotice>? Notice;

    private void Report(string message, NoticeKind kind, Guid? sessionId = null)
    {
        AppDiagnostics.Info("processing", message);
        try { Notice?.Invoke(new(kind, message, sessionId)); }
        catch (Exception) { /* Diagnostics cannot change checkpoint/processing outcomes. */ }
    }

    public ProcessingJobs(LoadedConfiguration config, Func<bool> captureActive,
        HttpClient? http = null, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<ApiSettings, string>? readKey = null,
        Func<DateTimeOffset>? utcNow = null, Func<long>? timestamp = null)
    {
        this.config = config; this.captureActive = captureActive;
        meetingsRoots = [Path.TrimEndingDirectorySeparator(config.MeetingsRoot)];
        ownsHttp = http is null;
        this.http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        this.delay = delay ?? ((duration, token) => Task.Delay(duration, token));
        this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        this.timestamp = timestamp ?? Stopwatch.GetTimestamp;
        api = new(this.http, captureActive, readKey);
        localAsr = new();
    }

    internal ProcessingJobs(LoadedConfiguration config, Func<bool> captureActive, LocalTranscriptionClient local,
        HttpClient? http = null, Func<ApiSettings, string>? readKey = null)
        : this(config, captureActive, http, readKey: readKey)
    {
        localAsr = local;
    }

    internal void ApplyConfiguration(LoadedConfiguration updated)
    {
        string root = Path.TrimEndingDirectorySeparator(updated.MeetingsRoot);
        if (!meetingsRoots.Contains(root, StringComparer.OrdinalIgnoreCase)) meetingsRoots = [.. meetingsRoots, root];
        config = updated;
    }

    private static ProcessingParameters WithCurrentApiSettings(ProcessingParameters saved, LoadedConfiguration current) =>
        saved with
        {
            Transcription = current.Settings.Transcription, Summary = current.Settings.Summary,
            ConfigurationDirectory = current.Directory,
            TranscriptionMode = current.Settings.TranscriptionMode,
            LocalTranscription = current.Settings.LocalTranscription
        };

    public void Start()
    {
        if (!operation.IsCompleted || captureActive()) return;
        operation.GetAwaiter().GetResult();
        cancellation?.Dispose(); cancellation = new();
        var token = cancellation.Token;
        operation = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (string root in meetingsRoots)
                    foreach (var session in SessionStore.Discover(root, completedSessions, Eligible))
                    {
                        token.ThrowIfCancellationRequested();
                        bool unavailable;
                        lock (sessionGate) unavailable = blocked.Contains(session.Directory);
                        if (session.Data is { } data && !unavailable && Eligible(data) && !RetryPending(session.Directory, data))
                            await ProcessSessionAsync(session.Directory, token, data.Id);
                    }
                    await delay(TimeSpan.FromSeconds(1), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                AppDiagnostics.Error("processing", "Discovery", ex);
                Report(AppDiagnostics.UserMessage(ex, "Processing discovery paused; check meeting root and metadata permissions. Restart or resume after fixing storage."), NoticeKind.Error);
            }
        });
    }

    public void PauseAndWait()
    {
        cancellation?.Cancel();
        try { operation.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult(); }
        catch (TimeoutException)
        { throw new AudioPreparationShutdownException("Processing did not stop; new capture remains blocked. Check the process before restarting MeetTape."); }
    }

    public void Resume(string directory)
    {
        PauseAndWait();
        using var lease = SessionStore.AcquireLease(directory);
        var data = SessionStore.Read(directory);
        if (data.RecordingState != RecordingState.Recorded)
            throw new InvalidOperationException("Verify incomplete recording before processing.");
        var stages = new Dictionary<string, StageProgress>(data.Stages);
        foreach (string name in ProcessingStages)
            if (stages.TryGetValue(name, out var stage) && stage.Enabled && stage.Status == StageState.Paused)
                stages[name] = stage with { Status = StageState.Pending };
        // A deliberate Resume starts a new bounded timed-text attempt without altering HTTP retry counts.
        var processing = WithCurrentApiSettings(data.Processing, config) with { MeDisplayName = config.Settings.MeDisplayName };
        var retry = data.Processing.Transcription != processing.Transcription || data.Processing.Summary != processing.Summary
            || data.Processing.TranscriptionMode != processing.TranscriptionMode
            || data.Processing.LocalTranscription != processing.LocalTranscription
            ? null : data.Retry is { InvalidTimedTextFailures: > 0 } invalid
            ? invalid with { InvalidTimedTextFailures = 0, NextAttemptUtc = utcNow() } : data.Retry;
        SessionStore.Save(directory, data with { Stages = stages, JobState = JobState.NotStarted, Error = null,
            Retry = retry, Processing = processing });
        lock (sessionGate) blocked.Remove(directory);
        completedSessions.Remove(directory);
        observedRetries.Remove(directory);
        Report("Job resumed with current API settings; compatible checkpoints retained.", NoticeKind.Information, data.Id);
    }

    public void Cancel(string directory)
    {
        Task completion = Task.CompletedTask;
        lock (sessionGate)
        {
            if (!cancelingSessions.Add(directory))
                throw new InvalidOperationException("Another cancellation or deletion is in progress.");
        }
        try
        {
            lock (sessionGate)
            {
                if (activeSessions.TryGetValue(directory, out var active))
                {
                    completion = active.Completion.Task;
                    active.Cancellation.Cancel();
                }
            }
            try { completion.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult(); }
            catch (TimeoutException)
            { throw new AudioPreparationShutdownException("Processing did not stop; cancellation could not be saved. Check the process before retrying."); }
            using var lease = SessionStore.AcquireLease(directory);
            var data = SessionStore.Read(directory);
            if (data.RecordingState != RecordingState.Recorded)
                throw new InvalidOperationException("Only a finalized recording can have its processing canceled.");
            if (CanCancel(data))
            {
                SessionStore.Save(directory, data with { JobState = JobState.Canceled, Retry = null, Error = null });
                Report("Processing canceled; audio, documents and successful checkpoints retained. Resume explicitly to continue.", NoticeKind.Information, data.Id);
            }
            lock (sessionGate) blocked.Remove(directory);
        }
        catch
        {
            // An unpersisted cancellation must not silently restart API work.
            lock (sessionGate) blocked.Add(directory);
            throw;
        }
        finally { lock (sessionGate) cancelingSessions.Remove(directory); }
    }

    public void RequestSummary(string directory)
    {
        PauseAndWait();
        using var lease = SessionStore.AcquireLease(directory);
        var data = SessionStore.Read(directory);
        if (!HasPublishedTranscription(data))
            throw new InvalidOperationException("Summary requires a complete published transcription.md.");
        if (data.Stages.TryGetValue("summary", out var requested) && requested.Status is StageState.Pending or StageState.Running or StageState.Paused)
            throw new InvalidOperationException("Summary already requested; use Resume for a paused request.");
        if (data.Stages.TryGetValue("summary", out var summary) && summary.Status == StageState.Completed && File.Exists(Path.Combine(directory, "summary.md")))
            throw new InvalidOperationException("Summary already saved; repeated request retains it without a new API call.");
        SessionStore.Save(directory, data with { Stages = new(data.Stages) { ["summary"] = new(true, StageState.Pending) },
            JobState = JobState.NotStarted, Error = null, Processing = WithCurrentApiSettings(data.Processing, config) });
        lock (sessionGate) blocked.Remove(directory);
        completedSessions.Remove(directory);
    }

    internal void RemoveInactiveSession(string directory, Action remove)
    {
        lock (sessionGate)
        {
            if (activeSessions.ContainsKey(directory) || !cancelingSessions.Add(directory))
                throw new InvalidOperationException("Cancel this meeting's processing and wait for it to finish before deleting.");
        }
        try
        {
            remove();
            lock (sessionGate) blocked.Remove(directory);
        }
        finally { lock (sessionGate) cancelingSessions.Remove(directory); }
    }

    public Task ProcessSessionAsync(string directory, CancellationToken token) => ProcessSessionAsync(directory, token, null);

    internal async Task ProcessSessionAsync(string directory, CancellationToken token, Guid? expectedId)
    {
        using var sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sessionGate)
        {
            if (blocked.Contains(directory) || cancelingSessions.Contains(directory) || activeSessions.ContainsKey(directory)) return;
            activeSessions.Add(directory, (sessionCancellation, completion));
        }
        try { await ProcessSessionCoreAsync(directory, sessionCancellation.Token, expectedId); }
        catch (OperationCanceledException) when (sessionCancellation.IsCancellationRequested && !token.IsCancellationRequested) { }
        finally
        {
            lock (sessionGate) activeSessions.Remove(directory);
            completion.TrySetResult();
        }
    }

    private async Task ProcessSessionCoreAsync(string directory, CancellationToken token, Guid? expectedId)
    {
        var currentConfig = config;
        token.ThrowIfCancellationRequested();
        if (captureActive()) return;
        FileStream lease;
        try { lease = SessionStore.AcquireLease(directory); }
        catch (DirectoryNotFoundException) { return; }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnostics.Error("processing", "Acquire lease", ex);
            lock (sessionGate) blocked.Add(directory); Report(AppDiagnostics.UserMessage(ex, "Cannot acquire session lease; processing blocked in this process. Cannot save paused state without an exclusive lease. Check storage permissions."), NoticeKind.Error); return;
        }
        Guid completedId;
        using (lease)
        {
            var data = SessionStore.Read(directory);
            if (expectedId is { } id && data.Id != id) return;
            if (!Eligible(data) || RetryPending(directory, data)) return;
            string stage = "prepare";
            try
            {
                // Pending jobs adopt current API settings. A job already running retains its snapshot.
                var processing = WithCurrentApiSettings(data.Processing, currentConfig);
                if (processing != data.Processing)
                {
                    bool apiChanged = processing.Transcription != data.Processing.Transcription
                        || processing.Summary != data.Processing.Summary
                        || processing.TranscriptionMode != data.Processing.TranscriptionMode
                        || processing.LocalTranscription != data.Processing.LocalTranscription;
                    data = data with { Processing = processing, Retry = apiChanged ? null : data.Retry };
                    SessionStore.Save(directory, data);
                }
                if (!HasPublishedTranscription(data))
                {
                    bool localBatch = data.Processing.TranscriptionMode == TranscriptionMode.LocalBatch;
                    if (localBatch && data.LocalAudio is null)
                    {
                        _ = LocalTranscriptionClient.ModelPath(data.Processing.LocalTranscription, data.Processing.ConfigurationDirectory);
                        _ = LocalTranscriptionClient.RunnerPath(data.Processing.LocalTranscription, data.Processing.ConfigurationDirectory);
                        data = Update(data, stage, StageState.Running);
                        SessionStore.Save(directory, data);
                        var audio = await new LocalAudioChunker(currentConfig.Settings.Capture.FfmpegPath)
                            .PrepareAsync(directory, data, token);
                        try
                        {
                            data = Update(data with { LocalAudio = audio }, stage, StageState.Completed,
                                audio.Chunks.Count, audio.Chunks.Count);
                            SessionStore.Save(directory, data);
                        }
                        catch
                        {
                            AudioTrimmer.DiscardAttempt(directory, audio.RelativeDirectory);
                            throw;
                        }
                    }
                    else if (!localBatch && data.Audio is null)
                    {
                        data = Update(data, stage, StageState.Running);
                        SessionStore.Save(directory, data);
                        var audio = await new AudioChunker(currentConfig.Settings.Capture.FfmpegPath).PrepareAsync(directory, data, token);
                        try
                        {
                            data = Update(data with { Audio = audio }, stage, StageState.Completed, audio.Chunks.Count, audio.Chunks.Count);
                            SessionStore.Save(directory, data);
                        }
                        catch
                        {
                            AudioTrimmer.DiscardAttempt(directory, audio.RelativeDirectory);
                            throw;
                        }
                    }
                    if (localBatch) LocalAudioChunker.ValidateManifest(data);
                    else AudioChunker.ValidateManifest(data);
                    stage = "transcribe";
                    var chunks = (localBatch ? data.LocalAudio : data.Audio)!.Chunks;
                    data = Update(data, stage, StageState.Running, 0, chunks.Count);
                    SessionStore.Save(directory, data);
                    bool localMode = data.Processing.TranscriptionMode == TranscriptionMode.Local;
                    string prompt = localMode || localBatch ? "" : ReadPrompt(data.Processing.Transcription,
                        data.Processing.ConfigurationDirectory, "transcription");
                    string effectiveModel = localMode || localBatch
                        ? await LocalTranscriptionClient.ModelIdentityAsync(data.Processing.LocalTranscription,
                            data.Processing.ConfigurationDirectory, token)
                        : data.Processing.Transcription.Model;
                    int completed = 0;
                    if (localBatch)
                    {
                        completed = await ProcessLocalBatchAsync(directory, data, chunks, effectiveModel,
                            count =>
                            {
                                data = Update(data, stage, StageState.Running, count, chunks.Count);
                                SessionStore.Save(directory, data);
                                Report($"Job {data.Id}: local chunk {count}/{chunks.Count} saved/validated.",
                                    NoticeKind.Information, data.Id);
                            }, token);
                    }
                    else
                    {
                    foreach (var chunk in chunks)
                    {
                        token.ThrowIfCancellationRequested();
                        string promptHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                            localMode ? effectiveModel + ":" + chunk.Source : prompt + ChatApiClient.InstructionFor(chunk.Source))));
                        string checkpoint = ChunkStore.PathFor(directory, chunk.Index);
                        ChunkResult? stored = File.Exists(checkpoint)
                            ? await ChunkStore.ReadAsync(directory, data, chunk, token) : null;
                        bool recovered = false;
                        if (stored is not null && (stored.Model != effectiveModel || stored.PromptSha256 != promptHash))
                        {
                            // Never assemble results from different models/prompts. Keep the old paid result.
                            File.Move(checkpoint, Path.Combine(directory, "chunks",
                                $"{chunk.Index:D4}.superseded-{Guid.NewGuid():N}.json"), overwrite: false);
                            stored = null;
                        }
                        bool saved = stored is not null;
                        ChunkResult result;
                        if (stored is not null) result = stored;
                        else
                        {
                            var rejected = await RecoverRejectedAsync(directory, data, chunk, promptHash, effectiveModel, token);
                            if (rejected is not null)
                            {
                                result = rejected;
                                recovered = true;
                            }
                            else
                            {
                                int attempts = data.Retry?.ChunkIndex == chunk.Index ? data.Retry.Attempts : 0;
                                try
                                {
                                    token.ThrowIfCancellationRequested();
                                    string audioPath = AudioChunker.ResolveProcessed(directory, chunk.RelativePath);
                                    double duration = (chunk.EndFrame - chunk.StartFrame) / (double)AudioChunker.SampleRate;
                                    double ownStart = (chunk.OwnStartFrame - chunk.StartFrame) / (double)AudioChunker.SampleRate;
                                    var reply = localMode
                                        ? await localAsr.TranscribeAsync(data.Processing.LocalTranscription,
                                            data.Processing.ConfigurationDirectory, currentConfig.Settings.Capture.FfmpegPath,
                                            audioPath, chunk.Source, duration, ownStart, token)
                                        : await api.TranscribeAsync(data.Processing.Transcription, prompt,
                                            audioPath, token,
                                            $"session={data.Id}; chunk={chunk.Index}; attempt={Math.Min(attempts + 1, 31)}; source={chunk.Source ?? "stereo"}",
                                            chunk.Source, duration, ownStart);
                                    result = new(data.Id, chunk, reply.AudioSha256, effectiveModel, promptHash, reply.Text);
                                }
                                catch (ChatApiException ex) when (ex.Kind == ApiFailureKind.Transient || ex.EmptyChoices || ex.RetryableInvalidArgument)
                                {
                                    token.ThrowIfCancellationRequested();
                                    attempts = Math.Min(attempts + 1, 30);
                                    if (ex.EmptyChoices && attempts >= 3)
                                        throw new ChatApiException(ApiFailureKind.InvalidResponse,
                                            $"Chunk {chunk.Index}: API returned empty choices after {attempts} attempts; automatic retry stopped. " +
                                            "Check the provider/settings, then Resume; valid earlier chunks are retained.", ex.Status);
                                    if (ex.RetryableInvalidArgument && attempts >= 4)
                                    {
                                        AppDiagnostics.Info("processing", $"Chunk {chunk.Index} HTTP 400 INVALID_ARGUMENT; attempts={attempts}; decision=pause; retry budget exhausted");
                                        throw new ChatApiException(ApiFailureKind.Permanent,
                                            $"Chunk {chunk.Index}: API HTTP 400 INVALID_ARGUMENT after {attempts} attempts; automatic retry stopped. " +
                                            "Check the provider/settings, then Resume; valid earlier chunks are retained.", ex.Status);
                                    }
                                    var backoff = Backoff(attempts, ex.RetryAfter);
                                    AppDiagnostics.Error("processing", $"Transcribe chunk {chunk.Index}; attempt {attempts}; retry in {backoff.TotalSeconds:F0}s", ex);
                                    int invalidFailures = data.Retry?.ChunkIndex == chunk.Index ? data.Retry.InvalidTimedTextFailures : 0;
                                    data = data with { Retry = new(chunk.Index, attempts, utcNow() + backoff, invalidFailures), Error = ex.Message };
                                    SessionStore.Save(directory, data);
                                    Report($"Job {data.Id}: chunk {chunk.Index} API failure; retry in {backoff.TotalSeconds:F0}s. {ex.Message}", NoticeKind.Warning, data.Id);
                                    return; // Leave this session ready for a later pass; process other meetings now.
                                }
                            }
                        }
                        try { TranscriptAssembler.ValidateChunk(result.Text, chunk); }
                        catch (InvalidDataException ex)
                        {
                            string rejected = Path.Combine(directory, "chunks", $"{chunk.Index:D4}.rejected-{Guid.NewGuid():N}.json");
                            if (saved) File.Move(checkpoint, rejected, overwrite: false);
                            else ChunkStore.SaveFile(rejected, result);
                            int invalidFailures = data.Retry?.ChunkIndex == chunk.Index ? data.Retry.InvalidTimedTextFailures : 0;
                            if (!saved && invalidFailures == 0)
                            {
                                int httpAttempts = data.Retry?.ChunkIndex == chunk.Index ? data.Retry.Attempts : 0;
                                var backoff = TimeSpan.FromSeconds(1);
                                data = data with { Retry = new(chunk.Index, httpAttempts, utcNow() + backoff, 1),
                                    Error = $"Chunk {chunk.Index} has invalid timed text; one automatic retry scheduled. {ex.Message}" };
                                SessionStore.Save(directory, data);
                                AppDiagnostics.Error("processing", $"Chunk {chunk.Index} invalid timed text; saved rejected response; one automatic retry scheduled", ex);
                                Report($"Job {data.Id}: chunk {chunk.Index} format invalid; retry once in {backoff.TotalSeconds:F0}s. Earlier chunks retained.",
                                    NoticeKind.Warning, data.Id);
                                return;
                            }
                            throw new ChatApiException(ApiFailureKind.InvalidResponse,
                                $"Chunk {chunk.Index} has invalid timed text. {ex.Message} " +
                                "Response retained in chunks/*.rejected-*.json. Automatic format retry exhausted or saved checkpoint invalid; " +
                                "check the transcription prompt/settings, then Resume to retry this chunk; valid earlier chunks are retained.");
                        }
                        if (!saved)
                        {
                            ChunkStore.Save(directory, result);
                            if (recovered) AppDiagnostics.Info("processing", $"Chunk {chunk.Index} recovered from rejected response without another API request.");
                        }
                        // The flushed chunk checkpoint is authoritative if a crash happens before this metadata save.
                        // Checkpoints before the failing chunk must not reset its accumulated backoff.
                        var remainingRetry = data.Retry is { } retry && retry.ChunkIndex != chunk.Index ? retry : null;
                        data = Update(data with { Retry = remainingRetry, Error = remainingRetry is null ? null : data.Error },
                            stage, StageState.Running, ++completed, chunks.Count);
                        SessionStore.Save(directory, data);
                        Report($"Job {data.Id}: chunk {completed}/{chunks.Count} saved/validated.", NoticeKind.Information, data.Id);
                    }
                    }
                    data = Update(data, stage, StageState.Completed, completed, chunks.Count);
                    SessionStore.Save(directory, data);
                    stage = "assemble";
                    data = Update(data, stage, StageState.Running);
                    SessionStore.Save(directory, data);
                    string hash = await new TranscriptAssembler().BuildAsync(directory, data, token, localBatch);
                    data = Update(data with { TranscriptSha256 = hash }, stage, StageState.Completed);
                    if (!SummaryRequested(data)) data = data with { JobState = JobState.Completed };
                    SessionStore.Save(directory, data);
                    Report($"Job {data.Id}: complete transcription.md saved.", NoticeKind.Information, data.Id);
                }
                if (SummaryRequested(data))
                {
                    stage = "summary";
                    data = Update(data, stage, StageState.Running);
                    SessionStore.Save(directory, data);
                    if (!await GenerateSummaryAsync(directory, data, token)) return;
                    data = Update(data with { Retry = null, Error = null }, stage, StageState.Completed);
                    Report($"Job {data.Id}: requested summary.md saved.", NoticeKind.Information, data.Id);
                }
                if (data.JobState != JobState.Completed)
                    SessionStore.Save(directory, data with { JobState = JobState.Completed });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                SavePause(directory, data, stage, StageState.Pending, "Processing deferred for capture/exit; saved chunks retained.", permanent: false);
                return;
            }
            catch (Exception ex) when (ex is ChatApiException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException
                || ex is InvalidOperationException and not AudioPreparationShutdownException)
            {
                AppDiagnostics.Error("processing", $"Session {data.Id}; {stage}", ex);
                lock (sessionGate) blocked.Add(directory);
                SavePause(directory, data, stage, StageState.Paused,
                    AppDiagnostics.UserMessage(ex, "Processing paused; check selected audio, saved chunks, FFmpeg, metadata and filesystem."), permanent: true);
                return;
            }

            completedId = data.Id;
        }
        QueueExport(directory, completedId);
    }

    private void QueueExport(string directory, Guid id)
    {
        var current = config;
        if (!current.Settings.AutoExportToObsidian || current.ObsidianExportFolder is not { } folder) return;

        // Serialize output without holding a session lease or joining vault I/O when capture starts.
        lock (sessionGate)
        {
            ExportCompletion = ExportCompletion.ContinueWith(_ =>
            {
                var latest = config;
                if (stopExports || !latest.Settings.AutoExportToObsidian || latest.ObsidianExportFolder != folder) return;
                if (ObsidianExport.Write(folder, directory, id) == ExportResult.Failed && !stopExports)
                    Report("Meeting saved. Obsidian export failed. Check the folder and retry with Export All.", NoticeKind.Warning);
            }, TaskScheduler.Default);
        }
    }

    public static TimeSpan Backoff(int attempts, TimeSpan? retryAfter = null)
    {
        double seconds = Math.Pow(2, Math.Clamp(attempts - 1, 0, 9));
        if (retryAfter is { } hint) seconds = Math.Max(seconds, hint.TotalSeconds);
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 300));
    }

    internal static bool DocumentsReady(SessionData data) =>
        data.JobState is JobState.Running or JobState.Completed && HasPublishedTranscription(data)
        && data.Stages.GetValueOrDefault("summary")?.Status is null or StageState.Disabled or StageState.AwaitingRequest or StageState.Completed;

    internal static bool Eligible(SessionData data) => data.RecordingState == RecordingState.Recorded && data.JobState is not (JobState.Paused or JobState.Canceled)
        && data.Stages.TryGetValue("transcribe", out var transcribe) && transcribe.Enabled
        && (transcribe.Status != StageState.Completed || !data.Stages.TryGetValue("assemble", out var assemble) || assemble.Status != StageState.Completed
            || SummaryRequested(data) || data.JobState == JobState.Running && DocumentsReady(data))
        && (!data.Stages.TryGetValue("trim", out var trim) || !trim.Enabled || trim.Status == StageState.Completed);

    internal static bool CanCancel(SessionData data) => data.RecordingState == RecordingState.Recorded && data.JobState != JobState.Canceled
        && data.Stages.Values.Any(stage => stage.Enabled && stage.Status is StageState.Pending or StageState.AwaitingUser or StageState.Running or StageState.Paused);

    internal static bool CanResume(SessionData data) => data.RecordingState == RecordingState.Recorded && data.JobState is JobState.Paused or JobState.Canceled
        && data.Stages.TryGetValue("transcribe", out var transcribe) && transcribe.Enabled
        && (!data.Stages.TryGetValue("trim", out var trim) || !trim.Enabled || trim.Status == StageState.Completed)
        && ProcessingStages.Any(name => data.Stages.TryGetValue(name, out var stage) && stage.Enabled
            && (stage.Status == StageState.Paused || data.JobState == JobState.Canceled && stage.Status is StageState.Pending or StageState.Running));

    internal static bool HasPublishedTranscription(SessionData data) => data.RecordingState == RecordingState.Recorded
        && data.Stages.TryGetValue("transcribe", out var transcribe) && transcribe.Status == StageState.Completed
        && (data.Audio is { } cloud && transcribe.CompletedChunks == cloud.Chunks.Count
            || data.LocalAudio is { } local && transcribe.CompletedChunks == local.Chunks.Count)
        && data.Stages.TryGetValue("assemble", out var assemble) && assemble.Status == StageState.Completed && data.TranscriptSha256 is not null;

    private bool RetryPending(string directory, SessionData data)
    {
        var current = config;
        if (data.Processing.Transcription != current.Settings.Transcription
            || data.Processing.Summary != current.Settings.Summary
            || data.Processing.TranscriptionMode != current.Settings.TranscriptionMode
            || data.Processing.LocalTranscription != current.Settings.LocalTranscription)
        {
            observedRetries.Remove(directory);
            return false; // A different provider/model must not inherit the old API backoff.
        }
        // A successful checkpoint is authoritative even when the last saved retry deadline is still future.
        if (data.Retry is not { } retry || (retry.ChunkIndex == 0 ? File.Exists(Path.Combine(directory, "summary.json"))
            : File.Exists(ChunkStore.PathFor(directory, retry.ChunkIndex))) || retry.NextAttemptUtc <= utcNow())
        {
            observedRetries.Remove(directory);
            return false;
        }
        if (!observedRetries.TryGetValue(directory, out var observed) || observed.Retry != retry)
        {
            observed = (retry, timestamp(), false);
            observedRetries[directory] = observed;
        }
        if (observed.CapExpired) return false;
        // Wall-clock corrections can move the persisted UTC deadline far away. Do not wait more than
        // five minutes of monotonic time per process.
        if (Stopwatch.GetElapsedTime(observed.ObservedAt, timestamp()) < TimeSpan.FromMinutes(5)) return true;
        observedRetries[directory] = (retry, observed.ObservedAt, true);
        return false;
    }

    private void SavePause(string directory, SessionData data, string stage, StageState state, string diagnostic, bool permanent)
    {
        try { data = SessionStore.Read(directory); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { }
        try { SessionStore.Save(directory, (data.Stages.ContainsKey(stage) ? Update(data, stage, state) : data)
            with { JobState = permanent ? JobState.Paused : JobState.NotStarted, Error = diagnostic }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnostics.Error("processing", "Save paused checkpoint", ex);
            lock (sessionGate) blocked.Add(directory); diagnostic += " Cannot save paused state; prior disk state retained, session blocked in this process.";
        }
        Report($"Job {data.Id}: {diagnostic}", permanent ? NoticeKind.Error : NoticeKind.Warning, data.Id);
    }

    private static SessionData Update(SessionData data, string stage, StageState state, int? completed = null, int? total = null)
    {
        var stages = new Dictionary<string, StageProgress>(data.Stages);
        if (!stages.TryGetValue(stage, out var progress)) throw new InvalidDataException("Required processing stage is missing.");
        stages[stage] = progress with { Status = state, CompletedChunks = completed ?? progress.CompletedChunks, TotalChunks = total ?? progress.TotalChunks };
        return data with { Stages = stages, JobState = JobState.Running };
    }

    private async Task<int> ProcessLocalBatchAsync(string directory, SessionData data, IReadOnlyList<AudioChunk> chunks,
        string effectiveModel, Action<int> saved, CancellationToken token)
    {
        int completed = 0;
        var missing = new List<LocalTranscriptionClient.BatchInput>();
        foreach (var chunk in chunks)
        {
            token.ThrowIfCancellationRequested();
            string promptHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                effectiveModel + ":" + chunk.Source)));
            string checkpoint = ChunkStore.PathFor(directory, chunk.Index, localBatch: true);
            ChunkResult? stored = File.Exists(checkpoint)
                ? await ChunkStore.ReadAsync(directory, data, chunk, token, localBatch: true) : null;
            if (stored is not null && (stored.Model != effectiveModel || stored.PromptSha256 != promptHash))
            {
                File.Move(checkpoint, Path.Combine(directory, "chunks", "local",
                    $"{chunk.Index:D4}.superseded-{Guid.NewGuid():N}.json"), overwrite: false);
                stored = null;
            }
            if (stored is not null)
            {
                TranscriptAssembler.ValidateChunk(stored.Text, chunk);
                saved(++completed);
            }
            else
                missing.Add(new(chunk, AudioChunker.ResolveProcessed(directory, chunk.RelativePath)));
        }
        await localAsr.TranscribeBatchAsync(data.Processing.LocalTranscription, data.Processing.ConfigurationDirectory,
            missing, (chunk, reply) =>
            {
                token.ThrowIfCancellationRequested();
                string promptHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    effectiveModel + ":" + chunk.Source)));
                var result = new ChunkResult(data.Id, chunk, reply.AudioSha256, effectiveModel, promptHash, reply.Text);
                try { TranscriptAssembler.ValidateChunk(result.Text, chunk); }
                catch (InvalidDataException)
                {
                    string rejected = Path.Combine(directory, "chunks", "local",
                        $"{chunk.Index:D4}.rejected-{Guid.NewGuid():N}.json");
                    ChunkStore.SaveFile(rejected, result);
                    throw;
                }
                ChunkStore.Save(directory, result, localBatch: true);
                saved(++completed);
                return Task.CompletedTask;
            }, token);
        return completed;
    }

    private static bool SummaryRequested(SessionData data) => data.Stages.TryGetValue("summary", out var stage)
        && stage.Enabled && stage.Status is StageState.Pending or StageState.Running;

    private string ReadPrompt(ApiSettings settings, string directory, string stage)
    {
        try { return (config with { Directory = directory }).ReadPrompt(settings, stage); }
        catch (InvalidDataException ex)
        { throw new ChatApiException(ApiFailureKind.Configuration, ex.Message + " No request made."); }
    }

    private static async Task<ChunkResult?> RecoverRejectedAsync(string directory, SessionData data,
        AudioChunk chunk, string promptHash, string effectiveModel, CancellationToken token)
    {
        string folder = Path.Combine(directory, "chunks");
        if (!Directory.Exists(folder)) return null;
        foreach (string path in Directory.EnumerateFiles(folder, $"{chunk.Index:D4}.rejected-*.json")
                     .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var result = await ChunkStore.ReadValidatedAsync(path, directory, data, chunk, token);
                if (result.Model != effectiveModel || result.PromptSha256 != promptHash) continue;
                TranscriptAssembler.ValidateChunk(result.Text, chunk);
                return result;
            }
            catch (InvalidDataException) { /* Incompatible or malformed responses remain available for diagnosis. */ }
        }
        return null;
    }

    private async Task<bool> GenerateSummaryAsync(string directory, SessionData data, CancellationToken token)
    {
        await using var file = new FileStream(Path.Combine(directory, "transcription.md"), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > 2 * 1024 * 1024) throw new InvalidDataException("Transcript exceeds 2 MiB; Summary paused without automatic truncation.");
        byte[] bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != data.TranscriptSha256)
            throw new InvalidDataException("Transcript changed; Summary paused.");
        string checkpoint = Path.Combine(directory, "summary.json");
        string prompt = ReadPrompt(data.Processing.Summary, data.Processing.ConfigurationDirectory, "summary");
        string promptHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)));
        SummaryResult? result;
        if (File.Exists(checkpoint)) result = await ChunkStore.ReadFileAsync<SummaryResult>(checkpoint, token);
        else result = null;
        if (result is not null && (result.Model != data.Processing.Summary.Model || result.PromptSha256 != promptHash))
        {
            File.Move(checkpoint, Path.Combine(directory, $"summary.superseded-{Guid.NewGuid():N}.json"), overwrite: false);
            result = null;
        }
        if (result is null && !File.Exists(checkpoint))
        {
            string transcript = Encoding.UTF8.GetString(bytes);
            int attempts = data.Retry?.ChunkIndex == 0 ? data.Retry.Attempts : 0;
            try
            {
                string text = await api.SummarizeAsync(data.Processing.Summary, prompt, transcript, token,
                    $"session={data.Id}; attempt={Math.Min(attempts + 1, 31)}");
                result = new(data.Id, data.TranscriptSha256!, data.Processing.Summary.Model,
                    promptHash, text);
                ChunkStore.SaveFile(checkpoint, result);
            }
            catch (ChatApiException ex) when (ex.Kind == ApiFailureKind.Transient)
            {
                AppDiagnostics.Error("processing", $"Session {data.Id}; Summary retry", ex);
                token.ThrowIfCancellationRequested();
                var backoff = Backoff(attempts = Math.Min(attempts + 1, 30), ex.RetryAfter);
                data = data with { Retry = new(0, attempts, utcNow() + backoff), Error = ex.Message };
                SessionStore.Save(directory, data);
                Report($"Job {data.Id}: Summary transient failure; retry in {backoff.TotalSeconds:F0}s. {ex.Message}", NoticeKind.Warning, data.Id);
                return false;
            }
        }
        if (result is null || result.SessionId != data.Id || result.TranscriptSha256 != data.TranscriptSha256
            || string.IsNullOrWhiteSpace(result.Text) || string.IsNullOrWhiteSpace(result.Model) || string.IsNullOrWhiteSpace(result.PromptSha256))
            throw new InvalidDataException("Saved Summary checkpoint is invalid/mismatched; it will not be resent automatically.");
        string temporary = Path.Combine(directory, ".summary-" + Guid.NewGuid().ToString("N") + ".tmp");
        string target = Path.Combine(directory, "summary.md");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] content = Encoding.UTF8.GetBytes(result.Text.TrimEnd() + "\n");
                await stream.WriteAsync(content, token); stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            if (File.Exists(target))
            {
                if (await TranscriptAssembler.HashAsync(target, token) != await TranscriptAssembler.HashAsync(temporary, token))
                    throw new InvalidDataException("Existing summary.md differs; preserve/rename it before resuming. Refusing overwrite.");
            }
            else File.Move(temporary, target, overwrite: false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return true;
    }

    public void Dispose()
    {
        PauseAndWait();
        if (!ExportCompletion.Wait(TimeSpan.FromSeconds(2))) stopExports = true;
        cancellation?.Dispose();
        if (ownsHttp) http.Dispose();
    }
}

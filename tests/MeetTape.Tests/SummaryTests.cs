using System.Net;
using System.Text.Json;

namespace MeetTape.Tests;

public sealed class SummaryTests : IDisposable
{
    [Fact]
    public async Task RenamedMeetingCanRequestSummaryWithoutChangingTranscriptOrIdentity()
    {
        var (directory, config) = await SessionAsync();
        var data = SessionStore.Read(directory);
        byte[] transcript = File.ReadAllBytes(Path.Combine(directory, "transcription.md"));
        string named = PostRecordingWorkflow.SetTitle(directory, data.Title ?? "");
        config = config with { Settings = config.Settings with { Summary = config.Settings.Summary with
            { PromptFile = Path.Combine(named, "summary-prompt.md") } } };
        using var handler = new Handler((_, _) => Task.FromResult(Reply()));
        using var http = new HttpClient(handler);
        using var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "fixture-key");
        jobs.RequestSummary(named);
        await jobs.ProcessSessionAsync(named, default);
        Assert.Equal(1, handler.Calls);
        Assert.True(File.Exists(Path.Combine(named, "summary.md")));
        Assert.Equal(transcript, File.ReadAllBytes(Path.Combine(named, "transcription.md")));
        Assert.Equal(data.Id, SessionStore.Read(named).Id);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task PendingSummaryArchivesCheckpointFromPreviousModelAndUsesCurrentSettings()
    {
        var (directory, config) = await SessionAsync();
        var data = SessionStore.Read(directory);
        string checkpoint = Path.Combine(directory, "summary.json");
        ChunkStore.SaveFile(checkpoint, new SummaryResult(data.Id, data.TranscriptSha256!,
            "previous-model", "previous-prompt", "Previous summary."));
        byte[] previous = File.ReadAllBytes(checkpoint);
        using var handler = new Handler(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            Assert.Equal("summary-model", body.RootElement.GetProperty("model").GetString());
            return Reply();
        });
        using var http = new HttpClient(handler);
        using var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "fixture-key");

        jobs.RequestSummary(directory);
        await jobs.ProcessSessionAsync(directory, default);

        Assert.Equal(JobState.Completed, SessionStore.Read(directory).JobState);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(previous, File.ReadAllBytes(Assert.Single(Directory.GetFiles(directory, "summary.superseded-*.json"))));
        Assert.Contains("Retry after 300 seconds.", File.ReadAllText(Path.Combine(directory, "summary.md")));
    }

    private readonly TranscriptTests fixture = new();
    private static HttpResponseMessage Reply(int status = 200) => new((HttpStatusCode)status)
        { Content = new StringContent(status == 200 ? "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"# Decisions\\n- Retry after 300 seconds.\"}}]}" : "private error") };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualSummaryWorksRegardlessOfAutomaticSettingWithoutStartingHistoricalSummaries(bool automatic)
    {
        var (directory, config) = await SessionAsync();
        config = config with { Settings = config.Settings with { Stages = config.Settings.Stages with { Summary = automatic } } };
        using var handler = new Handler((_, _) => Task.FromResult(Reply()));
        using var http = new HttpClient(handler);
        using var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "fixture-key");
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(0, handler.Calls);
        jobs.RequestSummary(directory);
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(1, handler.Calls);
        Assert.True(File.Exists(Path.Combine(directory, "summary.md")));
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(StageState.Pending)]
    [InlineData(StageState.Running)]
    [InlineData(StageState.Paused)]
    public async Task ExistingSummaryRequestCannotBeReplacedByAnotherManualRequest(StageState state)
    {
        var (directory, config) = await SessionAsync();
        var data = SessionStore.Read(directory);
        SessionStore.Save(directory, data with { Stages = new(data.Stages) { ["summary"] = new(true, state) } });
        using var handler = new Handler((_, _) => Task.FromResult(Reply()));
        using var http = new HttpClient(handler);
        using var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "fixture-key");
        Assert.Throws<InvalidOperationException>(() => jobs.RequestSummary(directory));
        Assert.Equal(state, SessionStore.Read(directory).Stages["summary"].Status);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistedAutomaticSummaryRunsOnlyAfterPublicationAndResumeReusesTranscript(bool apiFailure)
    {
        string directory = fixture.Prepare(["[00:00] Me: technical details"], 120);
        string prompt = Path.Combine(directory, "automatic-summary-prompt.md");
        File.WriteAllText(prompt, "automatic-summary-prompt");
        string example = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../config.example.json"));
        var config = ConfigurationLoader.Load(example);
        var data = SessionStore.Read(directory);
        string transcriptHash = await new TranscriptAssembler().BuildAsync(directory, data, default);
        var summarySettings = config.Settings.Summary with { Model = "summary-model", PromptFile = prompt };
        string folder = Path.Combine(directory, "vault");
        config = config with { Settings = config.Settings with { Summary = summarySettings,
            ObsidianExportFolder = folder, AutoExportToObsidian = true } };
        SessionStore.Save(directory, data with
        {
            TranscriptSha256 = transcriptHash,
            Stages = new(data.Stages) { ["assemble"] = new(true, StageState.Completed),
                ["summary"] = new(true, StageState.Pending) },
            Processing = data.Processing with { Summary = summarySettings }
        });
        using var rejected = new Handler(async (request, token) =>
        {
            Assert.True(ProcessingJobs.HasPublishedTranscription(SessionStore.Read(directory)));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            Assert.Equal("summary-model", body.RootElement.GetProperty("model").GetString());
            Assert.Equal("automatic-summary-prompt", body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
            return Reply(apiFailure ? 403 : 200);
        });
        using (var http = new HttpClient(rejected))
        using (var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "fixture-key"))
            await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(1, rejected.Calls);
        Assert.Equal(!apiFailure, Directory.Exists(folder));
        if (!apiFailure)
        {
            Assert.True(File.Exists(Path.Combine(directory, "summary.md")));
            Assert.Equal(JobState.Completed, SessionStore.Read(directory).JobState);
            using var noRepeat = new Handler((_, _) => throw new Exception("Paid Summary must not be requested again"));
            using var noRepeatHttp = new HttpClient(noRepeat);
            using var restarted = new ProcessingJobs(config, () => false, noRepeatHttp, readKey: _ => "fixture-key");
            await restarted.ProcessSessionAsync(directory, default);
            File.Delete(Path.Combine(directory, "summary.md"));
            restarted.RequestSummary(directory);
            await restarted.ProcessSessionAsync(directory, default);
            Assert.True(File.Exists(Path.Combine(directory, "summary.md")));
            Assert.Equal(0, noRepeat.Calls);
            return;
        }
        Assert.Equal(StageState.Paused, SessionStore.Read(directory).Stages["summary"].Status);
        byte[] transcript = File.ReadAllBytes(Path.Combine(directory, "transcription.md"));
        using var success = new Handler((_, _) => Task.FromResult(Reply()));
        using var client = new HttpClient(success);
        using var resumed = new ProcessingJobs(config, () => false, client, readKey: _ => "fixture-key");
        resumed.Resume(directory);
        await resumed.ProcessSessionAsync(directory, default);
        await resumed.ProcessSessionAsync(directory, default);
        await resumed.ExportCompletion;
        string note = File.ReadAllText(Assert.Single(Directory.GetFiles(folder, "*", SearchOption.AllDirectories)));
        Assert.Contains("## Summary", note);
        Assert.Contains(File.ReadAllText(Path.Combine(directory, "summary.md")), note);
        Assert.EndsWith(File.ReadAllText(Path.Combine(directory, "transcription.md")), note);
        Assert.Equal(1, success.Calls);
        Assert.True(File.Exists(Path.Combine(directory, "summary.md")));
        Assert.Equal(transcript, File.ReadAllBytes(Path.Combine(directory, "transcription.md")));
    }

    [Fact]
    public async Task OnlyExplicitRequestUsesSeparateModelPromptAndPreservesTranscriptAndRepeatedResult()
    {
        var (directory, config) = await SessionAsync();
        byte[] original = File.ReadAllBytes(Path.Combine(directory, "transcription.md"));
        using var handler = new Handler(async (request, token) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            Assert.Equal("summary-model", body.RootElement.GetProperty("model").GetString());
            var messages = body.RootElement.GetProperty("messages");
            Assert.Equal("system", messages[0].GetProperty("role").GetString());
            Assert.Equal("summary-prompt", messages[0].GetProperty("content").GetString());
            Assert.Contains("Full transcript", messages[1].GetProperty("content").GetString());
            return Reply();
        });
        using var http = new HttpClient(handler);
        using var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "summary-key");
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(0, handler.Calls);
        jobs.RequestSummary(directory);
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(1, handler.Calls);
        Assert.Contains("Retry after 300 seconds.", File.ReadAllText(Path.Combine(directory, "summary.md")));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(directory, "transcription.md")));
        Assert.Equal(StageState.Completed, SessionStore.Read(directory).Stages["summary"].Status);
        Assert.Throws<InvalidOperationException>(() => jobs.RequestSummary(directory));
        Assert.Equal(1, handler.Calls);
        File.Delete(Path.Combine(directory, "summary.md"));
        jobs.RequestSummary(directory);
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(1, handler.Calls);
        Assert.True(File.Exists(Path.Combine(directory, "summary.md")));
    }

    [Fact]
    public async Task IncompleteTranscriptCannotRequestSummary()
    {
        var (directory, config) = await SessionAsync();
        using var handler = new Handler((_, _) => Task.FromResult(Reply()));
        using var http = new HttpClient(handler);
        var data = SessionStore.Read(directory);
        SessionStore.Save(directory, data with { Stages = new(data.Stages) { ["transcribe"] = new(true, StageState.Pending) } });
        using var incomplete = new ProcessingJobs(config, () => false, http, readKey: _ => "key");
        Assert.Throws<InvalidOperationException>(() => incomplete.RequestSummary(directory));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task PublishedTranscriptSummaryDoesNotReadAudioOrReassembleAndCanResumeAfterApiFailure()
    {
        var (directory, config) = await SessionAsync();
        var data = SessionStore.Read(directory);
        string transcriptPath = Path.Combine(directory, "transcription.md");
        byte[] transcript = File.ReadAllBytes(transcriptPath);
        DateTime written = File.GetLastWriteTimeUtc(transcriptPath);
        byte[] original = File.ReadAllBytes(Path.Combine(directory, "me.mp3"));
        Directory.Delete(Path.Combine(directory, data.Audio!.RelativeDirectory), recursive: true);
        using var checkpointLock = new FileStream(ChunkStore.PathFor(directory, 1), FileMode.Open, FileAccess.Read, FileShare.None);
        using var handler = new Handler((_, _) => Task.FromResult(Reply(403)));
        using (var http = new HttpClient(handler))
        using (var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "key"))
        {
            jobs.RequestSummary(directory);
            await jobs.ProcessSessionAsync(directory, default);
        }
        Assert.Equal(1, handler.Calls);
        Assert.Equal(StageState.Paused, SessionStore.Read(directory).Stages["summary"].Status);
        using var success = new Handler((_, _) => Task.FromResult(Reply()));
        using var client = new HttpClient(success);
        using var resumed = new ProcessingJobs(config, () => false, client, readKey: _ => "key");
        resumed.Resume(directory);
        await resumed.ProcessSessionAsync(directory, default);
        Assert.Equal(1, success.Calls);
        Assert.Equal(JobState.Completed, SessionStore.Read(directory).JobState);
        Assert.Equal(transcript, File.ReadAllBytes(transcriptPath));
        Assert.Equal(written, File.GetLastWriteTimeUtc(transcriptPath));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(directory, "me.mp3")));
        Assert.Empty(Directory.GetFiles(directory, ".transcription-*.tmp"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ChangedOrMissingPublishedTranscriptPausesSummaryWithoutRequests(bool missing, bool cachedSummary)
    {
        var (directory, config) = await SessionAsync();
        if (cachedSummary)
        {
            using var success = new Handler((_, _) => Task.FromResult(Reply()));
            using var client = new HttpClient(success);
            using var completed = new ProcessingJobs(config, () => false, client, readKey: _ => "key");
            completed.RequestSummary(directory);
            await completed.ProcessSessionAsync(directory, default);
            File.Delete(Path.Combine(directory, "summary.md"));
        }
        string path = Path.Combine(directory, "transcription.md");
        if (missing) File.Delete(path); else File.WriteAllText(path, "changed user document");
        using var handler = new Handler((_, _) => throw new Exception("Invalid transcript must never be sent"));
        using var http = new HttpClient(handler);
        using var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "key");
        jobs.RequestSummary(directory);
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(0, handler.Calls);
        Assert.Equal(JobState.Paused, SessionStore.Read(directory).JobState);
        Assert.Equal(StageState.Paused, SessionStore.Read(directory).Stages["summary"].Status);
        Assert.False(File.Exists(Path.Combine(directory, "summary.md")));
        if (missing) Assert.False(File.Exists(path)); else Assert.Equal("changed user document", File.ReadAllText(path));
    }

    [Fact]
    public async Task TooLongInputAndCaptureAreRejectedBeforeRequest()
    {
        var (_, config) = await SessionAsync();
        using var handler = new Handler((_, _) => Task.FromResult(Reply()));
        using var http = new HttpClient(handler);
        var failure = await Assert.ThrowsAsync<ChatApiException>(() => new ChatApiClient(http, () => false, _ => "key")
            .SummarizeAsync(config.Settings.Summary, "prompt", new string('x', 2 * 1024 * 1024 + 1), default));
        Assert.Equal(ApiFailureKind.Permanent, failure.Kind);
        await Assert.ThrowsAsync<OperationCanceledException>(() => new ChatApiClient(http, () => true, _ => "key")
            .SummarizeAsync(config.Settings.Summary, "prompt", "transcript", default));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task TransientSummaryRetriesAndPermanentFailurePausesWithoutChangingTranscript()
    {
        var (directory, config) = await SessionAsync();
        var now = DateTimeOffset.UtcNow;
        int calls = 0;
        using var handler = new Handler((_, _) => Task.FromResult(Reply(++calls <= 2 ? 503 : 403)));
        using var http = new HttpClient(handler);
        using var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "key", utcNow: () => now);
        string hash = SessionStore.Read(directory).TranscriptSha256!;
        jobs.RequestSummary(directory);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            await jobs.ProcessSessionAsync(directory, default);
            var retry = Assert.IsType<RetryProgress>(SessionStore.Read(directory).Retry);
            Assert.Equal(0, retry.ChunkIndex);
            Assert.Equal(attempt, retry.Attempts);
            Assert.Equal(Math.Pow(2, attempt - 1), (retry.NextAttemptUtc - now).TotalSeconds);
            await jobs.ProcessSessionAsync(directory, default);
            Assert.Equal(attempt, handler.Calls);
            now = retry.NextAttemptUtc;
        }
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(3, handler.Calls);
        Assert.Equal(JobState.Paused, SessionStore.Read(directory).JobState);
        Assert.Equal(StageState.Paused, SessionStore.Read(directory).Stages["summary"].Status);
        Assert.False(File.Exists(Path.Combine(directory, "summary.md")));
        Assert.Equal(hash, SessionStore.Read(directory).TranscriptSha256);
    }

    [Fact]
    public async Task PublicationFaultKeepsPaidResultAndResumeUsesItWithoutAnotherRequest()
    {
        var (directory, config) = await SessionAsync();
        string target = Path.Combine(directory, "summary.md");
        File.WriteAllText(target, "user notes");
        using var handler = new Handler((_, _) => Task.FromResult(Reply()));
        using var http = new HttpClient(handler);
        using var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "key");
        jobs.RequestSummary(directory);
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(JobState.Paused, SessionStore.Read(directory).JobState);
        Assert.Equal("user notes", File.ReadAllText(target));
        Assert.True(File.Exists(Path.Combine(directory, "summary.json")));
        File.Move(target, target + ".user-backup");
        jobs.Resume(directory);
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(StageState.Completed, SessionStore.Read(directory).Stages["summary"].Status);
    }

    [Fact]
    public async Task DeferredSummaryBackoffSurvivesRestartAndTruncatedSummaryNeverCompletes()
    {
        var (directory, config) = await SessionAsync();
        var now = DateTimeOffset.UtcNow;
        using var transient = new Handler((_, _) => Task.FromResult(Reply(503)));
        using (var http = new HttpClient(transient))
        using (var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "key", utcNow: () => now))
        { jobs.RequestSummary(directory); await jobs.ProcessSessionAsync(directory, default); }
        var retry = Assert.IsType<RetryProgress>(SessionStore.Read(directory).Retry);
        Assert.Equal(0, retry.ChunkIndex);
        Assert.Equal(StageState.Running, SessionStore.Read(directory).Stages["summary"].Status);
        using var incomplete = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"content\":\"partial\"}}]}") }));
        using var nextHttp = new HttpClient(incomplete);
        using var restarted = new ProcessingJobs(config, () => false, nextHttp, readKey: _ => "key", utcNow: () => now);
        await restarted.ProcessSessionAsync(directory, default);
        Assert.Equal(0, incomplete.Calls); // Persisted retry deadline still applies after restart.
        now = retry.NextAttemptUtc;
        await restarted.ProcessSessionAsync(directory, default);
        Assert.Equal(1, incomplete.Calls);
        Assert.Equal(StageState.Paused, SessionStore.Read(directory).Stages["summary"].Status);
        Assert.False(File.Exists(Path.Combine(directory, "summary.md")));
    }

    [Fact]
    public async Task CancelSummaryStopsOnlyItsRequestAndResumeKeepsPublishedTranscript()
    {
        var (directory, config) = await SessionAsync();
        byte[] transcript = File.ReadAllBytes(Path.Combine(directory, "transcription.md"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Reply();
        });
        using var http = new HttpClient(handler);
        using (var jobs = new ProcessingJobs(config, () => false, http, readKey: _ => "test-key"))
        {
            jobs.RequestSummary(directory);
            Task operation = jobs.ProcessSessionAsync(directory, default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() => jobs.Cancel(directory));
            await operation;
            Assert.Equal(JobState.Canceled, SessionStore.Read(directory).JobState);
            Assert.True(ProcessingJobs.CanResume(SessionStore.Read(directory)));
            Assert.Equal(transcript, File.ReadAllBytes(Path.Combine(directory, "transcription.md")));
        }
        using var remaining = new Handler((_, _) => Task.FromResult(Reply()));
        using var nextHttp = new HttpClient(remaining);
        using var restarted = new ProcessingJobs(config, () => false, nextHttp, readKey: _ => "test-key");
        await restarted.ProcessSessionAsync(directory, default);
        Assert.Equal(0, remaining.Calls);
        restarted.Resume(directory);
        await restarted.ProcessSessionAsync(directory, default);
        Assert.Equal(1, remaining.Calls);
        Assert.Equal(JobState.Completed, SessionStore.Read(directory).JobState);
        Assert.Equal(transcript, File.ReadAllBytes(Path.Combine(directory, "transcription.md")));
    }

    [Fact]
    public async Task ObsidianExportAllIsolatesFailuresAndNeverReplacesExistingNotes()
    {
        var (directory, _) = await SessionAsync();
        string folder = Path.Combine(directory, "vault");
        var data = SessionStore.Read(directory);
        const string title = "Тема: \"IT\" / тест";
        MeetingLibraryMetadata.SaveTitle(directory, data.Id, title);
        MeetingLibraryMetadata.SaveTags(directory, data.Id, ["#тег", "yes"]);
        var ready = new StoredSession(directory, data, true, true, null);
        string waiting = fixture.Prepare(["[00:00] Me: waiting"], 120);
        var pending = ready with { Directory = waiting, Data = SessionStore.Read(waiting) };
        var broken = ready with { Directory = Path.Combine(directory, "missing") };
        Assert.Equal((1, 1, 1), ObsidianExport.All(folder, [broken, pending, ready]));
        var local = data.StartedAtUtc.ToLocalTime();
        string path = Assert.Single(Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(folder, $"{local:yyyy}", $"{local:MM}", $"{local:yyyy-MM-dd HH-mm} Тема_ _IT_ _ тест.md"), path);
        string note = File.ReadAllText(path);
        Assert.Contains($"title: {JsonSerializer.Serialize(title)}", note);
        Assert.Contains($"meetingId: {data.Id}", note);
        Assert.Contains($"tags: {JsonSerializer.Serialize(MeetingLibraryMetadata.Read(directory).Tags)}", note);
        Assert.Contains($"# {title}", note);
        Assert.EndsWith(File.ReadAllText(Path.Combine(directory, "transcription.md")), note);
        File.WriteAllText(path, "personal note");
        File.Delete(Path.Combine(directory, "transcription.md"));
        Assert.Equal((0, 1, 0), ObsidianExport.All(folder, [ready]));
        Assert.Equal("personal note", File.ReadAllText(path));
    }

    [Fact]
    public async Task ObsidianExportRecoversPublishedTranscriptAndReportsUnreadableOrReplacedMeetings()
    {
        var (directory, config) = await SessionAsync();
        string root = Path.GetDirectoryName(directory)!;
        string folder = Path.Combine(directory, "vault");
        var saved = SessionStore.Read(directory) with { JobState = JobState.Running };
        SessionStore.Save(directory, saved);
        string broken = fixture.Prepare(["[00:00] Me: damaged"], 120);
        File.WriteAllText(Path.Combine(broken, "session.json"), "{bad");
        var sessions = SessionStore.Discover(root);
        Assert.Equal((1, 0, 1), ObsidianExport.All(folder, sessions));

        using var handler = new Handler((_, _) => throw new Exception("Recovery must not call AI"));
        using var http = new HttpClient(handler);
        using var jobs = new ProcessingJobs(config, () => false, http);
        Assert.True(ProcessingJobs.Eligible(saved));
        await jobs.ProcessSessionAsync(directory, default);
        Assert.Equal(JobState.Completed, SessionStore.Read(directory).JobState);
        Assert.Equal(0, handler.Calls);

        SessionStore.Save(directory, saved with { Id = Guid.NewGuid() });
        Assert.Equal((0, 0, 2), ObsidianExport.All(Path.Combine(folder, "other"), sessions));
    }

    private async Task<(string Directory, LoadedConfiguration Config)> SessionAsync()
    {
        string directory = fixture.Prepare(["[00:00] Me: technical details"], 120);
        var data = SessionStore.Read(directory);
        string hash = await new TranscriptAssembler().BuildAsync(directory, data, default);
        SessionStore.Save(directory, data with { TranscriptSha256 = hash, JobState = JobState.Completed,
            Stages = new(data.Stages) { ["assemble"] = new(true, StageState.Completed), ["summary"] = new(true, StageState.AwaitingRequest) } });
        string prompt = Path.Combine(directory, "summary-prompt.md");
        File.WriteAllText(prompt, "summary-prompt");
        string example = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../config.example.json"));
        var config = ConfigurationLoader.Load(example);
        config = config with { Settings = config.Settings with { Stages = new() { Summary = true },
            Summary = config.Settings.Summary with { Model = "summary-model", PromptFile = prompt } } };
        return (directory, config);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) { Calls++; return send(request, token); }
    }
    public void Dispose() => fixture.Dispose();
}

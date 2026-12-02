using OriApps.MeetTape.Audio;
using OriApps.MeetTape.Diagnostics;
using OriApps.MeetTape.Platform.Windows;
using OriApps.MeetTape.Settings;
using RecordingHotkeyBinding = OriApps.MeetTape.Platform.Windows.RecordingHotkey;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

namespace OriApps.MeetTape.Desktop;

public sealed record DeviceChoice(string? Id, string Label)
{
    public override string ToString() => Label;
}

public sealed record MicrophoneModeChoice(MicrophoneCaptureMode Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record TranscriptionModeChoice(TranscriptionMode Value, string Label)
{
    public override string ToString() => Label;
}

public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private string original;
    private string originalRecordingHotkey;
    private string[] originalFields;
    private PromptDocument transcriptionDocument;
    private PromptDocument summaryDocument;
    private readonly Action<string, string, EnvironmentVariableTarget>? setKey;
    private readonly Func<LoadedConfiguration, Task>? applySettings;
    private readonly Func<string, Action<bool>>? prepareHotkey;
    public ReminderEditor ReminderEditor { get; }
    public string ConfigurationPath { get; }
    public IReadOnlyList<DeviceChoice> Microphones { get; }
    public IReadOnlyList<DeviceChoice> PlaybackDevices { get; }
    public IReadOnlyList<MicrophoneModeChoice> MicrophoneModes { get; } =
    [
        new(MicrophoneCaptureMode.WindowsDefault, "Windows Default"),
        new(MicrophoneCaptureMode.WindowsCommunications, "Windows Communications")
    ];
    public DeviceChoice Microphone { get; set; }
    public DeviceChoice Playback { get; set; }
    public MicrophoneModeChoice MicrophoneMode { get; set; }
    public string MeetingsRoot { get; set; }
    public string FfmpegPath { get; set; }
    public string RecordingHotkey { get; set; }
    public IReadOnlyList<int> LibraryPreviewLineOptions { get; } = Enumerable.Range(1, Configuration.MaxLibraryPreviewLines).ToArray();
    public int LibraryPreviewLines { get; set; }
    public bool OfferRecordingOnMicrophoneUse { get; set; }
    public string MicrophoneApplications { get; set; }
    public bool NotifyOnSilence { get; set; }
    public string SilenceMinutes { get; set; }
    public string MeSilenceThresholdDb { get; set; }
    public string ThemSilenceThresholdDb { get; set; }
    public bool NotifyOnMicrophoneRelease { get; set; }
    public string MicrophoneReleaseSeconds { get; set; }
    public string TrimSilenceThresholdDb { get; set; }
    public bool Trim { get; set; }
    public bool Transcribe { get; set; }
    public bool Summary { get; set; }
    public string ChunkSeconds { get; set; }
    public string MeDisplayName { get; set; }
    public string TranscriptionEndpoint { get; set; }
    public string TranscriptionModel { get; set; }
    public string TranscriptionPrompt { get; set; }
    public string TranscriptionKeyVariable { get; set; }
    public IReadOnlyList<TranscriptionModeChoice> TranscriptionModes { get; } =
    [
        new(TranscriptionMode.CloudApi, "Cloud API (Gemini / OpenAI)"),
        new(TranscriptionMode.LocalBatch, "Local optimized (batch WAV)"),
        new(TranscriptionMode.Local, "Local legacy (MP3 chunks)")
    ];
    private TranscriptionModeChoice selectedTranscriptionMode = null!;
    private TranscriptionMode originalTranscriptionMode;
    public TranscriptionModeChoice SelectedTranscriptionMode
    {
        get => selectedTranscriptionMode;
        set { selectedTranscriptionMode = value; Changed(); }
    }
    public bool IsLocalTranscription => SelectedTranscriptionMode?.Value is TranscriptionMode.Local or TranscriptionMode.LocalBatch;
    public bool IsCloudTranscription => !IsLocalTranscription;
    public bool RequiresModeSwitchConfirmation => SelectedTranscriptionMode.Value != originalTranscriptionMode;
    public string LocalModelPath { get; set; } = "";
    public string LocalRunnerPath { get; set; } = "transcribe-cli.exe";
    public string LocalLanguage { get; set; } = "ru";
    public string LocalThreads { get; set; } = "4";
    private CancellationTokenSource? modelDownload;
    public bool IsDownloadingModel => modelDownload is not null;
    public string ModelDownloadStatus { get; private set; } = "Choose an existing GGUF model or download Parakeet Ultra (525 MiB).";
    public string SummaryEndpoint { get; set; }
    public string SummaryModel { get; set; }
    public string SummaryPrompt { get; set; }
    public string SummaryKeyVariable { get; set; }
    public string TranscriptionPromptText { get => transcriptionDocument.Text; set { transcriptionDocument.Text = value ?? ""; Changed(); } }
    public string SummaryPromptText { get => summaryDocument.Text; set { summaryDocument.Text = value ?? ""; Changed(); } }
    public string TranscriptionPromptError => transcriptionDocument.Error;
    public string SummaryPromptError => summaryDocument.Error;
    public bool HasUnsavedChanges => ReminderEditor.IsEditing || !Fields().SequenceEqual(originalFields) || NewTranscriptionKey.Length > 0 || NewSummaryKey.Length > 0
        || transcriptionDocument.IsDirty || summaryDocument.IsDirty;
    // Only newly entered secrets live here. Existing keys are never loaded into controls.
    public string NewTranscriptionKey { get; set; } = "";
    public string NewSummaryKey { get; set; } = "";
    public string Message { get; private set; } = "Changes apply to new recordings and explicit Resume. Empty key fields keep existing keys.";
    public bool CanSave { get; private set; } = true;
    public bool Saved { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public SettingsViewModel(string path, IReadOnlyList<AudioDevice> devices,
        Action<string, string, EnvironmentVariableTarget>? setKey = null,
        Func<LoadedConfiguration, Task>? applySettings = null, Func<string, Action<bool>>? prepareHotkey = null,
        Func<RecordingReminder, string>? nextReminder = null, bool? actualRunAtStartup = null)
    {
        ConfigurationPath = Path.GetFullPath(path);
        this.setKey = setKey;
        this.applySettings = applySettings;
        this.prepareHotkey = prepareHotkey;
        original = File.ReadAllText(ConfigurationPath);
        var settings = ConfigurationLoader.Parse(original, ConfigurationPath, validatePrompts: false).Settings;
        ReminderEditor = new(actualRunAtStartup is { } actual
            ? settings.Reminders with { RunAtWindowsStartup = actual } : settings.Reminders, nextReminder);
        ReminderEditor.Edited += Changed;
        var json = JsonNode.Parse(original)!;
        MeetingsRoot = settings.MeetingsRoot;
        LibraryPreviewLines = settings.LibraryPreviewLines;
        FfmpegPath = json["capture"]?["ffmpegPath"]?.GetValue<string>() ?? "ffmpeg";
        RecordingHotkey = RecordingHotkeyBinding.Parse(settings.RecordingHotkey).Text;
        originalRecordingHotkey = RecordingHotkey;
        OfferRecordingOnMicrophoneUse = settings.OfferRecordingOnMicrophoneUse;
        MicrophoneApplications = string.Join(", ", settings.MicrophoneApplications);
        NotifyOnSilence = settings.RecordingEnd.NotifyOnSilence;
        SilenceMinutes = settings.RecordingEnd.SilenceMinutes.ToString(CultureInfo.InvariantCulture);
        MeSilenceThresholdDb = settings.RecordingEnd.MeSilenceThresholdDb.ToString(CultureInfo.InvariantCulture);
        ThemSilenceThresholdDb = settings.RecordingEnd.ThemSilenceThresholdDb.ToString(CultureInfo.InvariantCulture);
        NotifyOnMicrophoneRelease = settings.RecordingEnd.NotifyOnMicrophoneRelease;
        MicrophoneReleaseSeconds = settings.RecordingEnd.MicrophoneReleaseSeconds.ToString(CultureInfo.InvariantCulture);
        TrimSilenceThresholdDb = settings.TrimSilenceThresholdDb.ToString(CultureInfo.InvariantCulture);
        Trim = settings.Stages.Trim; Transcribe = settings.Stages.Transcribe; Summary = settings.Stages.Summary;
        ChunkSeconds = settings.ChunkSeconds.ToString(CultureInfo.InvariantCulture);
        MeDisplayName = settings.MeDisplayName;
        TranscriptionEndpoint = settings.Transcription.Endpoint; TranscriptionModel = settings.Transcription.Model;
        TranscriptionPrompt = settings.Transcription.PromptFile; TranscriptionKeyVariable = settings.Transcription.ApiKeyEnvironmentVariable;
        SelectedTranscriptionMode = TranscriptionModes.Single(choice => choice.Value == settings.TranscriptionMode);
        originalTranscriptionMode = settings.TranscriptionMode;
        LocalModelPath = settings.LocalTranscription.ModelPath;
        LocalRunnerPath = settings.LocalTranscription.RunnerPath;
        LocalLanguage = settings.LocalTranscription.Language;
        LocalThreads = settings.LocalTranscription.Threads.ToString(CultureInfo.InvariantCulture);
        SummaryEndpoint = settings.Summary.Endpoint; SummaryModel = settings.Summary.Model;
        SummaryPrompt = settings.Summary.PromptFile; SummaryKeyVariable = settings.Summary.ApiKeyEnvironmentVariable;
        Microphones = Choices(devices, CaptureChannel.Me, settings.Capture.MicrophoneDeviceId);
        PlaybackDevices = Choices(devices, CaptureChannel.Them, settings.Capture.PlaybackDeviceId);
        Microphone = Microphones.Single(d => d.Id == settings.Capture.MicrophoneDeviceId);
        Playback = PlaybackDevices.Single(d => d.Id == settings.Capture.PlaybackDeviceId);
        MicrophoneMode = MicrophoneModes.Single(mode => mode.Value == settings.Capture.MicrophoneMode);
        string directory = Path.GetDirectoryName(ConfigurationPath)!;
        transcriptionDocument = new(Path.GetFullPath(TranscriptionPrompt, directory), "transcription");
        summaryDocument = new(Path.GetFullPath(SummaryPrompt, directory), "summary");
        originalFields = Fields();
    }

    private string[] Fields() => [Microphone.Id ?? "", Playback.Id ?? "", MicrophoneMode.Value.ToString(), MeetingsRoot, FfmpegPath,
        LibraryPreviewLines.ToString(CultureInfo.InvariantCulture), Trim.ToString(), Transcribe.ToString(), Summary.ToString(), ChunkSeconds, MeDisplayName, RecordingHotkey,
        OfferRecordingOnMicrophoneUse.ToString(), MicrophoneApplications, NotifyOnSilence.ToString(), SilenceMinutes,
        MeSilenceThresholdDb, ThemSilenceThresholdDb, NotifyOnMicrophoneRelease.ToString(), MicrophoneReleaseSeconds, TrimSilenceThresholdDb,
        TranscriptionEndpoint, TranscriptionModel, TranscriptionPrompt, TranscriptionKeyVariable,
        SelectedTranscriptionMode.Value.ToString(), LocalModelPath, LocalRunnerPath, LocalLanguage, LocalThreads,
        SummaryEndpoint, SummaryModel, SummaryPrompt, SummaryKeyVariable, ReminderEditor.Signature];

    public void LoadTranscriptionPrompt() => ReloadPrompt(ref transcriptionDocument, TranscriptionPrompt);
    public void SetLocalModelPath(string path)
    {
        LocalModelPath = path;
        ModelDownloadStatus = "Model selected. Save settings to use it.";
        Changed();
    }
    internal void ReportModelPickerError() => SetModelDownloadStatus("Cannot select a local GGUF model. Retry or enter its path manually.");
    public void CancelModelDownload() => modelDownload?.Cancel();

    public async Task DownloadParakeetAsync()
    {
        if (modelDownload is not null) return;
        using var cancel = new CancellationTokenSource();
        modelDownload = cancel;
        Changed();
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeetTape", "Models");
        string target = Path.Combine(directory, "parakeet-ultra-Q5_K_M.gguf");
        string temporary = target + ".part";
        try
        {
            Directory.CreateDirectory(directory);
            const long expectedSize = 549_800_864;
            const string sha256 = "F6E3D8172547A3BB468E92FF395696E6D2E0371A9E52690A27741B4E8561C997";
            bool validExisting = false;
            if (File.Exists(target) && new FileInfo(target).Length == expectedSize)
            {
                await using var existing = File.OpenRead(target);
                validExisting = Convert.ToHexString(await SHA256.HashDataAsync(existing, cancel.Token)) == sha256;
            }
            if (validExisting)
            {
                LocalModelPath = target;
                ModelDownloadStatus = "Verified existing Parakeet Ultra model.";
                return;
            }
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                await DownloadModelContentAsync(client, output, expectedSize, TimeSpan.FromSeconds(60),
                    percent => SetModelDownloadStatus($"Downloading Parakeet Ultra: {percent}%"), cancel.Token);
            }
            await using (var input = File.OpenRead(temporary))
                if (Convert.ToHexString(await SHA256.HashDataAsync(input, cancel.Token)) != sha256)
                    throw new InvalidDataException("Model checksum verification failed.");
            File.Move(temporary, target, overwrite: true);
            LocalModelPath = target;
            ModelDownloadStatus = "Parakeet Ultra downloaded and verified. Save settings to use it.";
        }
        catch (OperationCanceledException) { ModelDownloadStatus = "Model download canceled."; }
        catch (TimeoutException) { ModelDownloadStatus = "Model download timed out. Retry or choose an existing model."; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
        { ModelDownloadStatus = "Model download failed: " + ex.GetType().Name + ". Retry or choose an existing model."; }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { AppDiagnostics.Error("settings", "Remove partial model download", ex); }
            modelDownload = null;
            Changed();
        }
    }

    private void SetModelDownloadStatus(string status)
    {
        if (ModelDownloadStatus == status) return;
        ModelDownloadStatus = status;
        PropertyChanged?.Invoke(this, new(nameof(ModelDownloadStatus)));
    }

    internal static async Task DownloadModelContentAsync(HttpClient client, Stream output, long expectedSize,
        TimeSpan idleTimeout, Action<int> progress, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            deadline.CancelAfter(idleTimeout);
            using var response = await client.GetAsync(
                "https://huggingface.co/handy-computer/parakeet-ultra-gguf/resolve/main/parakeet-ultra-Q5_K_M.gguf",
                HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != expectedSize)
                throw new InvalidDataException("Unexpected Parakeet model size. No model was installed.");
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            byte[] buffer = new byte[81920];
            long total = 0;
            int previousPercent = -1;
            while (true)
            {
                deadline.CancelAfter(idleTimeout);
                int read = await input.ReadAsync(buffer.AsMemory(), deadline.Token);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                if (read == 0) break;
                total += read;
                if (total > expectedSize) throw new InvalidDataException("Model download exceeds expected size.");
                await output.WriteAsync(buffer.AsMemory(0, read), token);
                int percent = (int)(total * 100 / expectedSize);
                if (percent != previousPercent)
                {
                    previousPercent = percent;
                    progress(percent);
                }
            }
            await output.FlushAsync(token);
            if (total != expectedSize) throw new InvalidDataException("Model download is incomplete.");
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Model download did not receive data before the deadline.", ex);
        }
    }
    public void LoadSummaryPrompt() => ReloadPrompt(ref summaryDocument, SummaryPrompt);
    private void ReloadPrompt(ref PromptDocument document, string path)
    {
        if (!CanSave) return;
        if (document.IsDirty)
        { Message = "Unsaved prompt edits retained. Save them, or Close and explicitly Discard before loading a different file."; Changed(); return; }
        try { document = new(Path.GetFullPath(path, Path.GetDirectoryName(ConfigurationPath)!), document.Stage); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        { AppDiagnostics.Error("settings", "Load prompt", ex); Message = AppDiagnostics.UserMessage(ex, "Cannot load prompt; check its path. Existing text retained."); }
        Changed();
    }

    private static IReadOnlyList<DeviceChoice> Choices(IReadOnlyList<AudioDevice> devices, CaptureChannel channel, string? selected)
    {
        var choices = new List<DeviceChoice> { new(null, "Windows default") };
        choices.AddRange(devices.Where(d => d.Channel == channel).Select(d => new DeviceChoice(d.Id, d.Name + (d.IsDefault ? " (default)" : ""))));
        if (selected is not null && choices.All(d => d.Id != selected))
            choices.Add(new(selected, "Configured device (currently unavailable)"));
        return choices;
    }

    private static int ParseInteger(string text, string label) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value : throw new InvalidDataException($"{label} must be a whole number.");

    public async Task SaveAsync()
    {
        if (!CanSave) return;
        CanSave = false; Saved = false; Changed();
        Action<bool>? finishHotkey = null;
        try
        {
            if (!ReminderEditor.Commit())
                throw new InvalidDataException(ReminderEditor.Error);
            RecordingHotkey = RecordingHotkeyBinding.Parse(RecordingHotkey).Text;
            if (!int.TryParse(ChunkSeconds, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds))
                throw new InvalidDataException("Chunk duration must be a whole number between 1 and 340.");
            var json = JsonNode.Parse(original)!.AsObject();
            json["meetingsRoot"] = MeetingsRoot.Trim();
            if (json.ContainsKey("libraryPreviewLines") || LibraryPreviewLines != Configuration.DefaultLibraryPreviewLines)
                json["libraryPreviewLines"] = LibraryPreviewLines;
            json["capture"] ??= new JsonObject();
            json["capture"]!["microphoneDeviceId"] = Microphone.Id;
            json["capture"]!["playbackDeviceId"] = Playback.Id;
            if (json["capture"]!.AsObject().ContainsKey("microphoneMode") || MicrophoneMode.Value != MicrophoneCaptureMode.WindowsDefault)
                json["capture"]!["microphoneMode"] = JsonNamingPolicy.CamelCase.ConvertName(MicrophoneMode.Value.ToString());
            json["capture"]!["ffmpegPath"] = FfmpegPath.Trim();
            if (json.ContainsKey("recordingHotkey") || RecordingHotkey != RecordingHotkeyBinding.DefaultShortcut)
                json["recordingHotkey"] = RecordingHotkey;
            if (json.ContainsKey("offerRecordingOnMicrophoneUse") || OfferRecordingOnMicrophoneUse)
                json["offerRecordingOnMicrophoneUse"] = OfferRecordingOnMicrophoneUse;
            var applications = MicrophoneApplications.Split([',', ';', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (json.ContainsKey("microphoneApplications") || applications.Length > 0)
                json["microphoneApplications"] = JsonSerializer.SerializeToNode(applications);
            var end = new RecordingEndSettings
            {
                NotifyOnSilence = NotifyOnSilence,
                SilenceMinutes = ParseInteger(SilenceMinutes, "Silence duration"),
                MeSilenceThresholdDb = ParseInteger(MeSilenceThresholdDb, "Me silence threshold"),
                ThemSilenceThresholdDb = ParseInteger(ThemSilenceThresholdDb, "Them silence threshold"),
                NotifyOnMicrophoneRelease = NotifyOnMicrophoneRelease,
                MicrophoneReleaseSeconds = ParseInteger(MicrophoneReleaseSeconds, "Microphone release delay")
            };
            if (json.ContainsKey("recordingEnd") || end != new RecordingEndSettings())
                json["recordingEnd"] = JsonSerializer.SerializeToNode(end, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            int trimThreshold = ParseInteger(TrimSilenceThresholdDb, "Trim silence threshold");
            if (json.ContainsKey("trimSilenceThresholdDb") || trimThreshold != -45)
                json["trimSilenceThresholdDb"] = trimThreshold;
            json["stages"] = new JsonObject { ["trim"] = Trim, ["transcribe"] = Transcribe, ["summary"] = Summary };
            json["chunkSeconds"] = seconds;
            if (json.ContainsKey("meDisplayName") || MeDisplayName.Trim() != "Me")
                json["meDisplayName"] = MeDisplayName.Trim();
            json["transcription"] = Api(TranscriptionEndpoint, TranscriptionModel, TranscriptionPrompt, TranscriptionKeyVariable);
            json["transcriptionMode"] = JsonNamingPolicy.CamelCase.ConvertName(SelectedTranscriptionMode.Value.ToString());
            if (!int.TryParse(LocalThreads, NumberStyles.None, CultureInfo.InvariantCulture, out int threads))
                throw new InvalidDataException("Local CPU threads must be a whole number from 1 to 64.");
            json["localTranscription"] = new JsonObject
            {
                ["modelPath"] = LocalModelPath.Trim(), ["runnerPath"] = LocalRunnerPath.Trim(),
                ["language"] = LocalLanguage.Trim(), ["threads"] = threads
            };
            json["summary"] = Api(SummaryEndpoint, SummaryModel, SummaryPrompt, SummaryKeyVariable);
            if (json.ContainsKey("reminders") || ReminderEditor.Items.Count > 0 || ReminderEditor.RunAtWindowsStartup)
                json["reminders"] = JsonSerializer.SerializeToNode(ReminderEditor.Snapshot(),
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            AddKey(keys, TranscriptionKeyVariable.Trim(), NewTranscriptionKey);
            AddKey(keys, SummaryKeyVariable.Trim(), NewSummaryKey);
            var editedPrompts = new List<PromptDocument>();
            AddPromptEdit(editedPrompts, transcriptionDocument, TranscriptionPrompt);
            AddPromptEdit(editedPrompts, summaryDocument, SummaryPrompt);
            string updated = JsonNode.DeepEquals(json, JsonNode.Parse(original)) ? original :
                json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + (original.EndsWith('\n') ? Environment.NewLine : "");
            _ = ConfigurationLoader.Parse(updated, ConfigurationPath, validatePrompts: false);
            if (RecordingHotkey != originalRecordingHotkey) finishHotkey = prepareHotkey?.Invoke(RecordingHotkey);
            var result = await Task.Run(() =>
            {
                string? error = ConfigurationStore.Save(ConfigurationPath, original, updated, keys, setKey, editedPrompts);
                bool configurationSaved = error is null;
                if (error is not null)
                {
                    // Key persistence can fail after the configuration was replaced.
                    // Retrying must compare against that exact candidate, without
                    // accepting any differing external edit.
                    try { configurationSaved = File.ReadAllText(ConfigurationPath) == updated; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                return (Error: error, ConfigurationSaved: configurationSaved);
            });
            string? error = result.Error;
            if (result.ConfigurationSaved)
            {
                original = updated;
                originalRecordingHotkey = RecordingHotkey;
                originalTranscriptionMode = SelectedTranscriptionMode.Value;
            }
            var completeHotkey = finishHotkey; finishHotkey = null;
            completeHotkey?.Invoke(result.ConfigurationSaved);
            Saved = error is null;
            Message = error ?? "Saved. Capture changes apply to the next recording; running jobs keep their current transcription mode. Queued and resumed jobs use the selected mode; incompatible checkpoints are archived before reprocessing. Switching to Cloud API can incur charges.";
            if (Saved)
            {
                original = updated; originalFields = Fields(); ClearSecrets();
                if (applySettings is not null)
                    await applySettings(ConfigurationLoader.Parse(updated, ConfigurationPath, validatePrompts: false));
            }
        }
        catch (InvalidDataException ex) { AppDiagnostics.Error("settings", "Save", ex); Message = ex.Message; }
        catch (Exception error)
        {
            AppDiagnostics.Error("settings", "Save/apply", error);
            Message = AppDiagnostics.UserMessage(error, Saved ? "Settings saved, but could not be applied to the running app. Reopen Settings and Save to retry; current recording retained." :
                "Cannot save all settings or prompts. Check paths and permissions; remaining edits are retained. Some files may already have been saved; secrets are not logged.");
        }
        finally { finishHotkey?.Invoke(false); CanSave = true; Changed(); }
    }

    private void AddPromptEdit(List<PromptDocument> edits, PromptDocument document, string configuredPath)
    {
        if (!document.IsDirty) return;
        string path = Path.GetFullPath(configuredPath.Trim(), Path.GetDirectoryName(ConfigurationPath)!);
        if (!path.Equals(document.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The {document.Stage} prompt path changed after loading. Existing edits retained; save them to the loaded path or explicitly Discard and Load the new file.");
        edits.Add(document);
    }

    private static JsonObject Api(string endpoint, string model, string prompt, string variable) => new()
    {
        ["endpoint"] = endpoint.Trim(), ["model"] = model.Trim(), ["promptFile"] = prompt.Trim(),
        ["apiKeyEnvironmentVariable"] = variable.Trim()
    };

    private static void AddKey(Dictionary<string, string> keys, string variable, string key)
    {
        if (key.Length == 0) return;
        if (keys.TryGetValue(variable, out string? existing) && existing != key)
            throw new InvalidDataException("Both API stages use the same environment variable; enter one matching key.");
        keys[variable] = key;
    }

    public void ClearSecrets() { NewTranscriptionKey = ""; NewSummaryKey = ""; Changed(); }
    private void Changed() => PropertyChanged?.Invoke(this, new(null));
}

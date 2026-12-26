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
    public string ObsidianExportFolder { get; set; }
    public bool AutoExportToObsidian { get; set; }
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
    private string localModelPath = "";
    public string LocalModelPath
    {
        get => localModelPath;
        set
        {
            if (localModelPath == value) return;
            localModelPath = value ?? "";
            Changed();
        }
    }
    public string LocalRunnerPath { get; set; } = "transcribe-cli.exe";
    public string LocalLanguage { get; set; } = "ru";
    public string LocalThreads { get; set; } = "4";
    private CancellationTokenSource? modelDownload;
    public bool IsDownloadingModel => modelDownload is not null;
    internal sealed record CatalogModel(string Name, string FileName, string Repository, string Revision, long Size, string Sha256)
    {
        public string Url => $"https://huggingface.co/handy-computer/{Repository}/resolve/{Revision}/{FileName}";
    }
    internal static readonly CatalogModel GigaAm = new("GigaAM-v4 RNN-T Q8_0", "gigaam-v4-e2e-rnnt-Q8_0.gguf",
        "gigaam-v4-e2e-rnnt-gguf", "442d9ac7b0e71f6db48ad8021600a51bf48509c8", 255_076_352,
        "DEBD6179B9948BEBA5C60C0944285E577F732610DD50DEE1233884E4B46E3E29");
    internal static readonly CatalogModel Parakeet = new("Parakeet Ultra Q5_K_M", "parakeet-ultra-Q5_K_M.gguf",
        "parakeet-ultra-gguf", "a1539be1b849ea7463b88343e5277b373d0c4ea9", 549_800_864,
        "F6E3D8172547A3BB468E92FF395696E6D2E0371A9E52690A27741B4E8561C997");
    private CatalogModel? activeDownload;
    private static string ModelDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeetTape", "Models");
    public string GigaAmStatus => CatalogStatus(GigaAm);
    public string ParakeetStatus => CatalogStatus(Parakeet);
    public string GigaAmAction => CatalogAction(GigaAm);
    public string ParakeetAction => CatalogAction(Parakeet);
    public string ModelDownloadStatus { get; private set; } = "Select a catalog model or browse for a custom GGUF.";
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
    public string Message { get; private set; } = "";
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
        ObsidianExportFolder = settings.ObsidianExportFolder;
        AutoExportToObsidian = settings.AutoExportToObsidian;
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

    private string[] Fields() => [Microphone.Id ?? "", Playback.Id ?? "", MicrophoneMode.Value.ToString(), MeetingsRoot,
        ObsidianExportFolder, AutoExportToObsidian.ToString(), FfmpegPath,
        LibraryPreviewLines.ToString(CultureInfo.InvariantCulture), Trim.ToString(), Transcribe.ToString(), Summary.ToString(), ChunkSeconds, MeDisplayName, RecordingHotkey,
        OfferRecordingOnMicrophoneUse.ToString(), MicrophoneApplications, NotifyOnSilence.ToString(), SilenceMinutes,
        MeSilenceThresholdDb, ThemSilenceThresholdDb, NotifyOnMicrophoneRelease.ToString(), MicrophoneReleaseSeconds, TrimSilenceThresholdDb,
        TranscriptionEndpoint, TranscriptionModel, TranscriptionPrompt, TranscriptionKeyVariable,
        SelectedTranscriptionMode.Value.ToString(), LocalModelPath, LocalRunnerPath, LocalLanguage, LocalThreads,
        SummaryEndpoint, SummaryModel, SummaryPrompt, SummaryKeyVariable, ReminderEditor.Signature, ReminderEditor.RunAtWindowsStartup.ToString()];

    public void LoadTranscriptionPrompt() => ReloadPrompt(ref transcriptionDocument, TranscriptionPrompt);
    public void SetLocalModelPath(string path)
    {
        LocalModelPath = path;
        ModelDownloadStatus = "Model selected. Apply transcription settings to use it.";
        Changed();
    }
    internal void ReportModelPickerError() => SetModelDownloadStatus("Cannot select a local GGUF model. Retry or enter its path manually.");
    public void CancelModelDownload() => modelDownload?.Cancel();

    private static string CatalogPath(CatalogModel model) => Path.Combine(ModelDirectory, model.FileName);

    private bool IsSelected(string path)
    {
        if (string.IsNullOrWhiteSpace(LocalModelPath)) return false;
        try { return string.Equals(Path.GetFullPath(LocalModelPath, Path.GetDirectoryName(ConfigurationPath)!), path, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
    }

    private static long? ModelSize(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private string CatalogStatus(CatalogModel model)
    {
        string target = CatalogPath(model);
        string state = activeDownload == model ? "Working…" :
            ModelSize(target) == model.Size ? (IsSelected(target) ? "Selected" : "Downloaded") : "Not downloaded";
        return $"{model.Size / 1048576d:0} MiB · {state}";
    }

    private string CatalogAction(CatalogModel model) => ModelSize(CatalogPath(model)) == model.Size ? "Select" : "Download";

    public string CustomModelStatus
    {
        get
        {
            if (string.IsNullOrWhiteSpace(LocalModelPath) || IsSelected(CatalogPath(GigaAm)) || IsSelected(CatalogPath(Parakeet)))
                return "Browse or enter an existing GGUF path.";
            try
            {
                string path = Path.GetFullPath(LocalModelPath, Path.GetDirectoryName(ConfigurationPath)!);
                return ModelSize(path) is long size ? $"{size / 1048576d:0} MiB · Selected" : "File not found";
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return "Invalid path"; }
        }
    }

    internal async Task DownloadModelAsync(CatalogModel model)
    {
        if (modelDownload is not null) return;
        using var cancel = new CancellationTokenSource();
        modelDownload = cancel;
        activeDownload = model;
        Changed();
        try
        {
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            LocalModelPath = await EnsureModelAsync(model, ModelDirectory, client, SetModelDownloadStatus, cancel.Token);
            ModelDownloadStatus = $"{model.Name} verified. Apply transcription settings to use it.";
        }
        catch (OperationCanceledException) { ModelDownloadStatus = "Model download canceled."; }
        catch (TimeoutException) { ModelDownloadStatus = "Model download timed out. Retry or choose an existing model."; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
        { ModelDownloadStatus = "Model download failed: " + ex.GetType().Name + ". Retry or choose an existing model."; }
        finally
        {
            modelDownload = null;
            activeDownload = null;
            Changed();
        }
    }

    internal static async Task<string> EnsureModelAsync(CatalogModel model, string directory, HttpClient client,
        Action<string> status, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, model.FileName);
        status($"Checking {model.Name}…");
        if (File.Exists(target) && new FileInfo(target).Length == model.Size)
        {
            await using var existing = File.OpenRead(target);
            if (Convert.ToHexString(await SHA256.HashDataAsync(existing, token)) == model.Sha256)
            {
                token.ThrowIfCancellationRequested();
                return target;
            }
        }

        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                await DownloadModelContentAsync(client, output, model.Size, TimeSpan.FromSeconds(60),
                    percent => status($"Downloading {model.Name}: {percent}%"), token, model.Url);
            }
            status($"Verifying {model.Name} SHA-256…");
            await using (var input = File.OpenRead(temporary))
                if (Convert.ToHexString(await SHA256.HashDataAsync(input, token)) != model.Sha256)
                    throw new InvalidDataException("Model checksum verification failed.");
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
            return target;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { AppDiagnostics.Error("settings", "Remove partial model download", ex); }
        }
    }

    private void SetModelDownloadStatus(string status)
    {
        if (ModelDownloadStatus == status) return;
        ModelDownloadStatus = status;
        PropertyChanged?.Invoke(this, new(nameof(ModelDownloadStatus)));
    }

    internal static async Task DownloadModelContentAsync(HttpClient client, Stream output, long expectedSize,
        TimeSpan idleTimeout, Action<int> progress, CancellationToken token, string? url = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            deadline.CancelAfter(idleTimeout);
            using var response = await client.GetAsync(
                url ?? Parakeet.Url,
                HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != expectedSize)
                throw new InvalidDataException("Unexpected model size. No model was installed.");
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

    internal enum Setting
    {
        Microphone, Playback, MicrophoneMode, MeetingsRoot, ObsidianExportFolder, AutoExportToObsidian, FfmpegPath, LibraryPreviewLines, Trim,
        Transcribe, Summary, ChunkSeconds, MeDisplayName, RecordingHotkey, OfferRecordingOnMicrophoneUse,
        MicrophoneApplications, NotifyOnSilence, SilenceMinutes, MeSilenceThresholdDb, ThemSilenceThresholdDb,
        NotifyOnMicrophoneRelease, MicrophoneReleaseSeconds, TrimSilenceThresholdDb,
        TranscriptionEndpoint, TranscriptionModel, TranscriptionPrompt, TranscriptionKeyVariable,
        SelectedTranscriptionMode, LocalModelPath, LocalRunnerPath, LocalLanguage, LocalThreads,
        SummaryEndpoint, SummaryModel, SummaryPrompt, SummaryKeyVariable, Reminders, Startup
    }

    private readonly SemaphoreSlim saveGate = new(1, 1);
    private int pendingSaves;
    internal bool IsBusy => pendingSaves != 0;
    internal Task SaveSettingAsync(Setting setting) => setting == Setting.Transcribe && !Transcribe && Summary
        ? SaveAsync(Setting.Transcribe, Setting.Summary) : SaveAsync(setting);

    internal async Task PersistReminderChangeAsync(Func<bool> change)
    {
        if (IsBusy) return;
        var undo = ReminderEditor.CaptureUndo();
        if (!change()) return;
        if (!await SaveCoreAsync([Setting.Reminders])) undo();
    }
    internal Task ApplyTranscriptionAsync() => SaveAsync(Setting.TranscriptionEndpoint, Setting.TranscriptionModel,
        Setting.TranscriptionPrompt, Setting.TranscriptionKeyVariable, Setting.SelectedTranscriptionMode,
        Setting.LocalModelPath, Setting.LocalRunnerPath, Setting.LocalLanguage, Setting.LocalThreads);
    internal Task ApplySummaryAsync() => SaveAsync(Setting.SummaryEndpoint, Setting.SummaryModel,
        Setting.SummaryPrompt, Setting.SummaryKeyVariable);

    private Task SaveAsync(Setting setting) => SaveAsync([setting]);
    public Task SaveAsync() => SaveCoreAsync(null);
    private Task SaveAsync(params Setting[] settings) => SaveCoreAsync(settings);

    private async Task<bool> SaveCoreAsync(Setting[]? selection)
    {
        bool all = selection is null;
        bool Includes(Setting setting) => all || selection!.Contains(setting);
        using var pending = new SaveScope(this);
        await saveGate.WaitAsync();
        CanSave = false;
        PropertyChanged?.Invoke(this, new(nameof(CanSave)));
        Action<bool>? finishHotkey = null;
        try
        {
            if (!all && selection!.Length == 1 && selection[0] != Setting.Startup
                && originalFields[(int)selection[0]] == Fields()[(int)selection[0]])
                return true;
            Saved = false;
            if (all && !ReminderEditor.Commit())
                throw new InvalidDataException(ReminderEditor.Error);

            bool transcription = Includes(Setting.TranscriptionEndpoint);
            bool summary = Includes(Setting.SummaryEndpoint);
            var prior = JsonNode.Parse(original)!.AsObject();
            var json = (JsonObject)prior.DeepClone();
            JsonObject Section(string name)
            {
                json[name] ??= new JsonObject();
                return json[name]!.AsObject();
            }
            void Store(Setting setting, JsonObject target, string name, JsonNode? value, bool omitDefault = false)
            {
                if (Includes(setting) && (target.ContainsKey(name) || !omitDefault))
                    target[name] = value;
            }
            void StoreInt(Setting setting, JsonObject target, string name, string value, string label, int? defaultValue = null)
            {
                if (!Includes(setting)) return;
                int parsed = ParseInteger(value, label);
                Store(setting, target, name, parsed, parsed == defaultValue);
            }
            if (Includes(Setting.MeetingsRoot) && !all && !Directory.Exists(Path.GetFullPath(MeetingsRoot.Trim(), Path.GetDirectoryName(ConfigurationPath)!)))
                throw new InvalidDataException("Meetings folder does not exist. Choose an existing folder.");
            Store(Setting.MeetingsRoot, json, "meetingsRoot", MeetingsRoot.Trim());
            if (Includes(Setting.ObsidianExportFolder) && !string.IsNullOrWhiteSpace(ObsidianExportFolder))
            {
                string path = ObsidianExportFolder.Trim();
                if (path[Path.GetPathRoot(path)!.Length..].IndexOfAny(['<', '>', '"', '|', '?', '*', ':']) >= 0
                    || path.Any(char.IsControl))
                    throw new InvalidDataException("Obsidian export folder contains invalid Windows path characters.");
            }
            Store(Setting.ObsidianExportFolder, json, "obsidianExportFolder", ObsidianExportFolder.Trim(), ObsidianExportFolder.Trim().Length == 0);
            Store(Setting.AutoExportToObsidian, json, "autoExportToObsidian", AutoExportToObsidian, !AutoExportToObsidian);
            Store(Setting.LibraryPreviewLines, json, "libraryPreviewLines", LibraryPreviewLines,
                LibraryPreviewLines == Configuration.DefaultLibraryPreviewLines);
            if (Includes(Setting.Microphone) || Includes(Setting.Playback) || Includes(Setting.MicrophoneMode) || Includes(Setting.FfmpegPath))
            {
                var capture = Section("capture");
                Store(Setting.Microphone, capture, "microphoneDeviceId", Microphone.Id);
                Store(Setting.Playback, capture, "playbackDeviceId", Playback.Id);
                Store(Setting.MicrophoneMode, capture, "microphoneMode",
                    JsonNamingPolicy.CamelCase.ConvertName(MicrophoneMode.Value.ToString()),
                    MicrophoneMode.Value == MicrophoneCaptureMode.WindowsDefault);
                var executable = FfmpegPath.Trim();
                if (Includes(Setting.FfmpegPath) && !all && !executable.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase) &&
                    !executable.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) && !File.Exists(Path.GetFullPath(executable)))
                    throw new InvalidDataException("FFmpeg executable not found. Choose an existing file or use the bundled FFmpeg.");
                Store(Setting.FfmpegPath, capture, "ffmpegPath", executable);
            }
            if (Includes(Setting.RecordingHotkey))
            {
                RecordingHotkey = RecordingHotkeyBinding.Parse(RecordingHotkey).Text;
                Store(Setting.RecordingHotkey, json, "recordingHotkey", RecordingHotkey,
                    RecordingHotkey == RecordingHotkeyBinding.DefaultShortcut);
            }
            Store(Setting.OfferRecordingOnMicrophoneUse, json, "offerRecordingOnMicrophoneUse", OfferRecordingOnMicrophoneUse, !OfferRecordingOnMicrophoneUse);
            if (Includes(Setting.MicrophoneApplications))
            {
                var applications = MicrophoneApplications.Split([',', ';', '\n', '\r'],
                    StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                Store(Setting.MicrophoneApplications, json, "microphoneApplications", JsonSerializer.SerializeToNode(applications), applications.Length == 0);
            }
            var endFields = new[] { Setting.NotifyOnSilence, Setting.SilenceMinutes, Setting.MeSilenceThresholdDb,
                Setting.ThemSilenceThresholdDb, Setting.NotifyOnMicrophoneRelease, Setting.MicrophoneReleaseSeconds };
            if (endFields.Any(Includes))
            {
                var end = Section("recordingEnd");
                var defaults = new RecordingEndSettings();
                Store(Setting.NotifyOnSilence, end, "notifyOnSilence", NotifyOnSilence, NotifyOnSilence == defaults.NotifyOnSilence);
                StoreInt(Setting.SilenceMinutes, end, "silenceMinutes", SilenceMinutes, "Silence duration", defaults.SilenceMinutes);
                StoreInt(Setting.MeSilenceThresholdDb, end, "meSilenceThresholdDb", MeSilenceThresholdDb, "Me silence threshold", defaults.MeSilenceThresholdDb);
                StoreInt(Setting.ThemSilenceThresholdDb, end, "themSilenceThresholdDb", ThemSilenceThresholdDb, "Them silence threshold", defaults.ThemSilenceThresholdDb);
                Store(Setting.NotifyOnMicrophoneRelease, end, "notifyOnMicrophoneRelease", NotifyOnMicrophoneRelease, NotifyOnMicrophoneRelease == defaults.NotifyOnMicrophoneRelease);
                StoreInt(Setting.MicrophoneReleaseSeconds, end, "microphoneReleaseSeconds", MicrophoneReleaseSeconds, "Microphone release delay", defaults.MicrophoneReleaseSeconds);
                if (end.Count == 0 && !prior.ContainsKey("recordingEnd")) json.Remove("recordingEnd");
            }
            StoreInt(Setting.TrimSilenceThresholdDb, json, "trimSilenceThresholdDb", TrimSilenceThresholdDb, "Trim silence threshold", -45);
            bool disableSummary = !all && Includes(Setting.Transcribe) && !Transcribe && Includes(Setting.Summary);
            if (Includes(Setting.Trim) || Includes(Setting.Transcribe) || Includes(Setting.Summary))
            {
                var stages = Section("stages");
                Store(Setting.Trim, stages, "trim", Trim);
                Store(Setting.Transcribe, stages, "transcribe", Transcribe);
                Store(Setting.Summary, stages, "summary", !disableSummary && Summary);
            }
            StoreInt(Setting.ChunkSeconds, json, "chunkSeconds", ChunkSeconds, "Chunk duration");
            Store(Setting.MeDisplayName, json, "meDisplayName", MeDisplayName.Trim(), MeDisplayName.Trim() == "Me");
            var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var editedPrompts = new List<PromptDocument>();
            if (transcription)
            {
                json["transcription"] = Api(TranscriptionEndpoint, TranscriptionModel, TranscriptionPrompt, TranscriptionKeyVariable);
                json["transcriptionMode"] = JsonNamingPolicy.CamelCase.ConvertName(SelectedTranscriptionMode.Value.ToString());
                json["localTranscription"] = new JsonObject
                {
                    ["modelPath"] = LocalModelPath.Trim(), ["runnerPath"] = LocalRunnerPath.Trim(),
                    ["language"] = LocalLanguage.Trim(), ["threads"] = ParseInteger(LocalThreads, "Local CPU threads")
                };
                AddKey(keys, TranscriptionKeyVariable.Trim(), NewTranscriptionKey);
                AddPromptEdit(editedPrompts, transcriptionDocument, TranscriptionPrompt);
            }
            if (summary)
            {
                json["summary"] = Api(SummaryEndpoint, SummaryModel, SummaryPrompt, SummaryKeyVariable);
                AddKey(keys, SummaryKeyVariable.Trim(), NewSummaryKey);
                AddPromptEdit(editedPrompts, summaryDocument, SummaryPrompt);
            }
            if (Includes(Setting.Reminders) || Includes(Setting.Startup))
            {
                var reminders = Section("reminders");
                Store(Setting.Startup, reminders, "runAtWindowsStartup", ReminderEditor.RunAtWindowsStartup, !ReminderEditor.RunAtWindowsStartup);
                Store(Setting.Reminders, reminders, "items", JsonSerializer.SerializeToNode(ReminderEditor.Snapshot().Items,
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), ReminderEditor.Items.Count == 0);
                if (reminders.Count == 0 && !prior.ContainsKey("reminders")) json.Remove("reminders");
            }
            var savedFields = Fields();
            string transcriptionKey = NewTranscriptionKey, summaryKey = NewSummaryKey;
            string updated = JsonNode.DeepEquals(json, JsonNode.Parse(original)) ? original :
                json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + (original.EndsWith('\n') ? Environment.NewLine : "");
            _ = ConfigurationLoader.Parse(updated, ConfigurationPath, validatePrompts: false);
            if (Includes(Setting.RecordingHotkey) && RecordingHotkey != originalRecordingHotkey) finishHotkey = prepareHotkey?.Invoke(RecordingHotkey);
            var result = await Task.Run(() =>
            {
                string? error = ConfigurationStore.Save(ConfigurationPath, original, updated, keys, setKey, editedPrompts, rollbackConfigurationOnKeyFailure: !all);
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
                if (Includes(Setting.RecordingHotkey)) originalRecordingHotkey = savedFields[(int)Setting.RecordingHotkey];
                if (transcription) originalTranscriptionMode = Enum.Parse<TranscriptionMode>(savedFields[(int)Setting.SelectedTranscriptionMode]);
            }
            var completeHotkey = finishHotkey; finishHotkey = null;
            completeHotkey?.Invoke(result.ConfigurationSaved);
            Saved = error is null;
            Message = error ?? (all || Includes(Setting.Microphone) || Includes(Setting.Playback) ||
                Includes(Setting.MicrophoneMode) || Includes(Setting.MeetingsRoot) || Includes(Setting.FfmpegPath) ||
                Includes(Setting.Trim) || Includes(Setting.Transcribe) || Includes(Setting.ChunkSeconds)
                ? "Saved. Capture changes apply to the next recording." : "Saved.");
            if (Saved)
            {
                if (disableSummary) Summary = false;
                if (disableSummary) savedFields[(int)Setting.Summary] = false.ToString();
                foreach (var setting in selection ?? Enum.GetValues<Setting>())
                    originalFields[(int)setting] = savedFields[(int)setting];
                if (transcription && NewTranscriptionKey == transcriptionKey) NewTranscriptionKey = "";
                if (summary && NewSummaryKey == summaryKey) NewSummaryKey = "";
                if (applySettings is not null)
                    await applySettings(ConfigurationLoader.Parse(updated, ConfigurationPath, validatePrompts: false));
            }
            return Saved;
        }
        catch (InvalidDataException ex) { AppDiagnostics.Error("settings", "Save", ex); Message = ex.Message; }
        catch (Exception error)
        {
            AppDiagnostics.Error("settings", "Save/apply", error);
            Message = AppDiagnostics.UserMessage(error, Saved ? "Settings saved, but could not be applied to the running app. Reopen Settings and retry; current recording retained." :
                "Cannot save all settings or prompts. Check paths and permissions; remaining edits are retained. Some files may already have been saved; secrets are not logged.");
        }
        finally { finishHotkey?.Invoke(false); saveGate.Release(); CanSave = true; Changed(); }
        return Saved;
    }

    private sealed class SaveScope : IDisposable
    {
        private readonly SettingsViewModel model;
        internal SaveScope(SettingsViewModel model) { this.model = model; model.pendingSaves++; }
        public void Dispose() => model.pendingSaves--;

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

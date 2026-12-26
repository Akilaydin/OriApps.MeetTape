using OriApps.MeetTape.Audio;
using OriApps.MeetTape.Platform.Windows;
using RecordingHotkeyBinding = OriApps.MeetTape.Platform.Windows.RecordingHotkey;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OriApps.MeetTape.Settings;

public sealed record Configuration
{
    public const int DefaultLibraryPreviewLines = 2;
    public const int MaxLibraryPreviewLines = 6;
    public int LibraryPreviewLines { get; init; } = DefaultLibraryPreviewLines;
    public string ObsidianExportFolder { get; init; } = "";
    public bool AutoExportToObsidian { get; init; }
    public required string MeetingsRoot { get; init; }
    public CaptureSettings Capture { get; init; } = new();
    public string RecordingHotkey { get; init; } = RecordingHotkeyBinding.DefaultShortcut;
    public bool OfferRecordingOnMicrophoneUse { get; init; }
    public List<string> MicrophoneApplications { get; init; } = [];
    public RecordingEndSettings RecordingEnd { get; init; } = new();
    public int TrimSilenceThresholdDb { get; init; } = -45;
    public StageSettings Stages { get; init; } = new();
    public int ChunkSeconds { get; init; } = 120;
    public string MeDisplayName { get; init; } = "Me";
    public ReminderSettings Reminders { get; init; } = new();
    public required ApiSettings Transcription { get; init; }
    public required ApiSettings Summary { get; init; }
    public TranscriptionMode TranscriptionMode { get; init; } = TranscriptionMode.CloudApi;
    public LocalTranscriptionSettings LocalTranscription { get; init; } = new();
}

public enum TranscriptionMode { CloudApi, Local, LocalBatch }

public sealed record RecordingEndSettings
{
    public bool NotifyOnSilence { get; init; } = true;
    public int SilenceMinutes { get; init; } = 5;
    public int MeSilenceThresholdDb { get; init; } = -40;
    public int ThemSilenceThresholdDb { get; init; } = -40;
    public bool NotifyOnMicrophoneRelease { get; init; }
    public int MicrophoneReleaseSeconds { get; init; } = 30;
}

public sealed record LocalTranscriptionSettings
{
    public string ModelPath { get; init; } = "";
    public string RunnerPath { get; init; } = "transcribe-cli.exe";
    public string Language { get; init; } = "ru";
    public int Threads { get; init; } = 4;
}

public sealed record CaptureSettings
{
    public string? MicrophoneDeviceId { get; init; }
    public string? PlaybackDeviceId { get; init; }
    public MicrophoneCaptureMode MicrophoneMode { get; init; } = MicrophoneCaptureMode.WindowsDefault;
    public string FfmpegPath { get; init; } = "ffmpeg";
}

public enum MicrophoneCaptureMode { WindowsDefault, WindowsCommunications }

public sealed record StageSettings
{
    public bool Trim { get; init; } = true;
    public bool Transcribe { get; init; } = true;
    public bool Summary { get; init; }
}

public sealed record ReminderSettings
{
    public bool RunAtWindowsStartup { get; init; }
    public List<RecordingReminder> Items { get; init; } = [];
}

public sealed record RecordingReminder
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string MeetingName { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public DateOnly? Date { get; init; }
    public TimeOnly Time { get; init; }
    // 0 = one-time. Bits 0–6 = Monday–Sunday.
    public int RepeatDays { get; init; }

    public static int DayBit(DayOfWeek day) => 1 << ((int)day + 6) % 7;
    public bool RepeatsOn(DayOfWeek day) => (RepeatDays & DayBit(day)) != 0;
}

public sealed record ApiSettings
{
    public required string Endpoint { get; init; }
    public required string Model { get; init; }
    public string ApiKeyEnvironmentVariable { get; init; } = "MEETTAPE_API_KEY";
    public required string PromptFile { get; init; }
}

public sealed record LoadedConfiguration(Configuration Settings, string Directory)
{
    public string? ObsidianExportFolder => string.IsNullOrWhiteSpace(Settings.ObsidianExportFolder)
        ? null : Resolve(Settings.ObsidianExportFolder.Trim());
    public string MeetingsRoot => Resolve(Settings.MeetingsRoot);
    public string Resolve(string path) => Path.GetFullPath(path, Directory);
    public string ReadPrompt(ApiSettings api, string stage = "API") => ReadPrompt(api, stage, null);

    internal string ReadPrompt(ApiSettings api, string stage, IReadOnlyDictionary<string, string>? edits)
    {
        string prompt;
        try
        {
            string path = Resolve(api.PromptFile);
            prompt = edits is not null && edits.TryGetValue(path, out string? edited) ? edited : File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { throw new InvalidDataException($"The {stage} prompt file was not found. Check its path in Settings."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { throw new InvalidDataException($"Cannot read the {stage} prompt file. Check its path and permissions in Settings."); }
        if (string.IsNullOrWhiteSpace(prompt))
            throw new InvalidDataException($"The {stage} prompt file is empty. Add instructions to the file configured in Settings.");
        return prompt;
    }
}

public static class ConfigurationLoader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static LoadedConfiguration Load(string path) =>
        Parse(File.ReadAllText(Path.GetFullPath(path)), path, validatePrompts: true);

    internal static LoadedConfiguration LoadForCapture(string path) =>
        Parse(File.ReadAllText(Path.GetFullPath(path)), path, validatePrompts: false);

    internal static LoadedConfiguration Parse(string json, string path, bool validatePrompts,
        IReadOnlyDictionary<string, string>? promptEdits = null)
    {
        string fullPath = Path.GetFullPath(path);
        Configuration settings;
        try
        {
            settings = JsonSerializer.Deserialize<Configuration>(json, Options)
                ?? throw new InvalidDataException("Configuration must be a JSON object.");
        }
        catch (JsonException)
        {
            // JSON exception messages can contain user-supplied secrets or content.
            throw new InvalidDataException("Invalid configuration JSON: check required fields, types and unknown properties.");
        }

        if (string.IsNullOrWhiteSpace(settings.MeetingsRoot))
            throw new InvalidDataException("meetingsRoot is required.");
        if (settings.ChunkSeconds <= 0 || settings.ChunkSeconds > AudioChunker.MaxChunkSeconds)
            throw new InvalidDataException($"chunkSeconds must be between 1 and {AudioChunker.MaxChunkSeconds} to stay within the 8 MiB MP3 API limit; recommended 60-180.");
        if (string.IsNullOrWhiteSpace(settings.MeDisplayName) || settings.MeDisplayName.Length > 80
            || settings.MeDisplayName.Any(char.IsControl))
            throw new InvalidDataException("meDisplayName must be 1–80 characters without control characters.");
        if (settings.Capture is null || settings.Stages is null || settings.Reminders is null || settings.Reminders.Items is null)
            throw new InvalidDataException("capture, stages and reminders must not be null.");
        if (settings.RecordingEnd is not { } end
            || end.SilenceMinutes is < 1 or > 120
            || end.MeSilenceThresholdDb is < -90 or > -10
            || end.ThemSilenceThresholdDb is < -90 or > -10
            || end.MicrophoneReleaseSeconds is < 5 or > 600
            || settings.TrimSilenceThresholdDb is < -90 or > -10)
            throw new InvalidDataException("Invalid recording end settings. Check silence thresholds and notification delays.");
        if (settings.MicrophoneApplications is null || settings.MicrophoneApplications.Count > 100
            || settings.MicrophoneApplications.Any(name => !MicrophoneApplicationFilter.IsValid(name)))
            throw new InvalidDataException("Enter up to 100 microphone application process names (e.g. ms-teams.exe, Zoom.exe).");
        var reminderIds = new HashSet<Guid>();
        foreach (var reminder in settings.Reminders.Items)
        {
            if (reminder is null || reminder.Id == Guid.Empty || !reminderIds.Add(reminder.Id)
                || reminder.MeetingName is null || reminder.MeetingName.Length > 120
                || reminder.RepeatDays < 0 || reminder.RepeatDays > 127
                || (reminder.RepeatDays == 0) != (reminder.Date is not null)
                || (reminder.RepeatDays != 0 && reminder.Date is not null))
                throw new InvalidDataException("Invalid reminder. Choose a date for one-time reminders, or 1–7 repeat days.");
        }
        if (settings.Stages.Summary && !settings.Stages.Transcribe)
            throw new InvalidDataException("stages.summary requires stages.transcribe to be enabled.");
        if (string.IsNullOrWhiteSpace(settings.Capture.FfmpegPath))
            throw new InvalidDataException("capture.ffmpegPath is required.");
        if (!Enum.IsDefined(settings.Capture.MicrophoneMode))
            throw new InvalidDataException("capture.microphoneMode must be windowsDefault or windowsCommunications.");
        if (settings.LibraryPreviewLines is < 1 or > Configuration.MaxLibraryPreviewLines)
            throw new InvalidDataException($"libraryPreviewLines must be between 1 and {Configuration.MaxLibraryPreviewLines}.");
        _ = RecordingHotkey.Parse(settings.RecordingHotkey);
        ValidateApi(settings.Transcription, "transcription");
        ValidateApi(settings.Summary, "summary");
        if (!Enum.IsDefined(settings.TranscriptionMode) || settings.LocalTranscription is null
            || string.IsNullOrWhiteSpace(settings.LocalTranscription.RunnerPath)
            || settings.LocalTranscription.ModelPath is null
            || settings.LocalTranscription.Threads is < 1 or > 64
            || settings.LocalTranscription.Language is null || settings.LocalTranscription.Language.Length is < 2 or > 16
            || settings.LocalTranscription.Language.Any(c => !(char.IsAsciiLetter(c) || c == '-')))
            throw new InvalidDataException("Invalid local transcription settings. Check model, engine and language in Settings.");

        settings = settings with { Capture = settings.Capture with
        {
            FfmpegPath = ResolveFfmpegPath(settings.Capture.FfmpegPath, AppContext.BaseDirectory)
        } };
        var loaded = new LoadedConfiguration(settings, Path.GetDirectoryName(fullPath)!);
        _ = loaded.MeetingsRoot;
        _ = loaded.ObsidianExportFolder;
        if (validatePrompts)
        {
            if (settings.Stages.Transcribe && settings.TranscriptionMode == TranscriptionMode.CloudApi)
                _ = loaded.ReadPrompt(settings.Transcription, "transcription", promptEdits);
            if (settings.Stages.Summary)
                _ = loaded.ReadPrompt(settings.Summary, "summary", promptEdits);
        }
        return loaded;
    }

    internal static string ResolveFfmpegPath(string configured, string executableDirectory)
    {
        if (configured.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase) ||
            configured.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
        {
            string adjacent = Path.Combine(executableDirectory, "ffmpeg.exe");
            if (File.Exists(adjacent)) return adjacent;
        }
        return configured;
    }

    internal static void ValidateApi(ApiSettings api, string name)
    {
        if (api is null) throw new InvalidDataException($"{name} settings are required.");
        if (string.IsNullOrWhiteSpace(api.Model)) throw new InvalidDataException($"{name}.model is required.");
        if (string.IsNullOrWhiteSpace(api.PromptFile)) throw new InvalidDataException($"{name}.promptFile is required.");
        if (!ApiKeyProvider.ValidEnvironmentName(api.ApiKeyEnvironmentVariable))
            throw new InvalidDataException($"{name}.apiKeyEnvironmentVariable is missing or invalid.");
        if (!Uri.TryCreate(api.Endpoint, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && endpoint.IsLoopback))
            || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new InvalidDataException($"{name}.endpoint must use HTTPS (HTTP allowed only for localhost), without credentials, query or fragment.");
    }
}

public static class ApiKeyProvider
{
    public static string Get(ApiSettings settings, Func<string, EnvironmentVariableTarget, string?>? readEnvironment = null)
    {
        string variable = settings.ApiKeyEnvironmentVariable;
        if (!ValidEnvironmentName(variable)) throw new InvalidDataException("API key environment variable name is missing or invalid.");
        readEnvironment ??= Environment.GetEnvironmentVariable;
        string? key;
        try
        {
            key = readEnvironment(variable, EnvironmentVariableTarget.Process);
            if (string.IsNullOrWhiteSpace(key)) key = readEnvironment(variable, EnvironmentVariableTarget.User);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        { throw new InvalidDataException($"Cannot read API key environment variable '{variable}'. Check the key in Settings."); }
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl))
            throw new InvalidDataException($"API key environment variable '{variable}' is missing, empty or invalid. Set the key in Settings.");
        return key;
    }

    internal static bool ValidEnvironmentName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 32767 && !name.Contains('=') && !name.Any(char.IsControl);
}

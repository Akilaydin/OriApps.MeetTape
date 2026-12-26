using OriApps.MeetTape.Audio;
using OriApps.MeetTape.Diagnostics;
using OriApps.MeetTape.Platform.Windows;
using OriApps.MeetTape.Processing;
using OriApps.MeetTape.Sessions;
using OriApps.MeetTape.Settings;
using OriApps.MeetTape.Updates;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Avalonia.Threading;

namespace OriApps.MeetTape.Desktop;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private IDesktopController? controller;
    private readonly Action<OperationNotice>? notifyRecording;
    private string recordingShortcut = RecordingHotkey.DefaultShortcut;
    public string RecordingShortcut => recordingShortcut;
    public string RecordingShortcutText => recordingShortcut + " · Start / Stop";
    internal void SetRecordingShortcut(string shortcut)
    {
        string text = RecordingHotkey.Parse(shortcut).Text;
        if (recordingShortcut == text) return;
        recordingShortcut = text; Changed();
    }
    private bool notificationActive;
    private bool meNotificationUnavailable, themNotificationUnavailable;
    private string? meNotificationDeviceId, themNotificationDeviceId;
    private readonly Queue<OperationNotice> processingIssues = new();
    private DesktopSnapshot snapshot = new(new(false, TimeSpan.Zero, 0, 0, null), [], null, null, false, null);
    private readonly SemaphoreSlim refreshGate = new(1);
    private bool busy;
    private CancellationTokenSource? activeExport;
    private bool importing;
    private bool updating;
    private bool checkingUpdates;
    private Task<Velopack.UpdateInfo?>? pendingFeedCheck;
    private bool updateAvailable;
    private bool shutdownStarted;
    private SessionRow? selected;
    private SessionRow[] allSessions = [];
    private string searchText = "";
    public int LibraryPreviewLines { get; private set; } = Configuration.DefaultLibraryPreviewLines;

    internal void SetLibraryPreviewLines(int lines)
    {
        if (LibraryPreviewLines == lines) return;
        LibraryPreviewLines = lines;
        PropertyChanged?.Invoke(this, new(nameof(LibraryPreviewLines)));
    }
    private readonly MeetingDocuments documents = new();
    private readonly HashSet<string> tagFilters = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? activeSearch;
    private Dictionary<string, string> documentMatches = new(StringComparer.OrdinalIgnoreCase);
    private string? searchPreferencesPath;

    internal void LoadSearchPreferences(string directory)
    {
        searchPreferencesPath = Path.Combine(directory, "library-search.json");
        try
        {
            if (!File.Exists(searchPreferencesPath)) return;
            var saved = System.Text.Json.JsonSerializer.Deserialize<bool[]>(File.ReadAllText(searchPreferencesPath));
            if (saved is not { Length: 5 }) return;
            (searchTitle, searchDate, searchTags, searchSummary, searchTranscript) = (saved[0], saved[1], saved[2], saved[3], saved[4]);
            ApplySearchChange();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { AppDiagnostics.Error("ui", "Load library search preferences", ex); }
    }

    private void SaveSearchPreferences()
    {
        if (searchPreferencesPath is not { } target) return;
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(new[] { SearchTitle, SearchDate, SearchTags, SearchSummary, SearchTranscript }));
            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnostics.Error("ui", "Save library search preferences", ex);
            try { File.Delete(temporary); } catch (Exception err) when (err is IOException or UnauthorizedAccessException) { }
        }
    }
    private bool searchTitle = true, searchDate = true, searchTags = true, searchSummary = true, searchTranscript = true;
    public bool SearchTitle { get => searchTitle; set => SetSearchScope(ref searchTitle, value); }
    public bool SearchDate { get => searchDate; set => SetSearchScope(ref searchDate, value); }
    public bool SearchTags { get => searchTags; set => SetSearchScope(ref searchTags, value); }
    public bool SearchSummary { get => searchSummary; set => SetSearchScope(ref searchSummary, value); }
    public bool SearchTranscript { get => searchTranscript; set => SetSearchScope(ref searchTranscript, value); }
    public bool SearchingDocuments { get; private set; }
    public string SearchScopeLabel
    {
        get
        {
            string[] fields = [SearchTitle ? "Title" : "", SearchDate ? "Date" : "", SearchTags ? "Tags" : "",
                SearchSummary ? "Summary" : "", SearchTranscript ? "Transcript" : ""];
            var active = fields.Where(name => name.Length > 0).ToArray();
            return active.Length switch { 0 => "No fields", 5 => "All fields", _ => string.Join(", ", active) };
        }
    }

    public bool HasLibraryFilters => statusFilter != 0 || HasTagFilters;
    public string LibraryCountLabel => Sessions.Count == allSessions.Length && !HasLibraryFilters && string.IsNullOrWhiteSpace(SearchText)
        ? $"{Sessions.Count}" : $"{Sessions.Count} of {allSessions.Length} meetings";
    public IReadOnlyList<LibraryFilterChip> LibraryFilterChips =>
        (statusFilter == 0 ? Enumerable.Empty<LibraryFilterChip>() : [new(StatusFilters[statusFilter], true)])
        .Concat(tagFilters.OrderBy(tag => tag, StringComparer.CurrentCultureIgnoreCase).Select(tag => new LibraryFilterChip(tag, false))).ToArray();

    public void RemoveTagFilter(string tag)
    {
        if (!tagFilters.Remove(tag)) return;
        UpdateSessionList();
        Changed();
    }

    public bool HasTagFilters => tagFilters.Count > 0;
    public string ActiveTagFilters => string.Join(", ", tagFilters);
    public IReadOnlyList<string> KnownTags { get; private set; } = [];
    internal IReadOnlyList<string> RecentTags { get; private set; } = [];
    private int statusFilter;
    public IReadOnlyList<string> StatusFilters { get; } =
        ["All statuses", "Unprocessed", "Processing", "Paused", "Failed", "Completed", "Canceled"];
    public int StatusFilter
    {
        get => statusFilter;
        set
        {
            if (value < 0 || value >= StatusFilters.Count || value == statusFilter) return;
            statusFilter = value;
            UpdateSessionList();
            Changed();
        }
    }

    private void SetSearchScope(ref bool field, bool value)
    {
        if (field == value) return;
        field = value;
        SaveSearchPreferences();
        ApplySearchChange();
    }

    private void ApplySearchChange()
    {
        documentMatches.Clear();
        UpdateSessionList();
        StartDocumentSearch(debounce: true);
        Changed();
    }

    public void ToggleTagFilter(string tag)
    {
        if (!tagFilters.Add(tag)) tagFilters.Remove(tag);
        UpdateSessionList();
        Changed();
    }

    public void ClearTagFilters()
    {
        tagFilters.Clear();
        UpdateSessionList();
        Changed();
    }

    private void StartDocumentSearch(bool debounce)
    {
        activeSearch?.Cancel();
        var query = searchText.Trim();
        if (query.Length == 0 || !allSessions.Any(row => (SearchSummary && row.HasSummary) || (SearchTranscript && row.HasTranscript)))
        {
            activeSearch = null;
            SearchingDocuments = false;
            return;
        }
        SearchingDocuments = debounce || SearchingDocuments;
        activeSearch = new();
        _ = FindDocumentsAsync(query, SearchSummary, SearchTranscript, allSessions, debounce, activeSearch);
    }

    private async Task FindDocumentsAsync(string query, bool summary, bool transcript,
        SessionRow[] rows, bool debounce, CancellationTokenSource request)
    {
        try
        {
            var token = request.Token;
            if (debounce) await Task.Delay(180, token);
            var results = await Task.Run(() =>
            {
                var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    string? match = summary && row.HasSummary ? documents.Find(row.Directory, "summary.md", query, token) : null;
                    if (match is not null) found[row.Directory] = $"Summary: {match}";
                    else if (transcript && row.HasTranscript && documents.Find(row.Directory, "transcription.md", query, token) is { } speech)
                        found[row.Directory] = $"Transcript: {speech}";
                }
                return found;
            }, token);
            if (!ReferenceEquals(activeSearch, request)) return;
            documentMatches = results;
            UpdateSessionList();
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(activeSearch, request))
            {
                activeSearch = null;
                SearchingDocuments = false;
                Changed();
            }
            request.Dispose();
        }
    }

    internal SessionRow? CurrentMeeting(SessionRow row) => allSessions.FirstOrDefault(item => SameMeeting(item, row));

    internal Task SaveMeetingTitleAsync(SessionRow row, string? title) => SaveLibraryAsync(row,
        (path, id) => MeetingLibraryMetadata.SaveTitle(path, id, title));

    internal Task SaveMeetingTagsAsync(SessionRow row, string[] tags) => SaveLibraryAsync(row,
        (path, id) => MeetingLibraryMetadata.SaveTags(path, id, tags));

    private async Task SaveLibraryAsync(SessionRow row, Action<string, Guid> save)
    {
        if (!row.CanEditLibrary || row.Id is not { } id || shutdownStarted)
            throw new InvalidOperationException("The selected meeting cannot be changed.");
        await Task.Run(() => save(row.Directory, id));
        await RefreshAsync();
    }
    public ObservableCollection<SessionRow> Sessions { get; } = [];
    public string SearchText
    {
        get => searchText;
        set
        {
            if (searchText == value) return;
            searchText = value ?? "";
            ApplySearchChange();
        }
    }
    public SessionRow? SelectedSession { get => selected; set { selected = value; Changed(); } }
    public string CaptureText => snapshot.Capture.IsActive ? "Recording — " + snapshot.Capture.Duration.ToString(@"hh\:mm\:ss") :
        snapshot.Capture.Error is not null ? "Recording stopped with errors" : controller is null ? "Open Settings to configure MeetTape" : "Ready";
    public string RecordLabel => snapshot.Capture.IsActive ? "Stop recording" : "Start recording";
    public string CaptureHeading => IsRecording ? "Recording" : IsNaming ? (IsNamingImport ? "Media imported" : "Recording saved") : IsPreparing ? "Preparing audio" :
        snapshot.Capture.Error is not null ? "Recording stopped with errors" : controller is null ? "Setup required" : "Ready";
    public string RecordingDuration => snapshot.Capture.Duration.ToString(@"hh\:mm\:ss");
    public string MeCaptureLabel => IsMeMuted ? "Me: microphone muted" :
        snapshot.Capture.MeUnavailable is null ? "Me: microphone" : "Me: microphone unavailable";
    public string ThemCaptureLabel => snapshot.Capture.ThemUnavailable is null ? "Them: system playback" : "Them: playback unavailable";
    public bool HasCaptureWarning => snapshot.Capture.IsActive
        && (snapshot.Capture.MeUnavailable is not null || snapshot.Capture.ThemUnavailable is not null);
    public string CaptureWarning => string.Join(" ", new[] { snapshot.Capture.MeUnavailable, snapshot.Capture.ThemUnavailable }
        .OfType<string>());
    public string ProcessingText
    {
        get
        {
            int canceled = snapshot.Sessions.Count(s => s.Data?.JobState == JobState.Canceled);
            string active = ActiveProcessingText;
            return canceled == 0 ? active : active == "No active jobs" ? $"Processing canceled: {canceled}" : $"{active}; {canceled} canceled";
        }
    }
    private string ActiveProcessingText
    {
        get
        {
            if (IsRecording) return HasProcessingErrors || snapshot.Sessions.Any(s => s.Data is { RecordingState: RecordingState.Recorded, JobState: JobState.Paused })
                ? "Processing deferred; jobs paused" : "Processing deferred during recording";
            if (snapshot.AwaitingTitleDirectory is not null) return "Processing deferred: finish naming";
            var meetings = snapshot.Sessions.Select(s => s.Data).OfType<SessionData>()
                .Where(s => s.RecordingState == RecordingState.Recorded).ToArray();
            var jobs = meetings.Where(ProcessingJobs.Eligible).ToArray();
            int paused = meetings.Count(s => s.JobState == JobState.Paused);
            if (HasProcessingErrors && paused == 0) paused = 1;
            if (jobs.Length > 0 && paused > 0) return $"Processing: {jobs.Length} jobs; {paused} paused";
            if (paused > 0) return "Processing paused: open MeetTape";
            if (snapshot.Preparing) return "Preparing audio";
            if (jobs.Length > 0)
            {
                bool retrying = jobs.All(s => s.Retry is { } retry && retry.NextAttemptUtc > DateTimeOffset.UtcNow);
                if (retrying) return jobs.Length == 1 ? "Processing: retry scheduled" : $"Processing: {jobs.Length} jobs waiting to retry";
                if (jobs.Length > 1) return $"Processing: {jobs.Length} jobs";
                var job = jobs[0];
                if (job.Stages.TryGetValue("transcribe", out var transcription) && transcription.Status != StageState.Completed
                    && transcription.TotalChunks is > 0)
                    return $"Processing: {transcription.CompletedChunks}/{transcription.TotalChunks} chunks";
                return job.Stages.FirstOrDefault(s => s.Value.Status == StageState.Running).Key switch
                {
                    "prepare" => "Preparing audio",
                    "assemble" => "Assembling transcript",
                    "summary" => "Processing: Summary",
                    _ => "Processing queued"
                };
            }
            if (meetings.Any(s => s.JobState != JobState.Canceled && s.Stages.TryGetValue("trim", out var trim) && trim.Enabled && trim.Status != StageState.Completed))
                return "Waiting for trim choice";
            return meetings.Any(s => s.JobState == JobState.Completed) ? "Processing complete" : "No active jobs";
        }
    }
    public string TrayText => $"MeetTape — {CaptureText} · {ProcessingText}" +
        (HasError || HasProcessingErrors ? " · Error: open MeetTape" : "");
    public bool CanRecord => controller is not null && !busy && !updating && !shutdownStarted && NamingDirectory is null && snapshot.AwaitingTitleDirectory is null;
    public bool CanExportAll => CanRecord && activeExport is null;
    public bool CanImportMedia => CanRecord && !IsRecording && !IsPreparing;
    public bool CanMuteMe => IsRecording && !busy && !updating && !shutdownStarted && controller is not null;
    public bool CanProcess => controller is not null && !busy && !updating && !shutdownStarted && !snapshot.Capture.IsActive && selected is not null && NamingDirectory is null;
    public bool CanPrepare => CanProcess && selected!.NeedsPreparation;
    public bool CanRecover => CanProcess && selected!.CanRecover && snapshot.AwaitingTitleDirectory is null
        && !(snapshot.Preparing && string.Equals(snapshot.PreparationDirectory, selected.Directory, StringComparison.OrdinalIgnoreCase));
    public bool CanResume => CanProcess && selected!.CanResume;
    public bool HasCancelableSelection => selected?.CanCancel == true;
    public bool CanCancelProcessing => controller is not null && !busy && !updating && !shutdownStarted && NamingDirectory is null
        && HasCancelableSelection && (!snapshot.Capture.IsActive || !string.Equals(selected!.Directory, snapshot.Capture.RecordingDirectory, StringComparison.OrdinalIgnoreCase));
    public bool CanCancelNamedRecording => CanName && controller is not null && !shutdownStarted && !snapshot.Capture.IsActive;
    public bool CanSummary => CanProcess && selected!.CanRequestSummary;
    public bool CanDeleteRecording => CanProcess && selected!.CanDelete && snapshot.AwaitingTitleDirectory is null
        && !(snapshot.Preparing && string.Equals(snapshot.PreparationDirectory, selected.Directory, StringComparison.OrdinalIgnoreCase));
    public string SummaryLabel => selected?.CanRestoreSummary == true ? "Restore Summary" : "Request Summary";
    public bool CanOpen => selected is not null;
    public bool CanEditMeeting => selected?.CanEditLibrary == true && !busy && !updating && !shutdownStarted;
    public bool CanOpenTranscript => selected?.HasTranscript == true;
    public bool CanOpenSummary => selected?.HasSummary == true;
    public bool CanCopyDocument => CanOpenTranscript || CanOpenSummary;
    public bool CanConfigure => !busy && !updating && !shutdownStarted;
    public bool CanUpdate => CanConfigure && !checkingUpdates && !FeedCheckInProgress && !snapshot.Capture.IsActive && NamingDirectory is null && snapshot.AwaitingTitleDirectory is null;
    private bool FeedCheckInProgress => pendingFeedCheck is { IsCompleted: false };
    public bool CanCheckUpdates => !updating && !shutdownStarted && !checkingUpdates && !FeedCheckInProgress;
    public bool CanApplyUpdate => CanUpdate && updateAvailable;
    private string currentVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "unknown";
    public string CurrentVersion { get => currentVersion; internal set { currentVersion = value; Changed(); } }
    public string AvailableVersion { get; private set; } = "Not checked";
    private string updateStatus = "Updates are checked automatically.";
    public string UpdateStatus { get => updateStatus; internal set { updateStatus = value; Changed(); } }
    public bool IsUpdating => updating;
    public int UpdateProgress { get; private set; }
    public bool IsBusy => busy;
    public bool IsRecording => snapshot.Capture.IsActive;
    public bool IsMeMuted => IsRecording && snapshot.Capture.MeMuted;
    public string MuteMeLabel => IsMeMuted ? "Unmute Me" : "Mute Me";
    public double MeLevel => IsRecording && !IsMeMuted ? snapshot.Capture.MeLevel * 100 : 0;
    public double ThemLevel => IsRecording ? snapshot.Capture.ThemLevel * 100 : 0;
    public bool HasError => ErrorText.Length > 0;
    public string ErrorSummary => Brief(ErrorText);
    public bool HasProcessingIssues => processingIssues.Count > 0;
    public bool HasProcessingErrors => processingIssues.Any(n => n.Kind == NoticeKind.Error);
    public string ProcessingIssueSummary => HasProcessingErrors
        ? "Background processing reported an error. Open the affected meeting's Details."
        : "Background processing reported warnings. Open the affected meeting's Details.";
    public bool IsPreparing => snapshot.Preparing;
    public string ErrorText { get; private set; } = "";
    private IDisposable? infoDismissal;
    private int infoVersion;
    internal Func<Action, IDisposable> ScheduleInfoDismissal { get; init; } =
        action => DispatcherTimer.RunOnce(action, TimeSpan.FromSeconds(3));
    public string InfoText { get; private set; } = "";
    public bool HasInfoNotice => InfoText.Length != 0;
    public string SelectedDiagnostic => selected?.Diagnostic ?? "";
    public string SelectedDiagnosticSummary => Brief(SelectedDiagnostic);
    public string SelectedMeetingDetails => selected is null ? "The selected meeting is no longer available." :
        $"{selected.Title}\n{selected.Date}\nDuration: {selected.Duration}\nStatus: {selected.DisplayStatus}\n{selected.Status}\n{selected.Progress}\n\n{selected.Details}\n\n{selected.Diagnostic}";
    private static string Brief(string text)
    {
        int end = text.IndexOfAny(['\r', '\n']);
        string first = end < 0 ? text : text[..end];
        int sentence = first.IndexOf(". ", StringComparison.Ordinal);
        if (sentence >= 0) first = first[..(sentence + 1)];
        return first.Length <= 180 ? first : first[..180] + "…";
    }
    public string? NamingDirectory { get; private set; }
    private string[] namingTags = [];
    private bool namingTagsChanged;
    internal IReadOnlyList<string> NamingTags => namingTags;

    internal void UpdateNamingTags(string[] tags)
    {
        namingTags = tags;
        namingTagsChanged = true;
    }

    public bool IsNaming => NamingDirectory is not null;
    public string MeetingTitle { get; set; } = "";
    public bool CanName => IsNaming && !busy && !updating;
    public bool IsNamingImport => NamingDirectory is { } directory &&
        snapshot.Sessions.Any(s => s.Directory == directory && s.Data?.ImportedMedia == true);
    public string NamingHeading => IsNamingImport ? "Name imported media" : "Finish your recording";
    public string NamingInstructions => IsNamingImport ? "Give it a name, then continue processing." :
        "Give it a name, then continue processing or start another recording.";
    public bool CanStartNextRecording => CanName && !IsNamingImport && controller is not null && !shutdownStarted && !snapshot.Capture.IsActive;
    public bool ShowTrim => snapshot.Suggestion is not null && snapshot.PreparationDirectory is { } directory
        && snapshot.Sessions.Any(s => s.Directory == directory && s.Data?.Stages.TryGetValue("trim", out var trim) == true
            && s.Data.JobState != JobState.Canceled && trim.Enabled && trim.Status != StageState.Completed);
    public bool CanTrim => ShowTrim && !busy && !updating && !snapshot.Preparing && !snapshot.Capture.IsActive;
    public string TrimText => snapshot.Suggestion?.HasActivity == false
        ? "No activity detected. Full recording suggested; originals retained."
        : "Suggested interval based on audio activity. Adjust the boundaries if needed; originals retained.";
    private string trimStart = "", trimEnd = "";
    private double trimStartPosition, trimEndPosition, trimDurationSeconds;
    private bool trimStartEdited, trimEndEdited, synchronizingTrim;
    private const double MinimumTrimInterval = 1d / 48000;
    public string TrimStart
    {
        get => trimStart;
        set
        {
            if (trimStart == value) return;
            trimStart = value ?? "";
            trimStartEdited = true;
            SyncPositionsFromTimes();
            PropertyChanged?.Invoke(this, new(nameof(TrimStart)));
        }
    }
    public string TrimEnd
    {
        get => trimEnd;
        set
        {
            if (trimEnd == value) return;
            trimEnd = value ?? "";
            trimEndEdited = true;
            SyncPositionsFromTimes();
            PropertyChanged?.Invoke(this, new(nameof(TrimEnd)));
        }
    }
    public double TrimDurationSeconds => trimDurationSeconds;
    public string TrimDurationText => "Duration: " + FormatTrimTime(trimDurationSeconds);
    public double TrimStartSliderMaximum => Math.Max(0, trimEndPosition - MinimumTrimInterval);
    public double TrimEndSliderMinimum => Math.Min(trimDurationSeconds, trimStartPosition + MinimumTrimInterval);
    public double TrimStartPosition
    {
        get => trimStartPosition;
        set
        {
            if (synchronizingTrim) return;
            double next = Math.Clamp(value, 0, TrimStartSliderMaximum);
            if (Math.Abs(next - trimStartPosition) < 0.0001) return;
            trimStartPosition = next;
            trimStartEdited = false;
            trimStart = FormatTrimTime(next);
            PropertyChanged?.Invoke(this, new(nameof(TrimStart)));
            PropertyChanged?.Invoke(this, new(nameof(TrimEndSliderMinimum)));
            PropertyChanged?.Invoke(this, new(nameof(TrimStartPosition)));
            SyncPositionsFromTimes();
        }
    }
    public double TrimEndPosition
    {
        get => trimEndPosition;
        set
        {
            if (synchronizingTrim) return;
            double next = Math.Clamp(value, TrimEndSliderMinimum, trimDurationSeconds);
            if (Math.Abs(next - trimEndPosition) < 0.0001) return;
            trimEndPosition = next;
            trimEndEdited = false;
            trimEnd = FormatTrimTime(next);
            PropertyChanged?.Invoke(this, new(nameof(TrimEnd)));
            PropertyChanged?.Invoke(this, new(nameof(TrimStartSliderMaximum)));
            PropertyChanged?.Invoke(this, new(nameof(TrimEndPosition)));
            SyncPositionsFromTimes();
        }
    }
    private void SyncPositionsFromTimes()
    {
        if (!AudioTrimmer.TryParseTime(trimStart, out double parsedStart)
            || !AudioTrimmer.TryParseTime(trimEnd, out double parsedEnd)) return;
        double start = trimStartEdited ? parsedStart : trimStartPosition;
        double end = trimEndEdited ? parsedEnd : trimEndPosition;
        if (start < 0 || !AudioTrimmer.HasAtLeastOneSample(start, end) || end > trimDurationSeconds) return;
        synchronizingTrim = true;
        try
        {
            trimStartPosition = start;
            trimEndPosition = end;
            NotifyTrimPositions();
        }
        finally { synchronizingTrim = false; }
    }
    private void NotifyTrimPositions()
    {
        PropertyChanged?.Invoke(this, new(nameof(TrimStartSliderMaximum)));
        PropertyChanged?.Invoke(this, new(nameof(TrimEndSliderMinimum)));
        PropertyChanged?.Invoke(this, new(nameof(TrimStartPosition)));
        PropertyChanged?.Invoke(this, new(nameof(TrimEndPosition)));
    }
    private static string FormatTrimTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        return time.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture) +
            (Math.Abs(seconds - Math.Floor(seconds)) < 0.0000001 ? "" : time.ToString(@"\.fff", CultureInfo.InvariantCulture));
    }
    private void InitializeTrim(TrimSuggestion suggestion, double duration)
    {
        synchronizingTrim = true;
        try
        {
            trimDurationSeconds = duration;
            trimStartPosition = suggestion.StartSeconds;
            trimEndPosition = suggestion.EndSeconds;
            trimStart = FormatTrimTime(trimStartPosition);
            trimEnd = FormatTrimTime(trimEndPosition);
            trimStartEdited = trimEndEdited = false;
            PropertyChanged?.Invoke(this, new(nameof(TrimDurationSeconds)));
            PropertyChanged?.Invoke(this, new(nameof(TrimDurationText)));
            NotifyTrimPositions();
            PropertyChanged?.Invoke(this, new(nameof(TrimStart)));
            PropertyChanged?.Invoke(this, new(nameof(TrimEnd)));
        }
        finally { synchronizingTrim = false; }
    }
    private void UpdateTrimDuration(double duration)
    {
        if (duration == trimDurationSeconds) return;
        synchronizingTrim = true;
        try
        {
            trimDurationSeconds = duration;
            PropertyChanged?.Invoke(this, new(nameof(TrimDurationSeconds)));
            PropertyChanged?.Invoke(this, new(nameof(TrimDurationText)));
            NotifyTrimPositions();
        }
        finally { synchronizingTrim = false; }
    }
    public string PreparationText => snapshot.Preparing ? "Preparing audio… Start can cancel preparation." : "";
    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel(IDesktopController? controller = null, Action<OperationNotice>? notifyRecording = null)
    {
        this.notifyRecording = notifyRecording;
        if (controller is not null) AttachController(controller);
    }

    internal void AttachController(IDesktopController controller)
    {
        this.controller = controller;
        controller.Notice += OnNotice;
        controller.RecordingChanged += OnRecordingChanged;
        Changed();
    }

    private void OnRecordingChanged(CaptureStatus status) => Dispatcher.UIThread.Post(() =>
    {
        if (status.IsActive != notificationActive)
        {
            notificationActive = status.IsActive;
            meNotificationDeviceId = status.MeDevice?.Id;
            themNotificationDeviceId = status.ThemDevice?.Id;
            SendRecordingNotification(new(status.Error is null ? NoticeKind.Information : NoticeKind.Error,
                status.IsActive ? "Recording started" : status.Error is null ? "Recording stopped" : "Recording interrupted"));
        }
        if (!status.IsActive)
        {
            meNotificationUnavailable = themNotificationUnavailable = false;
            return;
        }
        bool meLost = status.MeUnavailable is not null;
        bool themLost = status.ThemUnavailable is not null;
        bool meSwitched = status.MeDevice is { } meDevice && meNotificationDeviceId is { } previousMeId
            && !string.Equals(meDevice.Id, previousMeId, StringComparison.OrdinalIgnoreCase);
        bool themSwitched = status.ThemDevice is { } themDevice && themNotificationDeviceId is { } previousThemId
            && !string.Equals(themDevice.Id, previousThemId, StringComparison.OrdinalIgnoreCase);
        if (meLost != meNotificationUnavailable)
        {
            if (meLost || !meSwitched)
                SendRecordingNotification(new(meLost ? NoticeKind.Warning : NoticeKind.Information,
                    meLost ? status.MeUnavailable!.Contains("could not switch", StringComparison.Ordinal)
                    ? "Me default microphone switch failed; previous microphone remains active."
                    : "Me microphone unavailable; recording silence until restored." : "Me microphone reconnected."));
        }
        if (themLost != themNotificationUnavailable)
        {
            if (themLost || !themSwitched)
                SendRecordingNotification(new(themLost ? NoticeKind.Warning : NoticeKind.Information,
                    themLost ? status.ThemUnavailable!.Contains("could not switch", StringComparison.Ordinal)
                    ? "Them default playback switch failed; previous playback source remains active."
                    : "Them playback unavailable; recording silence until restored." : "Them playback reconnected."));
        }
        if (meSwitched)
            SendRecordingNotification(new(NoticeKind.Information, $"Me microphone switched to {status.MeDevice!.Name}."));
        if (themSwitched)
            SendRecordingNotification(new(NoticeKind.Information, $"Them playback switched to {status.ThemDevice!.Name}."));
        if (status.MeDevice is not null) meNotificationDeviceId = status.MeDevice.Id;
        if (status.ThemDevice is not null) themNotificationDeviceId = status.ThemDevice.Id;
        meNotificationUnavailable = meLost;
        themNotificationUnavailable = themLost;
    });

    private void SendRecordingNotification(OperationNotice notice)
    {
        try { notifyRecording?.Invoke(notice); }
        catch (Exception) { SetInfo("Windows notification unavailable. Use the window or tray for recording status."); }
    }

    internal static bool HadEndpointInterruption(AudioTimingStats timing) =>
        timing.LastIssue?.StartsWith("Audio endpoint interrupted:", StringComparison.Ordinal) == true;

    private void OnNotice(OperationNotice notice) => Dispatcher.UIThread.Post(() =>
    {
        if (notice.SessionId is not null)
        {
            if (notice.Kind == NoticeKind.Information)
            {
                ClearProcessingIssues(notice.SessionId.Value);
                Changed();
                return;
            }
            if (processingIssues.Contains(notice)) return;
            if (processingIssues.Count == 8) processingIssues.Dequeue();
            processingIssues.Enqueue(notice);
        }
        else if (notice.Kind == NoticeKind.Error) ErrorText = notice.Message;
        else if (notice.Kind == NoticeKind.Warning) ErrorText = notice.Message;
        else SetInfoNotice(notice.Message, autoDismiss: true);
        Changed();
    });

    private void ClearProcessingIssues(Guid id)
    {
        int count = processingIssues.Count;
        for (int i = 0; i < count; i++)
        {
            var issue = processingIssues.Dequeue();
            if (issue.SessionId != id) processingIssues.Enqueue(issue);
        }
    }

    public async Task RefreshAsync()
    {
        if (controller is null) return;
        await refreshGate.WaitAsync();
        try
        {
            var updated = await controller.ReadAsync();
            if ((updated.Suggestion != snapshot.Suggestion || updated.PreparationDirectory != snapshot.PreparationDirectory)
                && updated.Suggestion is { } suggestion)
            {
                double duration = updated.Sessions.FirstOrDefault(s => s.Directory == updated.PreparationDirectory)?.Data?.DurationSeconds
                    ?? suggestion.EndSeconds;
                InitializeTrim(suggestion, duration);
            }
            else if (updated.Suggestion is not null && updated.PreparationDirectory is not null &&
                updated.Sessions.FirstOrDefault(s => s.Directory == updated.PreparationDirectory)?.Data?.DurationSeconds is { } duration)
                UpdateTrimDuration(duration);
            snapshot = updated;
            foreach (var meeting in updated.Sessions)
                if (meeting.Data is { JobState: JobState.Completed or JobState.Canceled, Error: null } completed) ClearProcessingIssues(completed.Id);
            allSessions = updated.LibraryRows ?? SessionRow.Project(updated, documents);
            RecentTags = MeetingLibraryMetadata.Normalize(allSessions.OrderByDescending(row => row.TagRecency).SelectMany(row => row.Tags));
            KnownTags = RecentTags.Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
            UpdateSessionList();
            if (!SearchingDocuments && activeSearch is null) StartDocumentSearch(debounce: false);
            if (!shutdownStarted && snapshot.AwaitingTitleDirectory is { } awaiting && NamingDirectory is null)
            {
                var data = snapshot.Sessions.FirstOrDefault(s => s.Directory == awaiting)?.Data;
                BeginNaming(awaiting, data is { ImportedMedia: true } ? data.Title : null);
            }
            if (snapshot.Capture.Error is { } error) ErrorText = error;
            Changed();
        }
        catch (Exception error)
        {
            AppDiagnostics.Error("sessions", "Refresh", error);
            SetError(AppDiagnostics.UserMessage(error, "Cannot refresh sessions; check meeting folder and metadata permissions."));
        }
        finally { refreshGate.Release(); }
    }

    private static bool SameMeeting(SessionRow a, SessionRow b) => a.Id is { } id && b.Id is not null ? id == b.Id :
        string.Equals(a.Directory, b.Directory, StringComparison.OrdinalIgnoreCase);

    private void UpdateSessionList()
    {
        var previousSelection = selected;
        string query = searchText.Trim();
        var rows = allSessions.Where(row => (statusFilter == 0 || row.StatusGroup == statusFilter)
            && tagFilters.All(tag => row.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
            && (query.Length == 0
                || (SearchTitle && row.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                || (SearchDate && row.Date.Contains(query, StringComparison.OrdinalIgnoreCase))
                || (SearchTags && row.Tags.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase)))
                || documentMatches.ContainsKey(row.Directory)))
            .Select(row =>
            {
                if (query.Length == 0) return row;
                string? match = SearchTitle && row.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ? $"Title: {row.Title}"
                    : SearchDate && row.Date.Contains(query, StringComparison.OrdinalIgnoreCase) ? $"Date: {row.Date}"
                    : SearchTags && row.Tags.FirstOrDefault(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase)) is { } tag ? $"Tags: {tag}"
                    : documentMatches.GetValueOrDefault(row.Directory);
                return row with { SearchMatch = match, SearchQuery = query };
            }).ToArray();
        for (int i = Sessions.Count - 1; i >= 0; i--)
            if (!rows.Any(row => SameMeeting(row, Sessions[i]))) Sessions.RemoveAt(i);
        for (int i = 0; i < rows.Length; i++)
        {
            int existing = -1;
            for (int j = i; j < Sessions.Count; j++)
                if (SameMeeting(Sessions[j], rows[i])) { existing = j; break; }
            if (existing < 0) Sessions.Insert(i, rows[i]);
            else
            {
                if (existing != i) Sessions.Move(existing, i);
                var current = Sessions[i];
                var row = rows[i];
                if (current != row with { Tags = current.Tags } || !current.Tags.SequenceEqual(row.Tags)) Sessions[i] = row;
            }
        }
        selected = previousSelection is null ? null : Sessions.FirstOrDefault(s => SameMeeting(s, previousSelection));
    }

    internal void RefreshCapture(CaptureStatus capture)
    {
        if (capture == snapshot.Capture) return;
        snapshot = snapshot with { Capture = capture };
        if (capture.Error is { } error) ErrorText = error;
        Changed();
    }

    public Task ToggleAsync() => ExecuteAsync(async () =>
    {
        if (snapshot.Capture.IsActive)
        {
            string? directory = await controller!.StopAsync();
            if (directory is not null) BeginNaming(directory, null);
        }
        else
        {
            await controller!.StartAsync();
        }
    });

    public Task ToggleMeMuteAsync() => CanMuteMe
        ? ExecuteAsync(() => controller!.SetMeMutedAsync(!IsMeMuted)) : Task.CompletedTask;

    // Notification actions must never use ToggleAsync: it stops an existing recording.
    public async Task<bool> StartOnlyAsync()
    {
        if (!CanRecord || IsRecording) return false;
        bool started = false;
        await ExecuteAsync(async () =>
        {
            if ((await controller!.ReadAsync()).Capture.IsActive) return;
            await controller.StartAsync();
            started = (await controller.ReadAsync()).Capture.IsActive;
        });
        return started;
    }

    internal Task StopOnlyAsync(string expectedDirectory)
    {
        if (!CanRecord || !IsRecording) return Task.CompletedTask;
        return ExecuteAsync(async () =>
        {
            var actual = (await controller!.ReadAsync()).Capture;
            if (!actual.IsActive || !string.Equals(actual.RecordingDirectory, expectedDirectory, StringComparison.OrdinalIgnoreCase)) return;
            string? directory = await controller.StopAsync();
            if (directory is not null) BeginNaming(directory, null);
        });
    }

    public Task ToggleFromHotkeyAsync()
    {
        if (CanRecord) return ToggleAsync();
        if (IsNaming || snapshot.AwaitingTitleDirectory is not null)
        {
            SetInfo("Finish Name / Trim in the MeetTape window before starting another recording.");
            SendRecordingNotification(new(NoticeKind.Warning, "Name / Trim needed in MeetTape"));
        }
        return Task.CompletedTask;
    }

    public void PrepareSelected()
    {
        if (CanPrepare) BeginNaming(selected!.Directory, selected.Title == "Unnamed meeting" ? "" : selected.Title);
    }

    private void BeginNaming(string directory, string? title)
    {
        NamingDirectory = directory;
        MeetingTitle = title ?? "";
        namingTags = allSessions.FirstOrDefault(row => string.Equals(row.Directory, directory, StringComparison.OrdinalIgnoreCase))?.Tags.ToArray() ?? [];
        namingTagsChanged = false;
        Changed();
    }

    private Task PersistNamingTagsAsync(string directory)
    {
        if (!namingTagsChanged) return Task.CompletedTask;
        var row = allSessions.FirstOrDefault(item => string.Equals(item.Directory, directory, StringComparison.OrdinalIgnoreCase));
        if (row is not { CanEditLibrary: true, Id: { } id })
            throw new InvalidOperationException("Cannot save tags for this meeting. Refresh and retry.");
        string[] tags = namingTags;
        // Write before Prepare moves the recording folder. Its sidecar moves with the originals.
        return Task.Run(() => MeetingLibraryMetadata.SaveTags(directory, id, tags));
    }

    public Task ContinuePreparationAsync() => ExecuteAsync(async () =>
    {
        if (NamingDirectory is null) return;
        await PersistNamingTagsAsync(NamingDirectory);
        await controller!.PrepareAsync(NamingDirectory, MeetingTitle);
        NamingDirectory = null;
    });

    public Task StartNextRecordingAsync()
    {
        if (!CanStartNextRecording) return Task.CompletedTask;
        return ExecuteAsync(async () =>
        {
            await PersistNamingTagsAsync(NamingDirectory!);
            await controller!.PrepareAsync(NamingDirectory!, MeetingTitle);
            NamingDirectory = null;
            await controller.StartAsync();
        });
    }

    public Task ChooseAsync(TrimDecision decision) => ExecuteAsync(async () =>
    {
        double? start = null, end = null;
        if (decision is TrimDecision.Accept or TrimDecision.Manual)
        {
            if (!AudioTrimmer.TryParseTime(TrimStart, out double parsedStart)
                || !AudioTrimmer.TryParseTime(TrimEnd, out double parsedEnd))
                throw new InvalidOperationException("Enter valid start and end times (HH:MM:SS). Additional milliseconds are optional.");
            start = trimStartEdited ? parsedStart : trimStartPosition;
            end = trimEndEdited ? parsedEnd : trimEndPosition;
            AudioTrimmer.Validate(start.Value, end.Value, trimDurationSeconds);
        }
        await controller!.ChooseTrimAsync(decision, start, end);
    });

    public Task ResumeAsync() => CanResume ? ExecuteAsync(() => controller!.ResumeAsync(selected!.Directory)) : Task.CompletedTask;
    public Task RecoverAsync()
    {
        if (!CanRecover || selected is not { Id: { } id } session) return Task.CompletedTask;
        return ExecuteAsync(async () =>
        {
            await controller!.RecoverAsync(session.Directory, id);
            SetInfoNotice("Recording recovered. Continue with Name / Trim or Resume processing.", autoDismiss: true);
        });
    }
    public Task SummaryAsync() => CanSummary ? ExecuteAsync(() => controller!.SummaryAsync(selected!.Directory)) : Task.CompletedTask;
    public Task CancelSelectedProcessingAsync() => CanCancelProcessing
        ? ExecuteAsync(() => controller!.CancelProcessingAsync(selected!.Directory)) : Task.CompletedTask;
    public Task CancelNamedRecordingAsync() => CanCancelNamedRecording ? ExecuteAsync(async () =>
    {
        await PersistNamingTagsAsync(NamingDirectory!);
        await controller!.CancelProcessingAsync(NamingDirectory!);
        NamingDirectory = null;
    }) : Task.CompletedTask;

    public Task DeleteSelectedRecordingAsync(Func<SessionRow, Task<bool>> confirm)
    {
        if (!CanDeleteRecording || selected is not { Id: { } id } recording) return Task.CompletedTask;
        return ExecuteAsync(async () =>
        {
            if (!await confirm(recording)) return;
            await RefreshAsync();
            if (selected?.Id != id || !string.Equals(selected.Directory, recording.Directory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected recording changed. Refresh and confirm it again.");
            await controller!.DeleteRecordingAsync(recording.Directory, id);
            selected = null;
            ClearProcessingIssues(id);
            SetInfoNotice("Recording moved to Windows Recycle Bin.", autoDismiss: true);
        });
    }

    public async Task ExportAllAsync()
    {
        if (!CanExportAll) return;
        using var request = new CancellationTokenSource();
        activeExport = request;
        int notice = SetInfoNotice("Exporting meetings to Obsidian…", autoDismiss: false);
        Changed();
        try
        {
            var library = await controller!.ReadForExportAsync();
            if (request.IsCancellationRequested) return;
            if (library.ObsidianExportFolder is not { } folder)
            {
                SetInfo("Choose an Obsidian export folder in Settings → General first.");
                return;
            }

            var result = await Task.Run(() => ObsidianExport.All(folder, library.Sessions, request.Token));
            if (!request.IsCancellationRequested)
                SetInfo($"Exported: {result.Exported} · Skipped: {result.Skipped} · Failed: {result.Failed}");
        }
        catch (Exception error)
        {
            AppDiagnostics.Error("export", "Export All", error);
            if (!request.IsCancellationRequested) SetError("Cannot export meetings. Check the folders and try again.");
        }
        finally
        {
            activeExport = null;
            if (notice == infoVersion) SetInfoNotice("", autoDismiss: false);
            Changed();
        }
    }

    public Task ImportMediaAsync(string path) => CanImportMedia ? ExecuteAsync(() => controller!.ImportMediaAsync(path), isImport: true) : Task.CompletedTask;

    public Task ExecuteAsync(Func<Task> action) => ExecuteAsync(action, isImport: false);

    private async Task ExecuteAsync(Func<Task> action, bool isImport)
    {
        if (busy || updating || shutdownStarted || controller is null) return;
        busy = true; importing = isImport; ErrorText = ""; Changed();
        string? operationError = null;
        try { await action(); }
        catch (Exception error)
        {
            AppDiagnostics.Error("ui", "Recording/session operation", error);
            operationError = AppDiagnostics.UserMessage(error, "Operation failed; audio and saved checkpoints retained. Check devices, FFmpeg and storage permissions.");
            SetError(operationError);
        }
        finally
        {
            importing = false;
            if (!shutdownStarted)
            {
                await RefreshAsync();
                busy = false;
                if (operationError is not null) ErrorText = operationError;
            }
            Changed();
        }
    }

    internal async Task CheckUpdatesAsync(IAppUpdates updates, CancellationToken stop = default)
    {
        if (!CanCheckUpdates || stop.IsCancellationRequested) return;
        checkingUpdates = true; UpdateStatus = "Checking for updates..."; Changed();
        try
        {
            CurrentVersion = updates.CurrentVersion;
            if (!updates.IsInstalled)
            {
                updateAvailable = false;
                AvailableVersion = "Unavailable";
                UpdateStatus = "Updates require an installed MeetTape build. Download Setup from GitHub Releases.";
                return;
            }
            var update = await CheckFeedAsync(updates, stop);
            updateAvailable = update is not null;
            AvailableVersion = update?.TargetFullRelease.Version.ToString() ?? "None";
            UpdateStatus = updateAvailable ? "Update available. Stop recording, then choose Update to review and confirm." : "No update available.";
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppDiagnostics.Error("updater", "Check only", error);
            if (!updateAvailable) AvailableVersion = "Unknown";
            UpdateStatus = AppDiagnostics.UserMessage(error, "Cannot check for updates. MeetTape will try again automatically.");
        }
        finally { checkingUpdates = false; Changed(); }
    }

    // Velopack's check has no cancellation token. A UI timeout must not start a second request
    // while the original is still running, whether the next attempt is automatic or from Update.
    private async Task<Velopack.UpdateInfo?> CheckFeedAsync(IAppUpdates updates, CancellationToken stop = default)
    {
        if (pendingFeedCheck is { IsFaulted: true } previous) _ = previous.Exception;
        pendingFeedCheck = updates.CheckAsync();
        return await pendingFeedCheck.WaitAsync(TimeSpan.FromSeconds(30), stop);
    }

    public async Task<bool> UpdateAsync(IAppUpdates updates, Func<string, string, Task<bool>> confirm)
    {
        if (!CanUpdate) { SetError("Stop recording and finish the current operation before updating MeetTape."); return false; }
        updating = true; UpdateProgress = 0; ErrorText = ""; Changed();
        int? operationNotice = null;
        try
        {
            if (!updates.IsInstalled) { SetInfo("Updates require an installed MeetTape build. Download Setup from GitHub Releases."); return false; }
            operationNotice = SetInfoNotice("Checking for updates…", autoDismiss: false); Changed();
            AppDiagnostics.Info("updater", "Checking for updates");
            var update = await CheckFeedAsync(updates);
            if (update is null)
            {
                updateAvailable = false; AvailableVersion = "None"; UpdateStatus = "No update available.";
                SetInfo("No update available."); return false;
            }
            if (!await confirm(updates.CurrentVersion, update.TargetFullRelease.Version.ToString()))
            { SetInfo("Update declined. Current version retained."); return false; }
            operationNotice = SetInfoNotice("Downloading update…", autoDismiss: false); Changed();
            AppDiagnostics.Info("updater", "Downloading approved update");
            await updates.DownloadAsync(update, value => Dispatcher.UIThread.Post(() =>
            { UpdateProgress = value; Changed(); }));
            // Read live state again after network/dialog awaits; never apply during capture.
            if (controller is not null && (await controller.ReadAsync()).Capture.IsActive)
            { SetError("Stop recording before applying the update. Downloaded update will not apply on startup."); return false; }
            if (!await ShutdownCoreAsync()) return false;
            updates.ApplyAndRestart(update);
            return true;
        }
        catch (Exception error)
        {
            AppDiagnostics.Error("updater", shutdownStarted ? "Apply/restart" : "Check/download", error);
            SetError(AppDiagnostics.UserMessage(error, shutdownStarted ? "Cannot apply update. Exit and reopen MeetTape; saved checkpoints retained. Downloaded updates never apply automatically." :
                "Update failed. Check GitHub connectivity and disk space, then retry. Current version and saved data retained."));
            return false;
        }
        finally
        {
            updating = false;
            if (operationNotice == infoVersion) SetInfoNotice("", autoDismiss: false);
            Changed();
        }
    }

    public Task<bool> ShutdownAsync()
    {
        if (updating) { SetError("Wait for the update operation before exiting."); return Task.FromResult(false); }
        return ShutdownCoreAsync();
    }

    private async Task<bool> ShutdownCoreAsync()
    {
        if (busy && (!importing || shutdownStarted)) { SetError("Wait for the current operation before exiting."); return false; }
        shutdownStarted = true;
        activeExport?.Cancel();
        busy = true; SetInfoNotice("Closing: finalizing audio and saving processing checkpoints…", autoDismiss: false); Changed();
        try { if (controller is not null) await controller.ShutdownAsync(); return true; }
        catch (Exception error)
        {
            AppDiagnostics.Error("shutdown", "Finalize/join", error);
            SetError(AppDiagnostics.UserMessage(error, "Shutdown could not finish. Audio finalization was attempted; check FFmpeg and restart after this process exits."));
            return false;
        }
        finally { busy = false; SetInfoNotice("", autoDismiss: false); Changed(); }
    }

    public void SetError(string message) { ErrorText = message; Changed(); }
    public void SetInfo(string message)
    {
        SetInfoNotice(message, autoDismiss: true);
        Changed();
    }

    private int SetInfoNotice(string message, bool autoDismiss)
    {
        infoDismissal?.Dispose();
        infoDismissal = null;
        int version = ++infoVersion;
        InfoText = message;
        if (autoDismiss && HasInfoNotice)
            infoDismissal = ScheduleInfoDismissal(() =>
            {
                if (version != infoVersion) return;
                infoDismissal = null;
                InfoText = "";
                Changed();
            });
        return version;
    }
    public void Detach()
    {
        activeExport?.Cancel();
        SetInfoNotice("", autoDismiss: false);
        activeSearch?.Cancel();
        activeSearch = null;
        if (controller is not null)
        {
            controller.Notice -= OnNotice;
            controller.RecordingChanged -= OnRecordingChanged;
        }
    }
    private void Changed() => PropertyChanged?.Invoke(this, new(null));
}

public sealed record LibraryFilterChip(string Name, bool IsStatus)
{
    public string Label => Name + " ×";
    public string AccessibleName => $"Remove {(IsStatus ? "status" : "tag")} filter: {Name}";
}

public sealed record SessionRow(string Directory, Guid? Id, string Title, string Date, string Status,
    string Progress, double ProgressPercent, string? Diagnostic, bool NeedsPreparation, bool HasTranscript, bool HasSummary)
{
    public string Duration { get; init; } = "--:--";
    public string TranscriptionProfile { get; init; } = "";
    public string Details { get; init; } = "";
    public bool HasAudioInterruption { get; init; }
    internal bool PausedJob { get; init; }
    public string DisplayStatus => PausedJob ? "Paused" : Status is "Running" or "NotStarted" ? "Processing" :
        Status.StartsWith("Retry ", StringComparison.Ordinal) ? "Retry" : Status == "Awaiting trim choice" ? "Needs trim" : Status;
    public string StatusForeground => DisplayStatus switch
    {
        "Recording" or "Failed" or "Interrupted" or "Invalid metadata" => "#DB2644",
        "Completed" => "#078A3C", "Paused" or "Needs trim" => "#A65009", "Canceled" => "#69778E", _ => "#1674E8"
    };
    public string StatusBackground => DisplayStatus switch
    {
        "Recording" or "Failed" or "Interrupted" or "Invalid metadata" => "#FFEBEF",
        "Completed" => "#E7F8ED", "Paused" or "Needs trim" => "#FFF0E3", "Canceled" => "#EEF1F5", _ => "#E8F2FF"
    };
    public bool CanResume { get; init; }
    public bool CanRecover { get; init; }
    public bool CanRequestSummary { get; init; }
    public bool CanRestoreSummary { get; init; }
    public bool CanCancel { get; init; }
    public bool CanDelete { get; init; }
    public string SummaryPreview { get; init; } = "Summary required";
    public string? SearchMatch { get; init; }
    public string SearchQuery { get; init; } = "";
    public string LibraryPreview => SearchMatch ?? SummaryPreview;
    internal DateTimeOffset? TagRecency { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    internal string? CustomTitle { get; init; }
    public bool CanEditLibrary { get; init; }
    public int StatusGroup { get; init; }
    public bool ShowProcessingProgress { get; init; }
    public bool ProgressIsIndeterminate { get; init; }
    public string ProcessingLabel { get; init; } = "";
    internal static SessionRow[] Project(DesktopSnapshot snapshot, MeetingDocuments documents) =>
        snapshot.Sessions.OrderByDescending(session => session.Data?.StartedAtUtc).Select(session =>
        {
            var row = From(session, documents);
            var capture = snapshot.Capture;
            return capture.IsActive && string.Equals(session.Directory, capture.RecordingDirectory, StringComparison.OrdinalIgnoreCase)
                ? row with { Duration = capture.Duration.ToString(capture.Duration.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss") }
                : row;
        }).ToArray();

    public static SessionRow From(StoredSession session) => From(session, new MeetingDocuments());
    internal static SessionRow From(StoredSession session, MeetingDocuments documents)
    {
        var data = session.Data;
        StageProgress? trim = null, transcription = null;
        data?.Stages.TryGetValue("trim", out trim);
        data?.Stages.TryGetValue("transcribe", out transcription);
        bool needsPreparation = data?.RecordingState == RecordingState.Recorded && trim?.Enabled == true && trim.Status != StageState.Completed;
        bool awaitingImportProcessing = data is { ImportedMedia: true, JobState: JobState.Paused, Error: null };
        string status = data is null ? "Invalid metadata" : data.RecordingState != RecordingState.Recorded ? data.RecordingState.ToString() :
            data.JobState == JobState.Canceled ? "Canceled" :
            needsPreparation ? "Awaiting trim choice" : awaitingImportProcessing ? "Ready to transcribe" : data.Retry is { } retry ? $"Retry {retry.Attempts}: {retry.NextAttemptUtc.ToLocalTime():HH:mm:ss}" :
            data.JobState == JobState.Paused ? "Paused" : data.Stages.Values.All(s => !s.Enabled || s.Status is StageState.Completed or StageState.AwaitingRequest) ?
            "Completed" : data.JobState.ToString();
        string? activeStage = data?.Stages.FirstOrDefault(s => s.Value.Status == StageState.Running).Key;
        bool determinate = activeStage == "transcribe" && transcription?.TotalChunks is > 0;
        string progress = activeStage switch
        {
            "trim" => "Trimming audio",
            "prepare" => "Preparing audio",
            "transcribe" when determinate => $"Transcribing: {transcription!.CompletedChunks}/{transcription.TotalChunks} chunks",
            "transcribe" => "Transcribing",
            "assemble" => "Assembling transcript",
            "summary" => "Generating summary",
            _ when status.StartsWith("Retry ", StringComparison.Ordinal) => status,
            _ when status == "NotStarted" => "Queued",
            _ when status == "Running" => "Processing",
            _ => ""
        };
        bool hasTranscript = File.Exists(Path.Combine(session.Directory, "transcription.md"));
        bool hasSummary = File.Exists(Path.Combine(session.Directory, "summary.md"));
        StageProgress? summary = null;
        data?.Stages.TryGetValue("summary", out summary);
        bool canRestoreSummary = summary?.Status == StageState.Completed && !hasSummary && File.Exists(Path.Combine(session.Directory, "summary.json"));
        string[] deviceWarnings = data is null ? [] : new[] { ("Me", data.MeTiming), ("Them", data.ThemTiming) }
            .Where(track => MainViewModel.HadEndpointInterruption(track.Item2))
            .Select(track => $"{track.Item1}: {track.Item2.LastIssue}").ToArray();
        var library = MeetingLibraryMetadata.Empty;
        string? diagnostic = session.Diagnostic;
        bool canEdit = data is not null && data.RecordingState != RecordingState.Recording;
        if (data is not null)
        {
            try { library = MeetingLibraryMetadata.Read(session.Directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                diagnostic = string.Join(" ", new[] { diagnostic, "Meeting library metadata could not be read." }.OfType<string>());
                canEdit = false;
            }
        }
        int statusGroup = status switch
        {
            "Failed" or "Interrupted" or "Invalid metadata" => 4,
            "Canceled" => 6,
            "Completed" => 5,
            "Awaiting trim choice" or "Ready to transcribe" => 1,
            "Paused" when data?.Error is { Length: > 0 } => 4,
            "Paused" => 3,
            "NotStarted" when data is not null && !ProcessingJobs.Eligible(data) => 1,
            "Running" or "NotStarted" => 2,
            _ when data?.Retry is not null => 2,
            _ => -1
        };
        return new(session.Directory, data?.Id, library.Title ?? data?.Title ?? "Unnamed meeting", data?.StartedAtUtc.ToLocalTime().ToString("g") ?? "",
            status, transcription?.TotalChunks is { } total ? $"Chunks: {transcription.CompletedChunks}/{total}" : progress, determinate ? Math.Clamp(100d * transcription!.CompletedChunks / transcription.TotalChunks!.Value, 0, 100) : 0,
            diagnostic, needsPreparation, hasTranscript, hasSummary)
        {
            SummaryPreview = hasSummary ? documents.Preview(session.Directory) : activeStage == "summary" ? "Generating summary…" : "Summary required",
            Tags = library.Tags.Length == 0 ? Array.Empty<string>() : library.Tags,
            TagRecency = library.TagsEditedAtUtc ?? data?.StartedAtUtc,
            CustomTitle = library.Title,
            CanEditLibrary = canEdit,
            StatusGroup = statusGroup,
            ShowProcessingProgress = statusGroup == 2 || activeStage == "trim" && data?.JobState != JobState.Paused,
            ProgressIsIndeterminate = !determinate,
            ProcessingLabel = status.StartsWith("Retry ", StringComparison.Ordinal) ? status : progress,
            Duration = data?.DurationSeconds is { } seconds && seconds < TimeSpan.MaxValue.TotalSeconds
                ? TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss") : "--:--",
            TranscriptionProfile = data is null ? "" : data.Processing.TranscriptionMode switch
            {
                TranscriptionMode.Local => "Local legacy · " + (Path.GetFileName(data.Processing.LocalTranscription.ModelPath)
                    is { Length: > 0 } name ? name : "model not selected"),
                TranscriptionMode.LocalBatch => "Local optimized · " + (Path.GetFileName(data.Processing.LocalTranscription.ModelPath)
                    is { Length: > 0 } name ? name : "model not selected"),
                _ => "Cloud · " + data.Processing.Transcription.Model
            },
            Details = data is null ? "Metadata unavailable." : string.Join(Environment.NewLine,
                data.Stages.Select(stage => $"{stage.Key}: {stage.Value.Status}" +
                    (stage.Value.TotalChunks is { } count ? $" ({stage.Value.CompletedChunks}/{count} chunks)" : ""))
                    .Concat(deviceWarnings)),
            HasAudioInterruption = deviceWarnings.Length > 0,
            PausedJob = !awaitingImportProcessing && data is { RecordingState: RecordingState.Recorded, JobState: JobState.Paused },
            CanRecover = data is not null && SessionRecovery.CanRecover(data),
            CanResume = data is not null && ProcessingJobs.CanResume(data),
            CanCancel = data is not null && ProcessingJobs.CanCancel(data),
            CanDelete = data is not null && SessionRemoval.CanDelete(data),
            CanRequestSummary = data is not null && ProcessingJobs.HasPublishedTranscription(data) && hasTranscript && !hasSummary
                && data.JobState != JobState.Canceled
                && (canRestoreSummary || summary is null || summary.Status is StageState.Disabled or StageState.AwaitingRequest),
            CanRestoreSummary = canRestoreSummary
        };
    }
}

using OriApps.MeetTape.Diagnostics;
using OriApps.MeetTape.Audio;
using OriApps.MeetTape.Settings;
using OriApps.MeetTape.Updates;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Setting = OriApps.MeetTape.Desktop.SettingsViewModel.Setting;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using System.Diagnostics;
using System.Globalization;

namespace OriApps.MeetTape.Desktop;

public sealed partial class SettingsWindow : Window
{
    private bool confirmingClose;
    private bool discardConfirmed;
    internal Func<Task<bool>>? ConfirmDiscard { get; set; }
    internal Func<Task<bool>>? ConfirmModeSwitch { get; set; }
    internal Func<string> LogsDirectory { get; set; } = () => AppDiagnostics.DirectoryPath;
    internal Action<string>? OpenFolder { get; set; }
    private Func<Task>? requestUpdate;
    private MainViewModel? aboutViewModel;
    private Func<Guid, CaptureSettings, Task>? beginLevelPreview;
    private Func<Task<CaptureStatus?>>? readLevelPreview;
    private Func<Guid, Task>? endLevelPreview;
    private CancellationTokenSource? levelTest;
    private bool closed;
    private bool opened;
    internal Func<string, Task<IReadOnlyList<MicrophoneApplicationChoice>>>? DiscoverMicrophoneApplications { get; set; }
    internal Func<IReadOnlyList<MicrophoneApplicationChoice>, Task<string[]?>>? PickMicrophoneApplications { get; set; }
    private MainViewModel AboutModel => (MainViewModel)this.FindControl<StackPanel>("AboutPanel")!.DataContext!;

    public SettingsWindow()
    {
        AvaloniaXamlLoader.Load(this);
        Opened += (_, _) => opened = true;
        var about = this.FindControl<StackPanel>("AboutPanel")!;
        about.DataContext = new MainViewModel(); about.IsEnabled = false;
        Closed += (_, _) => { (DataContext as SettingsViewModel)?.CancelModelDownload(); (DataContext as SettingsViewModel)?.ClearSecrets(); };
        Closed += (_, _) => { if (aboutViewModel is not null) aboutViewModel.PropertyChanged -= AboutStateChanged; };
        Closed += (_, _) => { closed = true; levelTest?.Cancel(); };
        var tabs = this.FindControl<TabControl>("SettingsSections")!;
        tabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.Source, tabs) && tabs.SelectedItem != this.FindControl<TabItem>("RecordingTab"))
                levelTest?.Cancel();
        };
        Closing += async (_, e) =>
        {
            if (AboutModel.IsUpdating) { e.Cancel = true; return; }
            if (DataContext is not SettingsViewModel settings) return;
            if (settings.IsBusy) { e.Cancel = true; return; }
            if (discardConfirmed || !settings.HasUnsavedChanges) return;
            e.Cancel = true;
            if (confirmingClose) return;
            confirmingClose = true;
            try
            {
                if (await (ConfirmDiscard?.Invoke() ?? AskDiscardAsync()))
                { discardConfirmed = true; Close(); }
            }
            finally { confirmingClose = false; }
        };
    }
    private Task<bool> AskDiscardAsync()
    {
        var keep = new Button { Name = "KeepEditingSettings", Content = "Keep editing" };
        var discard = new Button { Name = "DiscardSettings", Content = "Discard" };
        var dialog = new Window
        {
            Title = "Unsaved settings", Icon = Icon, Width = 400, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(24), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = "Discard unsaved settings and prompt edits?", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 12, Children = { keep, discard } }
                }
            }
        };
        keep.Click += (_, _) => dialog.Close(false);
        discard.Click += (_, _) => dialog.Close(true);
        return dialog.ShowDialog<bool>(this);
    }
    private async void ApplyTranscriptionClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel settings || settings.IsBusy) return;
        if (settings.RequiresModeSwitchConfirmation && !await (ConfirmModeSwitch?.Invoke() ?? AskModeSwitchAsync()))
            return;
        await settings.ApplyTranscriptionAsync();
    }

    private async void ApplySummaryClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel settings && !settings.IsBusy) await settings.ApplySummaryAsync();
    }

    private async void SimpleToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (!opened || closed || DataContext is not SettingsViewModel model || sender is not CheckBox
            { Tag: string tag, IsChecked: bool value } || !Enum.TryParse(tag, out Setting setting)) return;
        switch (setting)
        {
            case Setting.AutoExportToObsidian: model.AutoExportToObsidian = value; break;
            case Setting.Startup: model.ReminderEditor.RunAtWindowsStartup = value; break;
            case Setting.OfferRecordingOnMicrophoneUse: model.OfferRecordingOnMicrophoneUse = value; break;
            case Setting.NotifyOnMicrophoneRelease: model.NotifyOnMicrophoneRelease = value; break;
            case Setting.NotifyOnSilence: model.NotifyOnSilence = value; break;
            case Setting.Trim: model.Trim = value; break;
            case Setting.Transcribe: model.Transcribe = value; break;
            case Setting.Summary: model.Summary = value; break;
        }
        await model.SaveSettingAsync(setting);
    }

    private async void SimpleSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!opened || closed || !ReferenceEquals(e.Source, sender) || DataContext is not SettingsViewModel model ||
            sender is not ComboBox { Tag: string tag, SelectedItem: { } choice } || !Enum.TryParse(tag, out Setting setting)) return;
        switch (setting)
        {
            case Setting.LibraryPreviewLines when choice is int lines: model.LibraryPreviewLines = lines; break;
            case Setting.Microphone when choice is DeviceChoice mic: model.Microphone = mic; break;
            case Setting.Playback when choice is DeviceChoice playback: model.Playback = playback; break;
            case Setting.MicrophoneMode when choice is MicrophoneModeChoice mode: model.MicrophoneMode = mode; break;
        }
        await model.SaveSettingAsync(setting);
    }

    private async void FinishFieldEditing(object? sender, RoutedEventArgs e) => await SaveFieldAsync(sender);
    private async void FieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SaveFieldAsync(sender);
    }

    internal Task SaveFieldAsync(object? field)
    {
        if (!opened || closed || DataContext is not SettingsViewModel model || field is not TextBox
            { Tag: string tag } box || !Enum.TryParse(tag, out Setting setting)) return Task.CompletedTask;
        string value = box.Text ?? "";
        switch (setting)
        {
            case Setting.MicrophoneApplications: model.MicrophoneApplications = value; break;
            case Setting.MicrophoneReleaseSeconds: model.MicrophoneReleaseSeconds = value; break;
            case Setting.ObsidianExportFolder: model.ObsidianExportFolder = value; break;
            case Setting.MeetingsRoot: model.MeetingsRoot = value; break;
            case Setting.FfmpegPath: model.FfmpegPath = value; break;
            case Setting.RecordingHotkey: model.RecordingHotkey = value; break;
            case Setting.SilenceMinutes: model.SilenceMinutes = value; break;
            case Setting.MeSilenceThresholdDb: model.MeSilenceThresholdDb = value; break;
            case Setting.ThemSilenceThresholdDb: model.ThemSilenceThresholdDb = value; break;
            case Setting.TrimSilenceThresholdDb: model.TrimSilenceThresholdDb = value; break;
            case Setting.ChunkSeconds: model.ChunkSeconds = value; break;
            case Setting.MeDisplayName: model.MeDisplayName = value; break;
        }
        return model.SaveSettingAsync(setting);
    }

    internal void ConfigureLevelPreview(Func<Guid, CaptureSettings, Task> begin,
        Func<Task<CaptureStatus?>> read, Func<Guid, Task> end)
    {
        beginLevelPreview = begin; readLevelPreview = read; endLevelPreview = end;
        this.FindControl<Button>("TestAudioLevels")!.IsEnabled = true;
    }

    private CaptureSettings SelectedCaptureSettings() => DataContext is SettingsViewModel settings
        ? new() { MicrophoneDeviceId = settings.Microphone.Id, PlaybackDeviceId = settings.Playback.Id,
            MicrophoneMode = settings.MicrophoneMode.Value }
        : new();

    private async void TestAudioLevelsClick(object? sender, RoutedEventArgs e)
    {
        if (levelTest is not null) { levelTest.Cancel(); return; }
        if (beginLevelPreview is null || readLevelPreview is null || endLevelPreview is null) return;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        levelTest = cancellation;
        var button = this.FindControl<Button>("TestAudioLevels")!;
        var status = this.FindControl<TextBlock>("LevelTestStatus")!;
        Guid id = Guid.NewGuid();
        CaptureSettings selection = SelectedCaptureSettings();
        button.Content = "Stop level test";
        status.Text = "Opening selected audio devices…";
        string finalMessage = "Test stopped. No audio saved by the test.";
        try
        {
            await beginLevelPreview(id, selection);
            while (!cancellation.IsCancellationRequested)
            {
                if (selection != SelectedCaptureSettings())
                {
                    finalMessage = "Devices changed. Start another test to measure the new selection.";
                    break;
                }
                var capture = await readLevelPreview();
                if (cancellation.IsCancellationRequested) break;
                if (capture is not { IsActive: true })
                {
                    finalMessage = capture?.Error ?? "Audio is no longer available. Start another test.";
                    break;
                }
                bool recording = capture.RecordingDirectory is not null;
                status.Text = recording ? "Live recording · levels from the active recording devices."
                    : "Testing selected devices · audio is not saved. Stay quiet, then speak or play audio to compare.";
                DisplayLevels(capture);
                await Task.Delay(200, cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppDiagnostics.Error("settings", "Test audio levels", error);
            finalMessage = "Cannot measure audio. Check selected devices and microphone permissions.";
        }
        finally
        {
            try { await endLevelPreview(id); }
            catch (Exception error)
            {
                AppDiagnostics.Error("settings", "Stop audio level test", error);
                finalMessage = "Cannot finish audio level test. Close Settings and retry.";
            }
            levelTest = null;
            if (!closed)
            {
                DisplayLevels(null);
                status.Text = finalMessage;
                button.Content = "Test audio levels";
            }
        }
    }

    internal static double PeakDb(double peak) => double.IsFinite(peak) && peak > 0
        ? Math.Clamp(20 * Math.Log10(peak), -90, 0) : -90;

    internal void DisplayLevels(CaptureStatus? capture)
    {
        Display("Me", capture?.MeLevel, capture is { IsActive: true, MeUnavailable: null, Error: null },
            capture?.MeMuted == true);
        Display("Them", capture?.ThemLevel, capture is { IsActive: true, ThemUnavailable: null, Error: null }, false);
        void Display(string channel, double? peak, bool available, bool muted)
        {
            var label = this.FindControl<TextBlock>(channel + "LiveLevel")!;
            var meter = this.FindControl<ProgressBar>(channel + "LiveMeter")!;
            var threshold = this.FindControl<TextBox>(channel + "SilenceThresholdDb")!;
            double db = available && !muted ? PeakDb(peak ?? 0) : -90;
            meter.Value = db;
            if (muted) label.Text = "Current: Muted";
            else if (!available) label.Text = capture is null ? "Current: —" : "Current: Unavailable";
            else
            {
                string value = db <= -90 ? "≤ −90" : db.ToString("0.0", CultureInfo.InvariantCulture);
                string state = int.TryParse(threshold.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int limit)
                    && limit is >= -90 and <= -10 ? (peak < Math.Pow(10, limit / 20d) ? " · Quiet" : " · Active") : "";
                label.Text = $"Current: {value} dBFS{state}";
            }
        }
    }
    private Task<bool> AskModeSwitchAsync()
    {
        var cancel = new Button { Name = "CancelModeSwitch", Content = "Keep current mode" };
        var confirm = new Button { Name = "ConfirmModeSwitch", Content = "Switch mode" };
        var dialog = new Window
        {
            Title = "Change transcription mode", Icon = Icon, Width = 460, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(24), Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Unfinished meetings will use the selected mode when processed or resumed. Cloud API and Local optimized use separate prepared audio and checkpoints. Changing the model within a mode may require reprocessing. Cloud API calls may incur charges. Completed transcripts are retained.",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 12,
                        Children = { cancel, confirm } }
                }
            }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        return dialog.ShowDialog<bool>(this);
    }
    private void LoadTranscriptionPromptClick(object? sender, RoutedEventArgs e) => ((SettingsViewModel)DataContext!).LoadTranscriptionPrompt();
    internal Func<bool, Task<string?>>? ChoosePath { get; set; }

    private async void BrowseFfmpegClick(object? sender, RoutedEventArgs e) => await BrowsePathAsync("FfmpegExecutable");
    private async void BrowseMeetingsFolderClick(object? sender, RoutedEventArgs e) => await BrowsePathAsync("MeetingsFolder");
    private async void BrowseObsidianFolderClick(object? sender, RoutedEventArgs e) => await BrowsePathAsync("ObsidianFolder");

    private async void ChooseMicrophoneApplicationsClick(object? sender, RoutedEventArgs e) => await ChooseMicrophoneApplicationsAsync();

    internal async Task ChooseMicrophoneApplicationsAsync()
    {
        var field = this.FindControl<TextBox>("MicrophoneApplications")!;
        var button = this.FindControl<Button>("ChooseMicrophoneApplications")!;
        var message = this.FindControl<TextBlock>("MicrophonePickerError")!;
        if (!button.IsEnabled) return;
        button.IsEnabled = false;
        message.IsVisible = false;
        try
        {
            string current = field.Text ?? "";
            var choices = await (DiscoverMicrophoneApplications?.Invoke(current)
                ?? Task.Run(() => MicrophoneApplicationChoices.Discover(current)));
            if (closed) return;
            var picked = await (PickMicrophoneApplications?.Invoke(choices) ?? ShowApplicationPickerAsync(choices));
            if (!closed && picked is not null)
            {
                field.SetCurrentValue(TextBox.TextProperty, string.Join(", ", picked));
                await SaveFieldAsync(field);
            }
        }
        catch (Exception error)
        {
            AppDiagnostics.Error("settings", "Choose microphone applications", error);
            message.Text = "Cannot list applications. Enter process names manually or try again.";
            message.IsVisible = true;
        }
        finally { if (!closed) button.IsEnabled = true; }
    }

    private Task<string[]?> ShowApplicationPickerAsync(IReadOnlyList<MicrophoneApplicationChoice> choices)
    {
        var search = new TextBox { PlaceholderText = "Search applications…" };
        var list = new StackPanel { Spacing = 4 };
        var selected = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);
        foreach (var choice in choices) Add(choice);
        var cancel = new Button { Content = "Cancel" };
        var apply = new Button { Content = "Use selected applications" };
        var browse = new Button { Content = "Browse .exe…" };
        var dialog = new Window
        {
            Title = "Allowed microphone applications", Icon = Icon, Width = 520, Height = 530,
            MinWidth = 380, MinHeight = 350, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = ActualThemeVariant
        };
        var grid = new Grid { RowDefinitions = new("Auto,Auto,*,Auto"), Margin = new(20), RowSpacing = 12 };
        var help = new TextBlock
        {
            Text = "Select apps that may trigger recording reminders. Common apps, open windows and current microphone users are listed. Use selected applications to save the list.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        var scroll = new ScrollViewer { Content = list, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var actions = new WrapPanel { Children = { browse, cancel, apply } };
        foreach (var child in actions.Children) child.Margin = new(0, 0, 8, 4);
        Grid.SetRow(search, 1); Grid.SetRow(scroll, 2); Grid.SetRow(actions, 3);
        grid.Children.Add(help); grid.Children.Add(search); grid.Children.Add(scroll); grid.Children.Add(actions);
        dialog.Content = grid;
        search.TextChanged += (_, _) =>
        {
            string query = search.Text?.Trim() ?? "";
            foreach (var checkbox in selected.Values)
                checkbox.IsVisible = (checkbox.Content?.ToString() ?? "").Contains(query, StringComparison.OrdinalIgnoreCase);
        };
        browse.Click += async (_, _) =>
        {
            try
            {
                using var file = (await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Choose application", AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("Executables") { Patterns = ["*.exe"] }]
                })).FirstOrDefault();
                if (file is null) return;
                string name = file.Name;
                if (!MicrophoneApplicationFilter.IsValid(name)) return;
                search.Text = "";
                Add(new(name, name, true));
            }
            catch (Exception error)
            {
                AppDiagnostics.Error("settings", "Choose application executable", error);
                help.Text = "Cannot choose the executable. Try another file or enter its name manually in Settings.";
            }
        };
        cancel.Click += (_, _) => dialog.Close(null);
        apply.Click += (_, _) => dialog.Close(selected.Values.Where(c => c.IsChecked == true).Select(c => (string)c.Tag!).ToArray());
        return dialog.ShowDialog<string[]?>(this);

        void Add(MicrophoneApplicationChoice choice)
        {
            string key = MicrophoneApplicationFilter.Normalize(choice.ProcessName);
            if (selected.TryGetValue(key, out var existing))
            {
                if (choice.Selected) existing.IsChecked = true;
                return;
            }
            var checkbox = new CheckBox { Content = choice.Label, Tag = choice.ProcessName, IsChecked = choice.Selected };
            selected.Add(key, checkbox);
            list.Children.Add(checkbox);
        }
    }

    private async Task BrowsePathAsync(string fieldName)
    {
        bool folder = fieldName != "FfmpegExecutable";
        var error = this.FindControl<TextBlock>("PathPickerError")!;
        error.IsVisible = false;
        try
        {
            if (await (ChoosePath?.Invoke(folder) ?? PickLocalPathAsync(folder, fieldName == "ObsidianFolder")) is { } path && !closed)
            {
                var field = this.FindControl<TextBox>(fieldName)!;
                field.SetCurrentValue(TextBox.TextProperty, path);
                await SaveFieldAsync(field);
            }
        }
        catch (Exception ex)
        {
            AppDiagnostics.Error("settings", "Choose local path", ex);
            error.Text = "Cannot select a local path. You can still enter it manually.";
            error.IsVisible = true;
        }
    }

    private async Task<string?> PickLocalPathAsync(bool folder, bool obsidian)
    {
        using IStorageItem? item = folder
            ? (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = obsidian ? "Choose Obsidian export folder" : "Choose meetings folder", AllowMultiple = false
            })).FirstOrDefault()
            : (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose FFmpeg executable", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Executables") { Patterns = ["*.exe"] }]
            })).FirstOrDefault();
        return item is null ? null : item.TryGetLocalPath() ?? throw new IOException("Selection is not a local path.");
    }

    internal Func<Task<string?>>? ChooseLocalModel { get; set; }
    private async void BrowseLocalModelClick(object? sender, RoutedEventArgs e) => await BrowseLocalModelAsync();

    internal async Task BrowseLocalModelAsync()
    {
        var model = (SettingsViewModel)DataContext!;
        try
        {
            if (await (ChooseLocalModel?.Invoke() ?? PickLocalModelAsync()) is { } path)
                model.SetLocalModelPath(path);
        }
        catch (Exception ex)
        {
            AppDiagnostics.Error("settings", "Choose local ASR model", ex);
            model.ReportModelPickerError();
        }
    }

    private async Task<string?> PickLocalModelAsync()
    {
        using var file = (await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose an on-device ASR model", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("GGUF models") { Patterns = ["*.gguf"] }]
        })).FirstOrDefault();
        return file is null ? null : file.TryGetLocalPath() ?? throw new IOException("Selection is not a local path.");
    }
    private async void DownloadLocalModelClick(object? sender, RoutedEventArgs e) =>
        await ((SettingsViewModel)DataContext!).DownloadModelAsync(SettingsViewModel.Parakeet);
    private async void DownloadGigaAmClick(object? sender, RoutedEventArgs e) =>
        await ((SettingsViewModel)DataContext!).DownloadModelAsync(SettingsViewModel.GigaAm);
    private void CancelModelDownloadClick(object? sender, RoutedEventArgs e) =>
        ((SettingsViewModel)DataContext!).CancelModelDownload();
    private void LoadSummaryPromptClick(object? sender, RoutedEventArgs e) => ((SettingsViewModel)DataContext!).LoadSummaryPrompt();
    private void CloseClick(object? sender, RoutedEventArgs e) => Close();
    private ReminderEditor ReminderModel => ((SettingsViewModel)DataContext!).ReminderEditor;
    private SettingsViewModel SettingsModel => (SettingsViewModel)DataContext!;
    private void AddReminderClick(object? sender, RoutedEventArgs e) { if (!SettingsModel.IsBusy) ReminderModel.Add(); }
    private void EditReminderClick(object? sender, RoutedEventArgs e) { if (!SettingsModel.IsBusy) ReminderModel.Edit(); }
    private async void ToggleReminderClick(object? sender, RoutedEventArgs e) => await PersistReminderActionAsync(ReminderModel.Toggle);
    private async void DeleteReminderClick(object? sender, RoutedEventArgs e) => await PersistReminderActionAsync(ReminderModel.Delete);
    private async void SaveReminderClick(object? sender, RoutedEventArgs e) => await SettingsModel.PersistReminderChangeAsync(ReminderModel.Commit);
    private void CancelReminderClick(object? sender, RoutedEventArgs e) { if (!SettingsModel.IsBusy) ReminderModel.Cancel(); }
    private Task PersistReminderActionAsync(Action action) => SettingsModel.PersistReminderChangeAsync(() =>
    {
        if (ReminderModel.Selected is null) return false;
        action(); return true;
    });
    internal void ConfigureAbout(MainViewModel model, IAppUpdates updates, Func<Task> update)
    {
        if (aboutViewModel is not null) aboutViewModel.PropertyChanged -= AboutStateChanged;
        aboutViewModel = model; aboutViewModel.PropertyChanged += AboutStateChanged;
        requestUpdate = update;
        model.CurrentVersion = updates.CurrentVersion;
        var about = this.FindControl<StackPanel>("AboutPanel")!;
        about.DataContext = model; about.IsEnabled = true;
        AboutStateChanged(null, new(null));
    }
    private void AboutStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (aboutViewModel is not { } model) return;
        IsEnabled = !model.IsUpdating;
        bool hasTarget = model.AvailableVersion is not ("None" or "Not checked" or "Unknown" or "Unavailable");
        var version = this.FindControl<TextBlock>("AvailableVersion")!;
        version.IsVisible = hasTarget;
        version.Text = hasTarget ? $"Available version: {model.AvailableVersion}" : "";
        this.FindControl<Button>("UpdateButton")!.IsVisible = hasTarget;
        this.FindControl<TextBlock>("UpdateStatus")!.Text =
            model.UpdateStatus == "No update available." ? "You’re up to date" : model.UpdateStatus;
    }
    private async void UpdateClick(object? sender, RoutedEventArgs e)
    {
        if (!AboutModel.CanApplyUpdate || requestUpdate is null) return;
        if (DataContext is SettingsViewModel settings && (settings.IsBusy || settings.HasUnsavedChanges))
        { AboutModel.UpdateStatus = "Apply or discard pending settings edits before updating MeetTape."; return; }
        await requestUpdate();
    }
    private void OpenLogsFolderClick(object? sender, RoutedEventArgs e)
    {
        var error = this.FindControl<TextBlock>("LogsFolderError")!;
        error.Text = ""; error.IsVisible = false;
        try
        {
            string directory = LogsDirectory();
            Directory.CreateDirectory(directory);
            if (OpenFolder is { } open) open(directory);
            else using (Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true })) { }
        }
        catch (Exception ex)
        {
            error.Text = AppDiagnostics.UserMessage(ex, "Cannot open logs folder. Check folder permissions and Windows Explorer, then retry.");
            error.IsVisible = true;
        }
    }
}

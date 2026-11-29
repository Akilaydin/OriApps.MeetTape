using OriApps.MeetTape.Diagnostics;
using OriApps.MeetTape.Updates;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using System.Diagnostics;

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
    private MainViewModel AboutModel => (MainViewModel)this.FindControl<StackPanel>("AboutPanel")!.DataContext!;

    public SettingsWindow()
    {
        AvaloniaXamlLoader.Load(this);
        var about = this.FindControl<StackPanel>("AboutPanel")!;
        about.DataContext = new MainViewModel(); about.IsEnabled = false;
        Closed += (_, _) => { (DataContext as SettingsViewModel)?.CancelModelDownload(); (DataContext as SettingsViewModel)?.ClearSecrets(); };
        Closed += (_, _) => { if (aboutViewModel is not null) aboutViewModel.PropertyChanged -= AboutStateChanged; };
        Closing += async (_, e) =>
        {
            if (AboutModel.IsUpdating) { e.Cancel = true; return; }
            if (DataContext is not SettingsViewModel settings) return;
            if (!settings.CanSave) { e.Cancel = true; return; }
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
    private async void SaveClick(object? sender, RoutedEventArgs e)
    {
        var settings = (SettingsViewModel)DataContext!;
        if (settings.RequiresModeSwitchConfirmation && !await (ConfirmModeSwitch?.Invoke() ?? AskModeSwitchAsync()))
            return;
        await settings.SaveAsync();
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

    private async void BrowseFfmpegClick(object? sender, RoutedEventArgs e) => await BrowsePathAsync(folder: false);
    private async void BrowseMeetingsFolderClick(object? sender, RoutedEventArgs e) => await BrowsePathAsync(folder: true);

    private async Task BrowsePathAsync(bool folder)
    {
        var error = this.FindControl<TextBlock>("PathPickerError")!;
        error.IsVisible = false;
        try
        {
            if (await (ChoosePath?.Invoke(folder) ?? PickLocalPathAsync(folder)) is { } path)
                this.FindControl<TextBox>(folder ? "MeetingsFolder" : "FfmpegExecutable")!.SetCurrentValue(TextBox.TextProperty, path);
        }
        catch (Exception ex)
        {
            AppDiagnostics.Error("settings", "Choose local path", ex);
            error.Text = "Cannot select a local path. You can still enter it manually.";
            error.IsVisible = true;
        }
    }

    private async Task<string?> PickLocalPathAsync(bool folder)
    {
        using IStorageItem? item = folder
            ? (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose meetings folder", AllowMultiple = false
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
        await ((SettingsViewModel)DataContext!).DownloadParakeetAsync();
    private void CancelModelDownloadClick(object? sender, RoutedEventArgs e) =>
        ((SettingsViewModel)DataContext!).CancelModelDownload();
    private void LoadSummaryPromptClick(object? sender, RoutedEventArgs e) => ((SettingsViewModel)DataContext!).LoadSummaryPrompt();
    private void CloseClick(object? sender, RoutedEventArgs e) => Close();
    private ReminderEditor ReminderModel => ((SettingsViewModel)DataContext!).ReminderEditor;
    private void AddReminderClick(object? sender, RoutedEventArgs e) => ReminderModel.Add();
    private void EditReminderClick(object? sender, RoutedEventArgs e) => ReminderModel.Edit();
    private void ToggleReminderClick(object? sender, RoutedEventArgs e) => ReminderModel.Toggle();
    private void DeleteReminderClick(object? sender, RoutedEventArgs e) => ReminderModel.Delete();
    private void SaveReminderClick(object? sender, RoutedEventArgs e) => ReminderModel.Commit();
    private void CancelReminderClick(object? sender, RoutedEventArgs e) => ReminderModel.Cancel();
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
    private void AboutStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => IsEnabled = aboutViewModel?.IsUpdating != true;
    private async void UpdateClick(object? sender, RoutedEventArgs e)
    {
        if (!AboutModel.CanApplyUpdate || requestUpdate is null) return;
        if (DataContext is SettingsViewModel settings && (!settings.CanSave || settings.HasUnsavedChanges))
        { AboutModel.UpdateStatus = "Save settings or discard edits before updating MeetTape."; return; }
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

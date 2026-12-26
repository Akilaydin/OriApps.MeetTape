using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using OriApps.MeetTape.Sessions;
using Avalonia.Styling;
using Avalonia.VisualTree;
using System.Diagnostics;

namespace OriApps.MeetTape.Desktop;

public sealed partial class MainWindow : Window
{
    public Func<Task>? OpenSettings { get; set; }
    public Func<Task>? ExitApplication { get; set; }
    public Func<Task>? UpdateApplication { get; set; }
    internal Func<string, Task>? WriteClipboard { get; set; }
    internal Action<string>? OpenPath { get; set; }
    public bool AllowClose { get; set; }
    private MainViewModel Model => (MainViewModel)DataContext!;
    private MainViewModel? observedModel;
    private string? observedNamingDirectory;
    private MeetingTagEditor NamingEditor => this.FindControl<MeetingTagEditor>("NamingTagEditor")!;

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        DataContextChanged += (_, _) =>
        {
            this.FindControl<ListBox>("SessionList")!.ContextMenu!.DataContext = DataContext;
            if (observedModel is not null) observedModel.PropertyChanged -= NamingChanged;
            observedModel = DataContext as MainViewModel;
            observedNamingDirectory = null;
            if (observedModel is not null) observedModel.PropertyChanged += NamingChanged;
            NamingChanged(null, new(null));
        };
        Closed += (_, _) => { if (observedModel is not null) observedModel.PropertyChanged -= NamingChanged; };
        Closing += (_, e) => { if (!AllowClose) { e.Cancel = true; Hide(); } };
    }
    private void NamingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (observedModel is not { } model || observedNamingDirectory == model.NamingDirectory) return;
        observedNamingDirectory = model.NamingDirectory;
        NamingEditor.Reset(model.NamingTags, () => model.RecentTags, tags =>
        {
            model.UpdateNamingTags(tags);
            return Task.CompletedTask;
        });
    }

    private void LightThemeClick(object? sender, RoutedEventArgs e) => SetMainTheme(ThemeVariant.Light);
    private void DarkThemeClick(object? sender, RoutedEventArgs e) => SetMainTheme(ThemeVariant.Dark);
    private void SetMainTheme(ThemeVariant theme)
    {
        RequestedThemeVariant = theme;
        var light = this.FindControl<Button>("LightThemeButton")!;
        var dark = this.FindControl<Button>("DarkThemeButton")!;
        light.Classes.Set("Ghost", theme != ThemeVariant.Light);
        light.Classes.Set("Primary", theme == ThemeVariant.Light);
        dark.Classes.Set("Ghost", theme != ThemeVariant.Dark);
        dark.Classes.Set("Primary", theme == ThemeVariant.Dark);
    }
    private async void ExportAllClick(object? sender, RoutedEventArgs e) => await Model.ExportAllAsync();

    private async void ImportMediaClick(object? sender, RoutedEventArgs e)
    {
        if (!Model.CanImportMedia) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import audio or video", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Audio and video") { Patterns = MediaImport.FilePatterns }]
            });
            if (files.Count == 0) return;
            if (files[0].TryGetLocalPath() is { } path) await Model.ImportMediaAsync(path);
            else Model.SetError("Choose a local audio or video file.");
        }
        catch (Exception)
        {
            Model.SetError("Cannot open the file picker. Try again from the MeetTape window.");
        }
    }

    private async void RecordClick(object? sender, RoutedEventArgs e) => await Model.ToggleAsync();
    private async void MuteMeClick(object? sender, RoutedEventArgs e) => await Model.ToggleMeMuteAsync();
    private async void ContinueClick(object? sender, RoutedEventArgs e)
    {
        if (Model.CanName && await NamingEditor.CommitPendingAsync())
            await Model.ContinuePreparationAsync();
    }
    private async void StartNextClick(object? sender, RoutedEventArgs e)
    {
        if (Model.CanStartNextRecording && await NamingEditor.CommitPendingAsync())
            await Model.StartNextRecordingAsync();
    }
    private void PrepareClick(object? sender, RoutedEventArgs e) => Model.PrepareSelected();
    private async void AcceptClick(object? sender, RoutedEventArgs e) => await Model.ChooseAsync(TrimDecision.Accept);
    private async void SkipClick(object? sender, RoutedEventArgs e) => await Model.ChooseAsync(TrimDecision.Skip);
    private async void ResumeClick(object? sender, RoutedEventArgs e) => await Model.ResumeAsync();
    private async void RecoverClick(object? sender, RoutedEventArgs e) => await Model.RecoverAsync();
    private async void CancelProcessingClick(object? sender, RoutedEventArgs e) => await Model.CancelSelectedProcessingAsync();
    private async void CancelNamedClick(object? sender, RoutedEventArgs e) => await Model.CancelNamedRecordingAsync();
    private async void SummaryClick(object? sender, RoutedEventArgs e) => await Model.SummaryAsync();
    private async void DeleteRecordingClick(object? sender, RoutedEventArgs e) => await Model.DeleteSelectedRecordingAsync(recording =>
        new DeleteRecordingWindow(recording) { Icon = Icon }.ShowDialog<bool>(this));
    private async void SettingsClick(object? sender, RoutedEventArgs e) { if (OpenSettings is not null) await OpenSettings(); }
    private async void UpdateClick(object? sender, RoutedEventArgs e) { if (UpdateApplication is not null) await UpdateApplication(); }
    private Task WriteClipboardAsync(string text) => WriteClipboard is { } write ? write(text) :
        (Clipboard ?? throw new InvalidOperationException()).SetTextAsync(text);
    private async void CopyTranscriptClick(object? sender, RoutedEventArgs e) => await CopyDocumentAsync("transcription.md");
    private async void CopySummaryClick(object? sender, RoutedEventArgs e) => await CopyDocumentAsync("summary.md");
    internal async Task CopyDocumentAsync(string name)
    {
        var session = Model.SelectedSession;
        if (session is null || (name == "transcription.md" ? !Model.CanOpenTranscript : !Model.CanOpenSummary)) return;
        try
        {
            string markdown = await File.ReadAllTextAsync(Path.Combine(session.Directory, name));
            await WriteClipboardAsync(markdown);
            Model.SetInfo(name == "transcription.md" ? "Transcript copied." : "Summary copied.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Model.SetError("The selected Markdown file no longer exists. Refresh the meeting list.");
            await Model.RefreshAsync();
        }
        catch (Exception) { Model.SetError("Cannot copy Markdown. Check file permissions and clipboard availability; the document was retained."); }
    }
    private void FolderClick(object? sender, RoutedEventArgs e) => OpenSelected(null);
    private void TranscriptClick(object? sender, RoutedEventArgs e) => OpenSelected("transcription.md");
    private void SummaryFileClick(object? sender, RoutedEventArgs e) => OpenSelected("summary.md");
    private SessionRow? RowFrom(Control source) => source.DataContext as SessionRow ?? source.GetVisualAncestors()
        .OfType<Control>().Select(control => control.DataContext).OfType<SessionRow>().FirstOrDefault();
    internal void OpenSessionMenu(Control source, bool pointer = false)
    {
        var row = RowFrom(source);
        var current = row is null ? null : Model.Sessions.FirstOrDefault(item => item.Id == row.Id && item.Directory == row.Directory);
        if (current is null) return;
        Model.SelectedSession = current;
        var list = this.FindControl<ListBox>("SessionList")!;
        var menu = list.ContextMenu!;
        menu.DataContext = Model;
        menu.PlacementTarget = source;
        menu.Placement = pointer ? PlacementMode.Pointer : PlacementMode.Bottom;
        menu.Open(list);
    }
    private void SessionActionsClick(object? sender, RoutedEventArgs e) => OpenSessionMenu((Control)sender!);
    private void SessionContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.Source is Control source && RowFrom(source) is not null) OpenSessionMenu(source, e.TryGetPosition(null, out _));
        else if (!e.TryGetPosition(null, out _) && Model.SelectedSession is { } selected)
        {
            var list = this.FindControl<ListBox>("SessionList")!;
            if (list.ContainerFromItem(selected) is { } row) OpenSessionMenu(row);
        }
    }
    private void SessionDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Control source || source is Button || source.GetVisualAncestors().OfType<Button>().Any()) return;
        if (RowFrom(source) is not { } row) return;
        Model.SelectedSession = row;
        OpenSelected(null);
        e.Handled = true;
    }
    private void TagFilterClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: string tag }) Model.ToggleTagFilter(tag);
    }

    private void RemoveLibraryFilterClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LibraryFilterChip chip }) return;
        if (chip.IsStatus) Model.StatusFilter = 0;
        else Model.RemoveTagFilter(chip.Name);
    }

    private void SearchExcerptChanged(object? sender, EventArgs e)
    {
        if (sender is not TextBlock block) return;
        block.Inlines!.Clear();
        block.IsVisible = block.DataContext is SessionRow { SearchMatch: not null };
        if (block.DataContext is not SessionRow { SearchMatch: { } excerpt } row) return;
        int separator = excerpt.IndexOf(": ", StringComparison.Ordinal);
        if (separator < 0) return;
        block.Inlines.Add(new Run($"In {excerpt[..separator].ToLowerInvariant()}: ") { FontWeight = FontWeight.SemiBold });
        string body = excerpt[(separator + 2)..];
        string query = System.Text.RegularExpressions.Regex.Replace(row.SearchQuery, @"\s+", " ");
        // The document preview bounds extracted matches to 120 UTF-16 code units.
        if (query.Length > 120)
            query = query[..(char.IsHighSurrogate(query[119]) ? 119 : 120)];
        int match = query.Length == 0 ? -1 : body.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (match < 0) { block.Inlines.Add(new Run(body)); return; }
        // Keep the first match visible even for a very long title or surrogate pair.
        int start = Math.Max(0, match - 40);
        if (start > 0 && char.IsLowSurrogate(body[start])) start--;
        block.Inlines.Add(new Run((start > 0 ? "…" : "") + body[start..match]));
        block.Inlines.Add(new Run(body.Substring(match, query.Length)) { FontWeight = FontWeight.Bold,
            TextDecorations = TextDecorations.Underline });
        block.Inlines.Add(new Run(body[(match + query.Length)..]));
    }

    private async void CopyPathClick(object? sender, RoutedEventArgs e)
    {
        if (Model.SelectedSession is not { } row) return;
        try { await WriteClipboardAsync(Path.GetFullPath(row.Directory)); Model.SetInfo("Meeting path copied."); }
        catch (Exception) { Model.SetError("Cannot copy the meeting folder path."); }
    }

    private void MeetingDetailsClick(object? sender, RoutedEventArgs e)
    {
        if (Model.SelectedSession is not { } row) return;
        var dialog = new MeetingDetailsWindow(Model, row, WriteClipboardAsync, false, OpenPath) { Icon = Icon, RequestedThemeVariant = ActualThemeVariant };
        _ = dialog.ShowDialog(this);
    }

    private void OpenSelected(string? name)
    {
        if (Model.SelectedSession is not { } session) return;
        try
        {
            string path = name is null ? session.Directory : Path.Combine(session.Directory, name);
            if (OpenPath is { } open) open(path);
            else using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { }
        }
        catch (Exception) { Model.SetError("Cannot open the selected folder or document. Check its existence and Windows file associations."); }
    }
}

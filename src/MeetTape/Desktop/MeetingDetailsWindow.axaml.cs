using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace OriApps.MeetTape.Desktop;

public sealed partial class MeetingDetailsWindow : Window
{
    private readonly MainViewModel model;
    private readonly SessionRow original;
    private readonly Func<string, Task> copy;
    private MeetingTagEditor TagEditor => this.FindControl<MeetingTagEditor>("DetailsTagEditor")!;
    private bool saving, closeAfterTagWrite;

    internal MeetingDetailsWindow(MainViewModel model, SessionRow row, Func<string, Task> copy, bool edit)
    {
        this.model = model;
        original = row;
        this.copy = copy;
        AvaloniaXamlLoader.Load(this);
        this.FindControl<TextBox>("TitleEditor")!.Text = row.Title == "Unnamed meeting" && row.CustomTitle is null ? "" : row.Title;
        this.FindControl<Border>("LibraryEditor")!.IsVisible = row.CanEditLibrary;
        this.FindControl<Button>("SaveLibrary")!.IsVisible = row.CanEditLibrary;
        TagEditor.Reset(row.Tags, () => model.RecentTags, async tags =>
        {
            if (model.CurrentMeeting(original) is not { CanEditLibrary: true } current)
                throw new InvalidOperationException("The selected meeting cannot be changed.");
            await model.SaveMeetingTagsAsync(current, tags);
        });
        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        }, RoutingStrategies.Tunnel);
        Closing += (_, e) =>
        {
            if (saving || TagEditor.IsBusy) e.Cancel = true;
            if (!saving && TagEditor.IsBusy) closeAfterTagWrite = true;
        };
        TagEditor.EditFinished += saved =>
        {
            if (!closeAfterTagWrite) return;
            closeAfterTagWrite = false;
            if (saved) Dispatcher.UIThread.Post(Close);
        };
        model.PropertyChanged += ModelChanged;
        Closed += (_, _) => model.PropertyChanged -= ModelChanged;
        if (edit) Opened += (_, _) => this.FindControl<TextBox>("TitleEditor")!.Focus();
        RefreshDetails();
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshDetails();

    private void RefreshDetails()
    {
        var row = model.CurrentMeeting(original);
        this.FindControl<TextBlock>("DetailsTitle")!.Text = row?.Title ?? original.Title;
        this.FindControl<TextBlock>("DetailsOverview")!.Text = row is null ? "Meeting no longer available" :
            $"{row.Date} · {row.Duration} · {row.DisplayStatus}";
        this.FindControl<TextBlock>("DetailsProfile")!.Text = row?.TranscriptionProfile ?? "";
        this.FindControl<TextBox>("MeetingDetailsText")!.Text = row is null ? "Meeting no longer available." :
            string.Join(Environment.NewLine, new[] { row.ProcessingLabel, row.Details, row.Diagnostic }.Where(s => !string.IsNullOrWhiteSpace(s)));
        this.FindControl<Button>("SaveLibrary")!.IsEnabled = row?.CanEditLibrary == true && !saving;
    }

    private void ShowError(string message)
    {
        var error = this.FindControl<TextBlock>("EditError")!;
        error.Text = message;
        error.IsVisible = true;
    }

    private async void SaveClick(object? sender, RoutedEventArgs e)
    {
        if (saving || TagEditor.IsBusy || model.CurrentMeeting(original) is not { CanEditLibrary: true } row) return;
        string title = (this.FindControl<TextBox>("TitleEditor")!.Text ?? "").Trim();
        if (title.Any(char.IsControl) || (title.Length == 0 && original.Title != "Unnamed meeting"))
        { ShowError("Enter a meeting name on one line."); return; }
        saving = true;
        RefreshDetails();
        bool committed = false;
        try
        {
            if (!await TagEditor.CommitPendingAsync()) return;
            string? overrideTitle = title.Length == 0 ? null : title == original.Title ? original.CustomTitle : title;
            if (overrideTitle != row.CustomTitle)
                await model.SaveMeetingTitleAsync(row, overrideTitle);
            model.SetInfo("Meeting details saved.");
            committed = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        { ShowError("Could not save meeting details. Check the meeting folder and try again."); }
        finally
        {
            saving = false;
            if (committed) Close();
            else RefreshDetails();
        }
    }

    private void CloseClick(object? sender, RoutedEventArgs e) { if (!saving) Close(); }

    private async void CopyClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await copy(this.FindControl<TextBox>("MeetingDetailsText")!.Text ?? "");
            model.SetInfo("Meeting details copied.");
        }
        catch (Exception) { model.SetError("Cannot copy details. Select the text and press Ctrl+C."); }
    }
}

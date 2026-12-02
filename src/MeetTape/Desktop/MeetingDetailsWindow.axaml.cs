using Avalonia.Controls;
using System.Diagnostics;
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
    private readonly Action<string>? openPath;
    private MeetingTagEditor TagEditor => this.FindControl<MeetingTagEditor>("DetailsTagEditor")!;
    private bool saving, closeAfterTagWrite, acting;
    private ProcessingAction nextAction;

    private enum ProcessingAction { None, Resume, Recover, Prepare }

    internal MeetingDetailsWindow(MainViewModel model, SessionRow row, Func<string, Task> copy, bool edit, Action<string>? openPath = null)
    {
        this.model = model;
        original = row;
        this.copy = copy;
        this.openPath = openPath;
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
            if (saving || acting || TagEditor.IsBusy) e.Cancel = true;
            if (!saving && !acting && TagEditor.IsBusy) closeAfterTagWrite = true;
        };
        TagEditor.EditFinished += saved =>
        {
            RefreshDetails();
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
        this.FindControl<Button>("SaveLibrary")!.IsEnabled = row?.CanEditLibrary == true && !saving && !acting;
        this.FindControl<Button>("DetailsOpenSummary")!.IsVisible = row?.HasSummary == true;
        this.FindControl<Button>("DetailsOpenTranscript")!.IsVisible = row?.HasTranscript == true;
        this.FindControl<WrapPanel>("DetailsDocuments")!.IsVisible = row is { HasSummary: true } or { HasTranscript: true };

        var (heading, reason) = row?.DisplayStatus switch
        {
            "Paused" => ("Processing paused", "Processing was paused. Check the settings before resuming."),
            "Canceled" => ("Processing canceled", "The recording and saved progress were kept."),
            "Ready to transcribe" => ("Processing not started", "This recording is ready to transcribe."),
            "Needs trim" => ("Trim needed", "Choose a trim interval or keep the full recording to continue."),
            "Failed" => ("Recording failed", "The recording could not be completed."),
            "Interrupted" => ("Recording interrupted", "Check the saved audio before continuing."),
            "Invalid metadata" => ("Meeting unavailable", "The meeting metadata could not be read."),
            _ => ("", "")
        };
        this.FindControl<Border>("ProcessingAttention")!.IsVisible = heading.Length > 0;
        this.FindControl<TextBlock>("ProcessingAttentionTitle")!.Text = heading;
        this.FindControl<TextBlock>("ProcessingReason")!.Text = string.IsNullOrWhiteSpace(row?.Diagnostic) ? reason : row.Diagnostic;
        nextAction = heading.Length == 0 ? ProcessingAction.None :
            row is { CanRecover: true } ? ProcessingAction.Recover :
            row is { NeedsPreparation: true } ? ProcessingAction.Prepare :
            row is { CanResume: true } ? ProcessingAction.Resume : ProcessingAction.None;
        var action = this.FindControl<Button>("DetailsProcessingAction")!;
        action.IsVisible = nextAction != ProcessingAction.None;
        action.Content = nextAction switch
        {
            ProcessingAction.Recover => "Recover recording",
            ProcessingAction.Prepare => "Name / Trim",
            ProcessingAction.Resume => "Resume processing",
            _ => null
        };
        action.IsEnabled = CanRun(nextAction, row);
    }

    private bool CanRun(ProcessingAction action, SessionRow? row) =>
        !acting && !saving && !TagEditor.IsBusy && row is not null && model.SelectedSession is { } selected &&
        selected.Id == row.Id && string.Equals(selected.Directory, row.Directory, StringComparison.OrdinalIgnoreCase) &&
        (action switch
        {
            ProcessingAction.Resume => model.CanResume,
            ProcessingAction.Recover => model.CanRecover,
            ProcessingAction.Prepare => model.CanPrepare,
            _ => false
        });

    private async void ProcessingActionClick(object? sender, RoutedEventArgs e)
    {
        var action = nextAction;
        if (!CanRun(action, model.CurrentMeeting(original))) return;
        ShowActionError(null);
        if (action == ProcessingAction.Prepare)
        {
            model.PrepareSelected();
            Close();
            return;
        }

        acting = true;
        RefreshDetails();
        try
        {
            if (action == ProcessingAction.Resume) await model.ResumeAsync();
            else await model.RecoverAsync();
            ShowActionError(model.ErrorText);
        }
        finally
        {
            acting = false;
            RefreshDetails();
        }
    }

    private void OpenSummaryClick(object? sender, RoutedEventArgs e) => OpenDocument("summary.md", summary: true);
    private void OpenTranscriptClick(object? sender, RoutedEventArgs e) => OpenDocument("transcription.md", summary: false);

    private void OpenDocument(string name, bool summary)
    {
        if (model.CurrentMeeting(original) is not { } row || !(summary ? row.HasSummary : row.HasTranscript)) return;
        try
        {
            var path = Path.Combine(row.Directory, name);
            if (!File.Exists(path))
            {
                ShowActionError("This document is no longer available.");
                return;
            }
            if (openPath is { } open) open(path);
            else using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { }
            ShowActionError(null);
        }
        catch (Exception)
        {
            ShowActionError("Cannot open the selected document. Check its availability and Windows file associations.");
        }
    }

    private void ShowActionError(string? message)
    {
        var error = this.FindControl<TextBlock>("DetailsActionError")!;
        error.Text = message;
        error.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private void ShowError(string message)
    {
        var error = this.FindControl<TextBlock>("EditError")!;
        error.Text = message;
        error.IsVisible = true;
    }

    private async void SaveClick(object? sender, RoutedEventArgs e)
    {
        if (saving || acting || TagEditor.IsBusy || model.CurrentMeeting(original) is not { CanEditLibrary: true } row) return;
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

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;

namespace MeetTape.UiTests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task DetailsOpenOnlyAvailableDocumentsAndKeepDiagnosticsCollapsed()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var basis = Assert.Single(fake.Snapshot.Sessions);
        string summary = Path.Combine(basis.Directory, "summary.md");
        string transcript = Path.Combine(basis.Directory, "transcription.md");
        File.WriteAllText(summary, "A long summary is not part of this window.");
        var model = new MainViewModel(fake);
        List<string> opened = [];
        var window = new MainWindow { DataContext = model, OpenPath = opened.Add };
        window.Show();
        try
        {
            await model.RefreshAsync();
            model.SelectedSession = Assert.Single(model.Sessions);
            Click(window, "MeetingDetails");
            var details = Assert.IsType<MeetingDetailsWindow>(Assert.Single(window.OwnedWindows));
            var summaryButton = details.FindControl<Button>("DetailsOpenSummary")!;
            var transcriptButton = details.FindControl<Button>("DetailsOpenTranscript")!;
            Assert.True(summaryButton.IsVisible);
            Assert.False(transcriptButton.IsVisible);
            Assert.False(details.FindControl<Expander>("DetailsDiagnostics")!.IsExpanded);
            Assert.Equal("Tags save automatically", details.FindControl<TextBlock>("TagAutoSaveHint")!.Text);
            summaryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(summary, Assert.Single(opened));

            File.WriteAllText(transcript, "A long transcript is not part of this window.");
            File.Delete(summary);
            await model.RefreshAsync();
            Assert.True(transcriptButton.IsVisible);
            Assert.False(summaryButton.IsVisible);
            summaryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            transcriptButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { summary, transcript }, opened);
        }
        finally
        {
            foreach (var details in window.OwnedWindows.ToArray()) details.Close();
            Close(window, model);
        }
    }

    [AvaloniaFact]
    public async Task DetailsShowsPauseReasonAndNeverResumesAnotherMeeting()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var basis = Assert.Single(fake.Snapshot.Sessions);
        var paused = basis.Data! with
        {
            JobState = JobState.Paused,
            Stages = new(basis.Data!.Stages) { ["trim"] = new(false, StageState.Disabled), ["transcribe"] = new(true, StageState.Paused) }
        };
        const string reason = "The transcription provider rejected the configured model.";
        var other = Path.Combine(fixture.Root, "second");
        Directory.CreateDirectory(other);
        fake.Snapshot = fake.Snapshot with { Sessions = [
            basis with { Data = paused, Diagnostic = reason },
            basis with { Directory = other, Data = paused with { Id = Guid.NewGuid(), Title = "Other meeting" }, Diagnostic = reason }
        ] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await model.RefreshAsync();
            var target = model.Sessions.Single(row => row.Directory == basis.Directory);
            model.SelectedSession = target;
            Click(window, "MeetingDetails");
            var details = Assert.IsType<MeetingDetailsWindow>(Assert.Single(window.OwnedWindows));
            Assert.True(details.FindControl<Border>("ProcessingAttention")!.IsVisible);
            Assert.Equal(reason, details.FindControl<TextBlock>("ProcessingReason")!.Text);
            Assert.False(details.FindControl<Expander>("DetailsDiagnostics")!.IsExpanded);
            var action = details.FindControl<Button>("DetailsProcessingAction")!;
            Assert.Equal("Resume processing", action.Content);
            Assert.True(action.IsEnabled);

            model.SelectedSession = model.Sessions.Single(row => row.Directory == other);
            Assert.False(action.IsEnabled);
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, fake.Resumes);

            model.SelectedSession = target;
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => fake.Resumes == 1 && !model.IsBusy);
        }
        finally
        {
            foreach (var details in window.OwnedWindows.ToArray()) details.Close();
            Close(window, model);
        }
    }
}

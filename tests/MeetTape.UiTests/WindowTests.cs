using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.LogicalTree;
using System.Collections.Specialized;

[assembly: AvaloniaTestApplication(typeof(MeetTape.UiTests.TestApp))]

namespace MeetTape.UiTests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task ImportMediaIsAvailableOnlyWhileIdle()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show();
        await model.RefreshAsync();
        Dispatcher.UIThread.RunJobs();
        var button = window.FindControl<Button>("ImportMediaButton")!;
        Assert.True(button.IsEnabled);
        await model.ImportMediaAsync("selected.mp4");
        Assert.Equal("selected.mp4", fake.ImportedPath);
        Assert.True(model.IsNamingImport);
        Assert.Equal("Design review", window.FindControl<TextBox>("MeetingTitle")!.Text);
        Assert.False(button.IsEnabled);
        Assert.False(model.CanStartNextRecording);

        model.MeetingTitle = "Imported interview";
        await model.ContinuePreparationAsync();
        Assert.Equal("Imported interview", fake.Title);
        Assert.False(model.IsNaming);
        Assert.True(model.ShowTrim);
        await model.ChooseAsync(TrimDecision.Skip);
        Assert.False(model.ShowTrim);
        Assert.Equal(0, fake.Resumes);

        await fake.StartAsync();
        await model.RefreshAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.False(button.IsEnabled);
        await model.ImportMediaAsync("another.mp4");
        Assert.Equal("selected.mp4", fake.ImportedPath);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task ExitDuringImportStartsShutdownAndKeepsOtherActionsBlockedUntilJoined()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture)
        {
            ImportCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ShutdownCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var model = new MainViewModel(fake);
        await model.RefreshAsync();
        Task import = model.ImportMediaAsync("selected.mp4");
        Assert.True(model.IsBusy);
        Task<bool> exit = model.ShutdownAsync();
        Assert.Equal(1, fake.Shutdowns);
        Assert.False(exit.IsCompleted);
        Assert.False(model.CanRecord);
        fake.ImportCompletion.SetResult();
        await import;
        Assert.True(model.IsBusy);
        Assert.False(model.IsNaming);
        Assert.False(await model.ShutdownAsync());
        Assert.Equal(1, fake.Shutdowns);
        fake.ShutdownCompletion.SetResult();
        Assert.True(await exit);
        Assert.False(model.CanRecord);
        model.Detach();
    }

    [AvaloniaTheory]
    [InlineData(RecordingState.Failed)]
    [InlineData(RecordingState.Interrupted)]
    public async Task FailedOrInterruptedRowOffersExplicitRecoveryAndRefreshesActions(RecordingState state)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        fake.Snapshot = fake.Snapshot with { Sessions = [session with { Data = session.Data! with
        {
            RecordingState = state, JobState = JobState.Paused,
            Stages = new(session.Data.Stages) { ["trim"] = new(true, StageState.AwaitingUser) }
        } }] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync(); Dispatcher.UIThread.RunJobs();
        var row = window.FindControl<ListBox>("SessionList")!.ContainerFromIndex(0)!;
        var actions = row.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SessionActions");
        actions.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(session.Data.Id, model.SelectedSession!.Id);
        Assert.True(window.FindControl<MenuItem>("RecoverSession")!.IsEnabled);
        Assert.False(window.FindControl<MenuItem>("ResumeSession")!.IsEnabled);
        Click(window, "RecoverSession");
        await WaitFor(() => fake.Recovers == 1 && !model.IsBusy);
        Assert.Equal(session.Directory, fake.RecoveredDirectory);
        Assert.Equal(session.Data.Id, fake.RecoveredId);
        Assert.Equal("Awaiting trim choice", model.SelectedSession!.Status);
        Assert.True(model.CanPrepare);
        Assert.False(model.CanRecover);
        Assert.False(model.CanResume);
        Assert.Contains("recovered", model.InfoText);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task RecoveryDisablesDuringCaptureBusyAndWhenSelectionChanges()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        fake.Snapshot = fake.Snapshot with { Sessions = [session with { Data = session.Data! with
        {
            RecordingState = RecordingState.Failed, JobState = JobState.Paused
        } }] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        model.SelectedSession = model.Sessions[0];
        fake.Snapshot = fake.Snapshot with { Capture = new(true, TimeSpan.FromSeconds(10), 0, 0, null) };
        await model.RefreshAsync();
        Assert.False(window.FindControl<MenuItem>("RecoverSession")!.IsEnabled);
        await model.RecoverAsync(); Assert.Equal(0, fake.Recovers);
        fake.Snapshot = fake.Snapshot with { Capture = new(false, TimeSpan.Zero, 0, 0, null) };
        await model.RefreshAsync();
        Assert.True(model.CanRecover);
        fake.RecoverCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task recovering = model.RecoverAsync();
        await WaitFor(() => fake.Recovers == 1);
        Assert.True(model.IsBusy);
        Assert.False(window.FindControl<MenuItem>("RecoverSession")!.IsEnabled);
        model.SelectedSession = null;
        fake.RecoverCompletion.SetResult();
        await recovering;
        Assert.Equal(RecordingState.Recorded, fake.Snapshot.Sessions[0].Data!.RecordingState);
        Assert.False(model.CanRecover);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task RecoveryFailureKeepsActionableAudioErrorEvenAfterOldCaptureErrorRefresh()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture) { RecoverFailure = "them.mp3 MP3 length differs from finalized header; file may be truncated." };
        var session = fake.Snapshot.Sessions[0];
        fake.Snapshot = fake.Snapshot with { Capture = new(false, TimeSpan.Zero, 0, 0, "Device disconnected."),
            Sessions = [session with { Data = session.Data! with { RecordingState = RecordingState.Failed } }] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        model.SelectedSession = model.Sessions[0];
        await model.RecoverAsync();
        Assert.Contains("them.mp3", model.ErrorText);
        Assert.Contains("truncated", model.ErrorText);
        Assert.Equal(RecordingState.Failed, fake.Snapshot.Sessions[0].Data!.RecordingState);
        Assert.True(model.CanRecover);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task OverflowAndRightClickShareTheCorrectRowMenuAndDoubleClickOpensThatFolder()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var basis = fake.Snapshot.Sessions[0];
        var second = basis with { Directory = Path.Combine(fixture.Root, "second"),
            Data = basis.Data! with { Id = Guid.NewGuid(), Title = "Second meeting", StartedAtUtc = basis.Data!.StartedAtUtc.AddMinutes(-1) } };
        Directory.CreateDirectory(second.Directory);
        fake.Snapshot = fake.Snapshot with { Sessions = [basis, second] };
        var model = new MainViewModel(fake);
        var opened = new List<string>();
        var window = new MainWindow { DataContext = model, OpenPath = opened.Add };
        window.Show(); await model.RefreshAsync(); Dispatcher.UIThread.RunJobs();
        var list = window.FindControl<ListBox>("SessionList")!;
        var row = list.ContainerFromIndex(1)!;
        var overflow = row.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SessionActions");
        var buttonPoint = overflow.TranslatePoint(new Point(overflow.Bounds.Width / 2, overflow.Bounds.Height / 2), window)!.Value;
        window.MouseDown(buttonPoint, MouseButton.Left); window.MouseUp(buttonPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(second.Data!.Id, model.SelectedSession!.Id);
        Assert.True(((ListBoxItem)row).IsSelected);
        var check = row.GetVisualDescendants().OfType<PathIcon>().Single(icon => icon.Name == "CheckSelected");
        Assert.False(check.IsVisible, "The selected meeting should be highlighted without ShadUI's checkmark.");
        var menu = list.ContextMenu!; Assert.True(menu.IsOpen);
        window.FindControl<MenuItem>("OpenSessionFolder")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(second.Directory, Assert.Single(opened)); menu.Close();
        model.SelectedSession = model.Sessions[0];
        var point = row.TranslatePoint(new Point(24, row.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Right); window.MouseUp(point, MouseButton.Right); Dispatcher.UIThread.RunJobs();
        Assert.True(menu.IsOpen); Assert.Equal(second.Data.Id, model.SelectedSession!.Id); menu.Close();
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, opened.Count); Assert.All(opened, path => Assert.Equal(second.Directory, path));
        var empty = list.TranslatePoint(new Point(24, list.Bounds.Height - 3), window)!.Value;
        window.MouseDown(empty, MouseButton.Right); window.MouseUp(empty, MouseButton.Right); Dispatcher.UIThread.RunJobs();
        Assert.False(menu.IsOpen);
        Close(window, model);
    }

    [AvaloniaTheory]
    [InlineData(700, false, 2)]
    [InlineData(1100, false, 2)]
    [InlineData(700, true, 2)]
    [InlineData(700, false, 1)]
    [InlineData(700, false, 6)]
    public async Task LongLibraryPreviewWrapsWithoutPushingMeetingActionsOffScreen(int width, bool transcriptMatch, int lines)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var directory = fixture.SessionDirectory;
        File.WriteAllText(Path.Combine(directory, "summary.md"),
            "# Overview\n" + string.Concat(Enumerable.Repeat("Long description of the meeting and follow-up decisions. ", 20)));
        File.WriteAllText(Path.Combine(directory, "transcription.md"),
            "querymatch" + new string('W', 220));
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model, Width = width };
        window.Show();
        try
        {
            await model.RefreshAsync();
            if (transcriptMatch)
            {
                model.SearchText = "querymatch";
                await WaitFor(() => !model.SearchingDocuments);
                Assert.NotNull(Assert.Single(model.Sessions).SearchMatch);
            }
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var list = window.FindControl<ListBox>("SessionList")!;
            var row = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(0));
            var overflow = row.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SessionActions");
            var listRight = list.TranslatePoint(new Point(list.Bounds.Width, 0), window)!.Value.X;
            var overflowRight = overflow.TranslatePoint(new Point(overflow.Bounds.Width, 0), window)!.Value.X;
            Assert.True(overflowRight <= listRight + 1, $"The actions end at {overflowRight}, outside the list edge at {listRight}.");
            if (transcriptMatch)
            {
                var excerpt = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "SearchExcerpt");
                Assert.True(excerpt.IsVisible);
                Assert.Contains(excerpt.Inlines!.OfType<Avalonia.Controls.Documents.Run>(), run =>
                    run.Text == "querymatch" && run.FontWeight == Avalonia.Media.FontWeight.Bold);
                Assert.Equal(2, excerpt.MaxLines);
                return;
            }
            var preview = row.GetVisualDescendants().OfType<TextBlock>()
                .Single(text => text.Text == Assert.Single(model.Sessions).SummaryPreview);
            Assert.Equal(2, preview.MaxLines);
            model.SetLibraryPreviewLines(lines);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(lines, preview.MaxLines);
            Assert.Equal(lines, preview.TextLayout.TextLines.Count);
            overflowRight = overflow.TranslatePoint(new Point(overflow.Bounds.Width, 0), window)!.Value.X;
            Assert.True(overflowRight <= listRight + 1, "Changing the preview height must not widen the row.");
            Assert.True(preview.TextLayout.TextLines[^1].HasCollapsed);
        }
        finally { Close(window, model); }
    }

    [AvaloniaFact]
    public async Task GeneralSettingsAutosaveMeetingPreviewLineCount()
    {
        using var fixture = new Fixture();
        var library = new MainViewModel();
        var settings = new SettingsViewModel(fixture.ConfigPath, [], applySettings: updated =>
        {
            library.SetLibraryPreviewLines(updated.Settings.LibraryPreviewLines);
            return Task.CompletedTask;
        });
        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        var choice = window.FindControl<ComboBox>("LibraryPreviewLines")!;
        Assert.Equal(2, choice.SelectedItem);
        choice.SelectedItem = 6;
        Assert.Null(window.FindControl<Button>("SaveSettings"));
        await WaitFor(() => !settings.IsBusy && library.LibraryPreviewLines == 6);
        Assert.False(settings.HasUnsavedChanges);
        Assert.True(settings.Saved);
        Assert.Equal(6, library.LibraryPreviewLines);
        Assert.Equal(6, ConfigurationLoader.LoadForCapture(fixture.ConfigPath).Settings.LibraryPreviewLines);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamingCommitsPendingTagsForRecordingAndImport(bool imported)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = Assert.Single(fake.Snapshot.Sessions);
        SessionStore.Save(session.Directory, session.Data!);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await model.RefreshAsync();
            if (imported) await model.ImportMediaAsync("selected.mp4");
            else { await model.ToggleAsync(); await model.ToggleAsync(); }
            Assert.True(model.IsNaming);
            var editor = window.FindControl<MeetingTagEditor>("NamingTagEditor")!;
            var input = editor.FindControl<TextBox>("TagInput")!;
            input.Text = new string('x', 61);
            Click(window, "ContinuePreparation");
            Assert.True(editor.FindControl<TextBlock>("TagError")!.IsVisible);
            Assert.Equal(0, fake.Prepares);
            input.Text = "Project";
            Click(window, "ContinuePreparation");
            await WaitFor(() => !model.IsNaming && !model.IsBusy);
            Assert.Equal(1, fake.Prepares);
            Assert.Equal("Project", Assert.Single(MeetingLibraryMetadata.Read(session.Directory).Tags));
        }
        finally { Close(window, model); }
    }

    [AvaloniaFact]
    public async Task DetailsSavesTagsWithoutSavingTitleAndEscapeClosesFromTagInput()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var first = Assert.Single(fake.Snapshot.Sessions);
        var second = first with { Directory = Path.Combine(fixture.Root, "second"),
            Data = first.Data! with { Id = Guid.NewGuid(), Title = "Second", StartedAtUtc = first.Data!.StartedAtUtc.AddMinutes(-1) } };
        Directory.CreateDirectory(second.Directory);
        SessionStore.Save(first.Directory, first.Data!);
        SessionStore.Save(second.Directory, second.Data!);
        MeetingLibraryMetadata.SaveTags(second.Directory, second.Data!.Id, ["Work", "Planning"]);
        fake.Snapshot = fake.Snapshot with { Sessions = [first, second] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await model.RefreshAsync();
            window.FindControl<ListBox>("SessionList")!.SelectedIndex = 0;
            Click(window, "MeetingDetails");
            var details = Assert.IsType<MeetingDetailsWindow>(Assert.Single(window.OwnedWindows));
            var editor = details.FindControl<MeetingTagEditor>("DetailsTagEditor")!;
            details.FindControl<TextBox>("TitleEditor")!.Text = "Unsaved rename";
            var input = editor.FindControl<TextBox>("TagInput")!;
            Assert.True(input.Focus());
            var suggestions = editor.FindControl<WrapPanel>("SuggestionChips")!;
            Assert.Contains(suggestions.Children.OfType<Button>(), b => Equals(b.Content, "Planning"));
            details.KeyTextInput("wo");
            await WaitFor(() => suggestions.Children.Count == 1);
            Assert.Equal("Work", Assert.IsType<Button>(Assert.Single(suggestions.Children)).Content);
            Assert.IsType<Button>(Assert.Single(suggestions.Children)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !editor.IsBusy && model.Sessions[0].Tags.Contains("Work"));
            input.Text = "Unconfirmed";
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Assert.Empty(window.OwnedWindows);
            Assert.Equal("Work", Assert.Single(MeetingLibraryMetadata.Read(first.Directory).Tags));
            Assert.Null(MeetingLibraryMetadata.Read(first.Directory).Title);

            window.FindControl<ListBox>("SessionList")!.SelectedIndex = 0;
            Click(window, "MeetingDetails");
            details = Assert.IsType<MeetingDetailsWindow>(Assert.Single(window.OwnedWindows));
            editor = details.FindControl<MeetingTagEditor>("DetailsTagEditor")!;
            var chip = Assert.IsType<Button>(Assert.Single(editor.FindControl<WrapPanel>("TagChips")!.Children));
            chip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => !editor.IsBusy && model.Sessions[0].Tags.Count == 0);
            details.FindControl<TextBox>("TitleEditor")!.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Assert.Empty(window.OwnedWindows);
            Assert.Empty(MeetingLibraryMetadata.Read(first.Directory).Tags);
        }
        finally { foreach (var dlg in window.OwnedWindows.ToArray()) dlg.Close(); Close(window, model); }
    }

    [AvaloniaFact]
    public async Task ExportAllKeepsCaptureControlsAndShutdownAvailable()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show();
        await model.RefreshAsync();
        await model.ToggleAsync();
        Assert.True(model.IsRecording);
        fake.ExportRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task exporting = model.ExportAllAsync();
        Assert.False(window.FindControl<Button>("ExportAll")!.IsEnabled);
        Assert.True(model.CanRecord);
        Assert.True(model.CanMuteMe);
        await model.ExportAllAsync();
        Assert.Equal(1, fake.ExportReads);
        await model.ToggleMeMuteAsync();
        Assert.True(fake.Snapshot.Capture.MeMuted);
        await model.ToggleFromHotkeyAsync();
        Assert.Equal(1, fake.Stops);
        Assert.True(await model.ShutdownAsync());
        Assert.Equal(1, fake.Shutdowns);
        fake.ExportRead.SetResult(fake.Snapshot);
        await exporting;
        Assert.Empty(model.InfoText);
        window.Close();
    }

    [AvaloniaFact]
    public async Task ExportAllIncludesMeetingsHiddenBySearchWithoutAutomaticExport()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var basis = fake.Snapshot.Sessions[0];
        var ready = basis with { Data = Published(basis.Data!) };
        SessionStore.Save(ready.Directory, ready.Data!);
        File.WriteAllText(Path.Combine(ready.Directory, "transcription.md"), "Hello");
        fake.Snapshot = fake.Snapshot with { Sessions = [ready] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show();
        await model.RefreshAsync();
        model.SearchText = "unmatched query";
        await WaitFor(() => !model.SearchingDocuments);
        Assert.Empty(model.Sessions);
        Click(window, "ExportAll");
        await WaitFor(() => model.InfoText.Contains("Settings") && model.CanRecord);
        string folder = Path.Combine(fixture.Root, "vault");
        fake.Snapshot = fake.Snapshot with { ObsidianExportFolder = folder };
        Click(window, "ExportAll");
        await WaitFor(() => model.InfoText.Contains("Exported: 1") && model.CanRecord);
        Assert.Single(Directory.GetFiles(folder, "*.md", SearchOption.AllDirectories));
        await model.ExportAllAsync();
        Assert.Contains("Exported: 0 · Skipped: 1 · Failed: 0", model.InfoText);
        window.Close();
    }

    [AvaloniaFact]
    public async Task LibraryEditsStayWithTheOriginalFolderAndSearchRespectsScope()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var basis = fake.Snapshot.Sessions[0];
        var data = Published(basis.Data!) with { Title = "Original name", JobState = JobState.Running,
            Stages = new(basis.Data!.Stages) { ["transcribe"] = new(true, StageState.Running, 1, 3) } };
        SessionStore.Save(basis.Directory, data);
        using var processingLease = SessionStore.AcquireLease(basis.Directory);
        string manifest = File.ReadAllText(Path.Combine(basis.Directory, "session.json"));
        File.WriteAllText(Path.Combine(basis.Directory, "summary.md"), "# Notes\n- **Decision** about [delivery](https://example.test).");
        File.WriteAllText(Path.Combine(basis.Directory, "transcription.md"), new string('x', 8190) + "quiet signal");
        fake.Snapshot = fake.Snapshot with { Sessions = [basis with { Data = data }] };

        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        string? copiedPath = null;
        window.WriteClipboard = text => { copiedPath = text; return Task.CompletedTask; };
        window.Show();
        await model.RefreshAsync();
        Assert.Equal("Decision about delivery.", Assert.Single(model.Sessions).SummaryPreview);
        window.FindControl<ListBox>("SessionList")!.SelectedIndex = 0;
        Click(window, "CopyMeetingPath");
        Assert.Equal(basis.Directory, copiedPath);

        Click(window, "MeetingDetails");
        var details = Assert.IsType<MeetingDetailsWindow>(Assert.Single(window.OwnedWindows));
        Assert.Equal(window.ActualThemeVariant, details.ActualThemeVariant);
        details.FindControl<TextBox>("TitleEditor")!.Text = "Renamed discussion";
        details.FindControl<MeetingTagEditor>("DetailsTagEditor")!.FindControl<TextBox>("TagInput")!.Text = "Work";
        // Save name also commits a valid pending tag without Add tag.
        Click(details, "SaveLibrary");
        await WaitFor(() => window.OwnedWindows.Count() == 0);
        Assert.Equal("Renamed discussion", Assert.Single(model.Sessions).Title);
        Assert.Equal("Work", Assert.Single(Assert.Single(model.Sessions).Tags));
        Assert.Equal(manifest, File.ReadAllText(Path.Combine(basis.Directory, "session.json")));
        window.FindControl<ListBox>("SessionList")!.SelectedIndex = 0;
        Click(window, "CopyMeetingPath");
        Assert.Equal(basis.Directory, copiedPath);
        var finished = Published(data);
        SessionStore.Save(basis.Directory, finished);
        fake.Snapshot = fake.Snapshot with { Sessions = [basis with { Data = finished }] };
        await model.RefreshAsync();
        Assert.Equal("Renamed discussion", Assert.Single(model.Sessions).Title);

        model.LoadSearchPreferences(fixture.Root);
        model.SearchText = "QUIET SIGNAL";
        await WaitFor(() => !model.SearchingDocuments);
        Assert.StartsWith("Transcript:", Assert.Single(model.Sessions).SearchMatch);
        Assert.Equal("All fields", model.SearchScopeLabel);
        var searchScopes = window.FindControl<Button>("MeetingSearchScopes")!;
        searchScopes.Flyout!.ShowAt(searchScopes);
        var scopeContent = Assert.IsType<StackPanel>(Assert.IsType<Flyout>(searchScopes.Flyout).Content);
        var transcriptScope = scopeContent.Children.OfType<CheckBox>().Single(check => Equals(check.Content, "Transcript"));
        Assert.True(transcriptScope.IsChecked);
        transcriptScope.IsChecked = false;
        searchScopes.Flyout.Hide();
        await WaitFor(() => !model.SearchingDocuments);
        Assert.False(model.SearchTranscript);
        Assert.Equal("Title, Date, Tags, Summary", model.SearchScopeLabel);
        Assert.Empty(model.Sessions);
        model.SearchText = "delivery";
        await WaitFor(() => !model.SearchingDocuments);
        Assert.StartsWith("Summary:", Assert.Single(model.Sessions).SearchMatch);
        model.SearchText = "work";
        Assert.Single(model.Sessions);
        model.ToggleTagFilter("WORK");
        Assert.Single(model.Sessions);
        model.ToggleTagFilter("Personal");
        Assert.Empty(model.Sessions);
        Assert.Equal("0 of 1 meetings", model.LibraryCountLabel);
        Assert.Equal(new[] { "Personal", "WORK" }, model.LibraryFilterChips.Select(chip => chip.Name));
        model.RemoveTagFilter("personal");
        Assert.Single(model.Sessions);
        Assert.Equal("1 of 1 meetings", model.LibraryCountLabel);
        model.ClearTagFilters();

        var reopened = new MainViewModel(fake);
        reopened.LoadSearchPreferences(fixture.Root);
        await reopened.RefreshAsync();
        Assert.False(reopened.SearchTranscript);
        Assert.Equal("Renamed discussion", Assert.Single(reopened.Sessions).Title);
        reopened.Detach();
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task StatusFilterDistinguishesFailedPausedAndUnprocessedAndProgressShowsCurrentStage()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var basis = fake.Snapshot.Sessions[0];
        var data = basis.Data!;
        StoredSession Make(string key, JobState state, string? error, Dictionary<string, StageProgress> stages) =>
            basis with { Directory = Path.Combine(fixture.Root, key), Data = data with
                { Id = Guid.NewGuid(), Title = key, JobState = state, Error = error, Stages = stages } };
        fake.Snapshot = fake.Snapshot with { Sessions =
        [
            Make("failed", JobState.Paused, "Provider rejected request", new() { ["transcribe"] = new(true, StageState.Paused) }),
            Make("paused", JobState.Paused, null, new() { ["transcribe"] = new(true, StageState.Paused) }),
            Make("unprocessed", JobState.NotStarted, null, new() { ["trim"] = new(true, StageState.AwaitingUser) }),
            Make("transcribing", JobState.Running, null, new() { ["transcribe"] = new(true, StageState.Running, 3, 10) }),
            Make("assembling", JobState.Running, null, new() { ["transcribe"] = new(true, StageState.Completed, 10, 10), ["assemble"] = new(true, StageState.Running) }),
        ] };
        var model = new MainViewModel(fake);
        await model.RefreshAsync();
        var transcribing = model.Sessions.Single(row => row.Title == "transcribing");
        Assert.True(transcribing.ShowProcessingProgress);
        Assert.False(transcribing.ProgressIsIndeterminate);
        Assert.Equal(30, transcribing.ProgressPercent);
        Assert.Contains("3/10", transcribing.ProcessingLabel);
        var assembling = model.Sessions.Single(row => row.Title == "assembling");
        Assert.True(assembling.ProgressIsIndeterminate);
        Assert.Equal("Assembling transcript", assembling.ProcessingLabel);
        foreach (var (index, title) in new[] { (1, "unprocessed"), (3, "paused"), (4, "failed") })
        {
            model.StatusFilter = index;
            Assert.Equal(title, Assert.Single(model.Sessions).Title);
        }
        model.Detach();
    }

    [AvaloniaFact]
    public async Task MeetingDetailsKeepLiveChunkProgressAndFailureTextCopyable()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var basis = fake.Snapshot.Sessions[0];
        var data = basis.Data! with { JobState = JobState.Paused, Retry = new(2, 3, DateTimeOffset.UtcNow),
            Stages = new(basis.Data!.Stages) { ["trim"] = new(false, StageState.Disabled), ["transcribe"] = new(true, StageState.Paused, 1, 3) } };
        fake.Snapshot = fake.Snapshot with { Sessions = [basis with { Data = data, Diagnostic = "Fixture provider rejection; Resume after fixing settings." }] };
        var model = new MainViewModel(fake);
        string? copied = null;
        var window = new MainWindow { DataContext = model, WriteClipboard = text => { copied = text; return Task.CompletedTask; } };
        window.Show(); await model.RefreshAsync(); model.SelectedSession = model.Sessions[0];
        Assert.Equal("Paused", model.SelectedSession.DisplayStatus);
        Click(window, "MeetingDetails");
        var details = Assert.Single(window.OwnedWindows);
        var text = details.GetLogicalDescendants().OfType<TextBox>().Distinct().Single(box => box.Name == "MeetingDetailsText");
        Assert.True(text.IsReadOnly); Assert.True(text.AcceptsReturn);
        Assert.Contains("1/3 chunks", text.Text); Assert.Contains("Fixture provider rejection", text.Text);
        fake.Snapshot = fake.Snapshot with { Sessions = [basis with { Data = data with
            { Stages = new(data.Stages) { ["transcribe"] = new(true, StageState.Running, 2, 3) } } }] };
        await model.RefreshAsync(); Dispatcher.UIThread.RunJobs(); Assert.Contains("2/3 chunks", text.Text);
        details.GetLogicalDescendants().OfType<Button>().Distinct().Single(button => button.Name == "CopyMeetingDetails")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(text.Text, copied); details.Close(); Close(window, model);
    }

    [AvaloniaFact]
    public async Task DeleteRequiresConfirmationAndRemovesOnlyTheConfirmedMeetingAfterCancellation()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        model.SelectedSession = model.Sessions[0];
        Assert.False(model.CanDeleteRecording);
        await model.CancelSelectedProcessingAsync();
        Assert.True(model.CanDeleteRecording);
        var row = model.SelectedSession!;
        var list = window.FindControl<ListBox>("SessionList")!;
        var menu = list.ContextMenu!;
        menu.Open(list);
        var delete = menu.Items.OfType<MenuItem>().Single(item => item.Name == "DeleteRecording");
        Assert.True(delete.IsEnabled);
        delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var dialog = Assert.Single(window.OwnedWindows.OfType<DeleteRecordingWindow>());
        Assert.Equal($"{row.Title}\n{row.Date}", dialog.GetLogicalDescendants().OfType<TextBlock>().Single(c => c.Name == "DeleteRecordingIdentity").Text);
        dialog.GetLogicalDescendants().OfType<Button>().Single(c => c.Name == "CancelDeleteRecording").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitFor(() => !model.IsBusy);
        Assert.Equal(0, fake.Deletes); Assert.Single(model.Sessions);
        dialog = new DeleteRecordingWindow(row);
        Task<bool> confirmation = dialog.ShowDialog<bool>(window);
        dialog.GetLogicalDescendants().OfType<Button>().Single(c => c.Name == "ConfirmDeleteRecording").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await model.DeleteSelectedRecordingAsync(_ => confirmation);
        Assert.Equal(1, fake.Deletes); Assert.Empty(model.Sessions);
        Assert.Null(model.SelectedSession); Assert.False(model.CanOpen); Assert.False(model.CanDeleteRecording);
        Assert.Equal(0, fake.Starts); Assert.Equal(0, fake.Stops); Assert.Equal(0, fake.Summaries);
        Close(window, model);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteRejectsAChangedSelectionOrRecycleFailureAndKeepsTheMeeting(bool changeSelection)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture) { FailDelete = !changeSelection };
        await fake.CancelProcessingAsync(fixture.SessionDirectory);
        var model = new MainViewModel(fake);
        await model.RefreshAsync(); model.SelectedSession = model.Sessions[0];
        var answer = new TaskCompletionSource<bool>();
        Task pending = model.DeleteSelectedRecordingAsync(_ => answer.Task);
        Assert.True(model.IsBusy); Assert.False(model.CanRecord);
        if (changeSelection) fake.Snapshot = fake.Snapshot with { Sessions = [fake.Snapshot.Sessions[0] with { Directory = Path.Combine(fixture.Root, "renamed") }] };
        answer.SetResult(true); await pending;
        Assert.True(model.HasError); Assert.Single(model.Sessions);
        Assert.Equal(changeSelection ? 0 : 1, fake.Deletes);
        Assert.DoesNotContain("private-secret", model.ErrorText);
        Assert.True(model.CanRecord); model.Detach();
    }

    [AvaloniaTheory]
    [InlineData(RecordingState.Failed)]
    [InlineData(RecordingState.Interrupted)]
    public async Task FailedAndInterruptedDeletionKeepsConfirmationAndCancel(RecordingState state)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var saved = fake.Snapshot.Sessions[0];
        fake.Snapshot = fake.Snapshot with { Sessions = [saved with { Data = saved.Data! with { RecordingState = state, JobState = JobState.Paused } }] };
        var model = new MainViewModel(fake); await model.RefreshAsync(); model.SelectedSession = model.Sessions[0];
        Assert.True(model.CanDeleteRecording);
        await model.DeleteSelectedRecordingAsync(_ => Task.FromResult(false));
        Assert.Equal(0, fake.Deletes); Assert.Single(model.Sessions);
        fake.Snapshot = fake.Snapshot with { Capture = fake.Snapshot.Capture with { IsActive = true } };
        await model.RefreshAsync(); Assert.False(model.CanDeleteRecording);
        fake.Snapshot = fake.Snapshot with { Capture = fake.Snapshot.Capture with { IsActive = false }, Preparing = true, PreparationDirectory = fixture.SessionDirectory };
        await model.RefreshAsync(); Assert.False(model.CanDeleteRecording);
        fake.Snapshot = fake.Snapshot with { Preparing = false };
        await model.RefreshAsync(); Assert.True(model.CanDeleteRecording);
        int confirmations = 0;
        await model.DeleteSelectedRecordingAsync(row => { confirmations++; Assert.Equal(saved.Data!.Id, row.Id); return Task.FromResult(true); });
        Assert.Equal(1, confirmations); Assert.Equal(1, fake.Deletes); Assert.Empty(model.Sessions);
        model.Detach();
    }

    [AvaloniaFact]
    public async Task DeleteIsUnavailableDuringCapturePreparationAndExit()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        await fake.CancelProcessingAsync(fixture.SessionDirectory);
        var model = new MainViewModel(fake);
        await model.RefreshAsync(); model.SelectedSession = model.Sessions[0];
        fake.Snapshot = fake.Snapshot with { Preparing = true, PreparationDirectory = fixture.SessionDirectory };
        await model.RefreshAsync(); Assert.False(model.CanDeleteRecording);
        fake.Snapshot = fake.Snapshot with { Preparing = false, Capture = fake.Snapshot.Capture with { IsActive = true } };
        await model.RefreshAsync(); Assert.False(model.CanDeleteRecording);
        await model.DeleteSelectedRecordingAsync(_ => throw new Exception("Must not confirm an active recording"));
        Assert.Equal(0, fake.Deletes);
        Assert.True(await model.ShutdownAsync()); Assert.False(model.CanDeleteRecording); model.Detach();
    }

    [AvaloniaFact]
    public async Task FinalizedMetadataFailureStillNotifiesInterruptionThroughActualController()
    {
        using var fixture = new Fixture();
        using var capture = new CaptureCoordinator(() => new(new CaptureSource(), new CaptureSource()));
        capture.Finished += _ => throw new IOException("Fixture session.json failure");
        using var http = new HttpClient(new NoRequests());
        var controller = new DesktopController(ConfigurationLoader.Load(fixture.ConfigPath), capture, http);
        var notices = new List<OperationNotice>();
        var model = new MainViewModel(controller, notices.Add);
        try
        {
            await model.RefreshAsync(); await model.ToggleFromHotkeyAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Recording started", Assert.Single(notices).Message);
            await model.ToggleFromHotkeyAsync(); Dispatcher.UIThread.RunJobs();
            Assert.False(capture.Status.IsActive); Assert.NotNull(capture.Status.Error);
            Assert.Equal(2, notices.Count);
            Assert.Equal("Recording interrupted", notices[1].Message);
            Assert.Equal(NoticeKind.Error, notices[1].Kind);
            Assert.DoesNotContain("session.json", notices[1].Message);
        }
        finally { await controller.ShutdownAsync(); model.Detach(); }
    }

    [AvaloniaFact]
    public async Task HotkeySharesTogglePathAndWaitsForSuccessfulStartAndStopWhileHidden()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture) { StartCompletion = new(), StopCompletion = new() };
        var notices = new List<OperationNotice>();
        var model = new MainViewModel(fake, notices.Add);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync(); window.Hide();
        Task start = model.ToggleFromHotkeyAsync();
        await model.ToggleFromHotkeyAsync(); await model.ToggleAsync();
        Assert.Equal(1, fake.Starts); Assert.Equal(0, fake.Stops);
        Dispatcher.UIThread.RunJobs(); Assert.Empty(notices);
        fake.StartCompletion.SetResult(); await start;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Recording started", Assert.Single(notices).Message);
        Assert.False(window.IsVisible);
        Task stop = model.ToggleFromHotkeyAsync();
        await model.ToggleFromHotkeyAsync(); await model.ToggleAsync();
        Dispatcher.UIThread.RunJobs(); Assert.Single(notices);
        fake.StopCompletion.SetResult(); await stop;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Recording stopped", notices[1].Message);
        Assert.Equal(1, fake.Stops); Assert.True(model.IsNaming);
        Assert.False(window.IsVisible);
        await model.ToggleFromHotkeyAsync(); Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, fake.Starts); Assert.Equal(1, fake.Stops);
        Assert.Equal("Name / Trim needed in MeetTape", notices[2].Message);
        Assert.Contains("Finish Name / Trim", model.InfoText);
        fake.StartCompletion = null;
        await model.StartNextRecordingAsync(); Dispatcher.UIThread.RunJobs();
        Assert.Equal("Recording started", notices[3].Message);
        Assert.Equal(2, fake.Starts); Assert.Equal(1, fake.Prepares);
        Assert.False(window.IsVisible);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task RecordingNoticesIgnoreDuplicateEventsAndFailedStartAndRedactCaptureFailure()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture) { FailStart = true };
        var notices = new List<OperationNotice>();
        var model = new MainViewModel(fake, notices.Add);
        await model.RefreshAsync(); await model.ToggleFromHotkeyAsync();
        fake.ReportCapture(fake.Snapshot.Capture with { Error = "PRIVATE failed start" });
        Dispatcher.UIThread.RunJobs(); Assert.Empty(notices); Assert.True(model.HasError);
        fake.FailStart = false; await model.ToggleAsync();
        fake.ReportCapture(fake.Snapshot.Capture);
        fake.ReportCapture(fake.Snapshot.Capture with { IsActive = false, Error = "PRIVATE device failure" });
        fake.ReportCapture(fake.Snapshot.Capture with { IsActive = false, Error = "PRIVATE device failure" });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { "Recording started", "Recording interrupted" }, notices.Select(n => n.Message));
        Assert.Equal(NoticeKind.Error, notices[1].Kind);
        Assert.All(notices, n => { Assert.Null(n.SessionId); Assert.DoesNotContain("PRIVATE", n.Message); });
        model.Detach(); fake.ReportCapture(fake.Snapshot.Capture);
        Dispatcher.UIThread.RunJobs(); Assert.Equal(2, notices.Count);
    }

    [AvaloniaFact]
    public async Task DisconnectedTrackIsVisiblyUnavailableWhileRecordingAndNotifiesOnRecovery()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var notices = new List<OperationNotice>();
        var model = new MainViewModel(fake, notices.Add);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();

        var started = fake.Snapshot.Capture with { IsActive = true,
            ThemDevice = new("old", "Headphones", CaptureChannel.Them, true) };
        fake.Snapshot = fake.Snapshot with { Capture = started };
        fake.ReportCapture(started);
        Dispatcher.UIThread.RunJobs();
        var unavailable = started with { ThemUnavailable = "Them audio device unavailable. Missing audio is recorded as silence." };
        fake.Snapshot = fake.Snapshot with { Capture = unavailable };
        fake.ReportCapture(unavailable);
        fake.ReportCapture(unavailable);
        Dispatcher.UIThread.RunJobs();
        await model.RefreshAsync();
        Assert.Equal("Them: playback unavailable", model.ThemCaptureLabel);
        Assert.True(window.FindControl<TextBlock>("CaptureDeviceWarning")!.IsVisible);
        Assert.Contains("silence", model.CaptureWarning);
        Assert.True(model.IsRecording);
        Assert.Equal(2, notices.Count);
        Assert.Equal(NoticeKind.Warning, notices[1].Kind);
        Assert.Contains("Them playback unavailable", notices[1].Message);

        var restored = started with { ThemDevice = new("new", "Speakers", CaptureChannel.Them, true) };
        fake.Snapshot = fake.Snapshot with { Capture = restored };
        fake.ReportCapture(restored);
        Dispatcher.UIThread.RunJobs();
        await model.RefreshAsync();
        Assert.False(model.HasCaptureWarning);
        Assert.Equal("Them: system playback", model.ThemCaptureLabel);
        Assert.Equal("Them playback switched to Speakers.", notices[2].Message);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task SeamlessDeviceSwitchNotifiesOnceWithoutChangingRecordingStatus()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var notices = new List<OperationNotice>();
        var model = new MainViewModel(fake, notices.Add);
        await model.RefreshAsync();
        var started = fake.Snapshot.Capture with { IsActive = true,
            MeDevice = new("mic-a", "Mic", CaptureChannel.Me, true),
            ThemDevice = new("out-a", "Headphones", CaptureChannel.Them, true) };
        fake.ReportCapture(started);
        var switched = started with { ThemDevice = new("out-b", "Speakers", CaptureChannel.Them, true) };
        fake.ReportCapture(switched);
        fake.ReportCapture(switched);
        fake.ReportCapture(switched with { IsActive = false });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { "Recording started", "Them playback switched to Speakers.", "Recording stopped" },
            notices.Select(n => n.Message));
        Assert.All(notices, notice => Assert.Equal(NoticeKind.Information, notice.Kind));
        model.Detach();
    }

    [AvaloniaFact]
    public async Task SavedSessionDetailsKeepDeviceInterruptionWithoutChangingCompletedStatusAfterRestart()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var old = fake.Snapshot.Sessions[0];
        var completed = old.Data! with
        {
            JobState = JobState.Completed,
            ThemTiming = new(Discontinuities: 1,
                LastIssue: "Audio endpoint interrupted: Them changed or disconnected; part of this track may contain silence."),
            Stages = new()
            {
                ["trim"] = new(true, StageState.Completed),
                ["transcribe"] = new(true, StageState.Completed),
                ["summary"] = new(true, StageState.AwaitingRequest)
            }
        };
        fake.Snapshot = fake.Snapshot with { Sessions = [old with { Data = completed }] };
        var model = new MainViewModel(fake);
        await model.RefreshAsync();
        var row = Assert.Single(model.Sessions);
        Assert.True(row.HasAudioInterruption);
        Assert.Equal("Completed", row.DisplayStatus);
        Assert.Contains("Them changed or disconnected", row.Details);
        model.Detach();
    }

    [AvaloniaFact]
    public async Task ReminderStartOnlyReportsRealSuccessAndNeverStopsActiveRecording()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture) { FailStart = true };
        var model = new MainViewModel(fake);
        await model.RefreshAsync();

        Assert.False(await model.StartOnlyAsync());
        Assert.True(model.HasError);
        Assert.Equal(0, fake.Starts);
        fake.FailStart = false;
        Assert.True(await model.StartOnlyAsync());
        Assert.Equal(1, fake.Starts);
        Assert.True(model.IsRecording);
        Assert.False(await model.StartOnlyAsync());
        Assert.Equal(1, fake.Starts);
        Assert.Equal(0, fake.Stops);
        model.Detach();
    }

    [AvaloniaFact]
    public async Task NotificationFailureCannotBlockRecordingAndHotkeyCannotStartDuringExit()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake, _ => throw new IOException("PRIVATE notifier error"));
        await model.RefreshAsync(); await model.ToggleFromHotkeyAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.True(model.IsRecording); Assert.False(model.HasError);
        Assert.Contains("notification unavailable", model.InfoText);
        Assert.DoesNotContain("PRIVATE", model.InfoText);
        fake.ShutdownCompletion = new();
        Task<bool> exit = model.ShutdownAsync();
        await model.ToggleFromHotkeyAsync(); Assert.Equal(1, fake.Starts); Assert.Equal(0, fake.Stops);
        fake.ShutdownCompletion.SetResult(); Assert.True(await exit);
        await model.ToggleFromHotkeyAsync(); Assert.Equal(1, fake.Starts);
        model.Detach();
    }

    [AvaloniaFact]
    public async Task RestoredAwaitingTitleBlocksHotkeyAndShowsSafeNotice()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        fake.Snapshot = fake.Snapshot with { AwaitingTitleDirectory = fixture.SessionDirectory };
        var notices = new List<OperationNotice>();
        var model = new MainViewModel(fake, notices.Add);
        await model.RefreshAsync(); await model.ToggleFromHotkeyAsync();
        Assert.Equal(0, fake.Starts);
        Assert.Equal(NoticeKind.Warning, Assert.Single(notices).Kind);
        model.Detach();
    }

    [AvaloniaFact]
    public async Task CancelAfterStopSkipsNamingAndTrimAndAllowsNextRecording()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton");
        Click(window, "RecordButton");
        Assert.True(model.IsNaming);
        Assert.True(window.FindControl<Button>("CancelNamedRecording")!.IsEnabled);
        Click(window, "CancelNamedRecording");
        await WaitFor(() => model.CanRecord);
        Assert.False(model.IsNaming);
        Assert.Equal(1, fake.Cancels);
        Assert.Equal(0, fake.Prepares);
        Assert.Equal("Canceled", Assert.Single(model.Sessions).Status);
        Assert.Equal("Processing canceled: 1", model.ProcessingText);
        model.SelectedSession = model.Sessions[0];
        Assert.True(model.CanPrepare);
        Assert.False(model.CanResume);
        Assert.False(window.FindControl<MenuItem>("CancelSessionProcessing")!.IsVisible);
        Click(window, "RecordButton");
        Assert.Equal(2, fake.Starts);
        Close(window, model);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelSelectedProcessingKeepsOtherCaptureAndExposesExplicitResume(bool recording)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        var data = session.Data! with { JobState = JobState.Running, Stages = new(session.Data!.Stages)
            { ["trim"] = new(true, StageState.Completed), ["transcribe"] = new(true, StageState.Running) } };
        fake.Snapshot = fake.Snapshot with { Sessions = [session with { Data = data }],
            Capture = fake.Snapshot.Capture with { IsActive = recording, RecordingDirectory = Path.Combine(fixture.Root, "other-recording") } };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        model.SelectedSession = model.Sessions[0];
        Assert.True(model.CanCancelProcessing);
        Click(window, "CancelSessionProcessing");
        await WaitFor(() => fake.Cancels == 1 && !model.IsBusy);
        Assert.Equal(recording, model.IsRecording);
        Assert.Equal("Canceled", model.SelectedSession!.Status);
        Assert.Equal(!recording, model.CanResume);
        Assert.Contains("canceled", model.ProcessingText);
        Assert.False(model.HasProcessingErrors);
        Assert.Equal(0, fake.Stops); Assert.Equal(0, fake.Summaries);
        await model.CancelSelectedProcessingAsync();
        Assert.Equal(1, fake.Cancels);
        Close(window, model);
    }

    [AvaloniaTheory]
    [InlineData("transcription.md")]
    [InlineData("summary.md")]
    public async Task CopyMarkdownReadsExactTextOnlyAfterAnExplicitActionAndPreservesFiles(string name)
    {
        using var fixture = new Fixture();
        const string markdown = "# PRIVATE fixture 🌍\r\n\r\n- **Decision**: keep Markdown unchanged.\n";
        string path = Path.Combine(fixture.SessionDirectory, name);
        File.WriteAllText(path, markdown);
        File.WriteAllText(Path.Combine(fixture.SessionDirectory, "session.json"), "Fixture metadata unchanged");
        File.WriteAllBytes(Path.Combine(fixture.SessionDirectory, "me.mp3"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(fixture.SessionDirectory, "them.mp3"), [4, 5, 6]);
        var originals = Directory.GetFiles(fixture.SessionDirectory).ToDictionary(p => p, File.ReadAllBytes);
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var copied = new List<string>();
        var window = new MainWindow { DataContext = model, WriteClipboard = text => { copied.Add(text); return Task.CompletedTask; } };
        await model.RefreshAsync();
        model.SelectedSession = model.Sessions[0];
        Assert.True(model.CanCopyDocument);
        Assert.Empty(copied);
        Assert.DoesNotContain("PRIVATE", model.InfoText);
        await window.CopyDocumentAsync(name);
        Assert.Equal(markdown, Assert.Single(copied));
        foreach (var (file, bytes) in originals) Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal(originals.Count, Directory.GetFiles(fixture.SessionDirectory).Length);
        Assert.DoesNotContain("PRIVATE", model.SelectedMeetingDetails);
        Assert.Equal(0, fake.Starts); Assert.Equal(0, fake.Resumes); Assert.Equal(0, fake.Summaries);
        Close(window, model);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingMarkdownAndClipboardFailureStaySafeWithoutLeakingContents(bool missing)
    {
        using var fixture = new Fixture();
        string path = Path.Combine(fixture.SessionDirectory, "transcription.md");
        const string markdown = "PRIVATE fixture transcript";
        File.WriteAllText(path, markdown);
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        int writes = 0;
        var window = new MainWindow { DataContext = model, WriteClipboard = _ =>
        {
            writes++;
            throw new InvalidOperationException("PRIVATE clipboard failure diagnostic");
        } };
        await model.RefreshAsync(); model.SelectedSession = model.Sessions[0];
        if (missing) File.Delete(path);
        await window.CopyDocumentAsync("transcription.md");
        Assert.True(model.HasError);
        Assert.DoesNotContain("PRIVATE", model.ErrorText);
        Assert.Equal(missing ? 0 : 1, writes);
        if (missing) Assert.False(model.CanOpenTranscript); else Assert.Equal(markdown, File.ReadAllText(path));
        model.SelectedSession = null;
        await window.CopyDocumentAsync("transcription.md");
        Assert.Equal(missing ? 0 : 1, writes);
        Assert.Equal(0, fake.Starts); Assert.Equal(0, fake.Summaries);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task CopyMenuEnablesExistingDocumentsAndCopiesThroughActualMenuItem()
    {
        using var fixture = new Fixture();
        var model = new MainViewModel(new FakeController(fixture));
        var copied = new List<string>();
        var window = new MainWindow { DataContext = model, WriteClipboard = text => { copied.Add(text); return Task.CompletedTask; } };
        window.Show(); await model.RefreshAsync();
        window.FindControl<ListBox>("SessionList")!.SelectedIndex = 0;
        var copy = window.FindControl<MenuItem>("FilesMenu")!;
        Assert.True(copy.IsEnabled);
        File.WriteAllText(Path.Combine(fixture.SessionDirectory, "transcription.md"), "# PRIVATE fixture transcript");
        await model.RefreshAsync();
        Assert.True(copy.IsEnabled);
        var items = copy.Items.OfType<MenuItem>().ToArray();
        Assert.True(items[2].IsEnabled);
        Assert.True(items[2].IsVisible);
        Assert.False(items[3].IsVisible);
        Assert.Empty(copied);
        items[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await WaitFor(() => copied.Count == 1);
        Assert.Equal("# PRIVATE fixture transcript", copied[0]);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task LibraryFilterChipsRemoveOnlyTheChosenFilterAndUpdateCount()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var row = Assert.Single(fake.Snapshot.Sessions);
        SessionStore.Save(row.Directory, row.Data!);
        MeetingLibraryMetadata.SaveTags(row.Directory, row.Data!.Id, ["Work"]);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            await model.RefreshAsync();
            var headings = window.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).ToArray();
            Assert.Contains("CAPTURE STATUS", headings);
            Assert.DoesNotContain("YOUR WORKSPACE", headings);
            Assert.DoesNotContain("Meetings, under control.", headings);
            Assert.DoesNotContain(headings, text => text?.Contains("REVISIT", StringComparison.Ordinal) == true);
            model.ToggleTagFilter("Work");
            model.StatusFilter = 5; // Completed
            Assert.Equal(new[] { "Completed ×", "Work ×" }, model.LibraryFilterChips.Select(chip => chip.Label));
            Assert.Equal("0 of 1 meetings", model.LibraryCountLabel);
            Button FindChip(string name)
            {
                window.UpdateLayout();
                return window.GetVisualDescendants().OfType<Button>().Single(button =>
                    button.DataContext is LibraryFilterChip chip && chip.Name == name);
            }

            FindChip("Completed").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("Work ×", Assert.Single(model.LibraryFilterChips).Label);
            Assert.Equal("1 of 1 meetings", model.LibraryCountLabel);
            FindChip("Work").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(model.LibraryFilterChips);
            Assert.Equal("1", model.LibraryCountLabel);
        }
        finally { Close(window, model); }
    }

    [AvaloniaFact]
    public async Task SearchUsesTitlesAndDisplayedDatesAndClearsMissingSelectionWithoutReadingDocuments()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        var first = session with { Data = session.Data! with { Title = "Roadmap review", StartedAtUtc = DateTimeOffset.UtcNow } };
        var second = session with { Directory = Path.Combine(fixture.Root, "second"), Data = session.Data! with
            { Id = Guid.NewGuid(), Title = "Standup", StartedAtUtc = first.Data!.StartedAtUtc.AddHours(-1) } };
        var unnamed = session with { Directory = Path.Combine(fixture.Root, "unnamed"), Data = session.Data! with
            { Id = Guid.NewGuid(), Title = null, StartedAtUtc = first.Data!.StartedAtUtc.AddDays(-1) } };
        fake.Snapshot = fake.Snapshot with { Sessions = [unnamed, first, second] };
        var model = new MainViewModel(fake);
        await model.RefreshAsync();
        Assert.Equal(new[] { first.Data!.Id, second.Data!.Id, unnamed.Data!.Id }, model.Sessions.Select(s => s.Id!.Value));
        model.SelectedSession = model.Sessions[0];
        model.SearchText = "  STAND  ";
        Assert.Equal(second.Data!.Id, Assert.Single(model.Sessions).Id);
        Assert.Null(model.SelectedSession);
        Assert.False(model.CanOpen); Assert.False(model.CanPrepare); Assert.False(model.CanResume);
        await model.ResumeAsync(); Assert.Equal(0, fake.Resumes);
        model.SearchText = "UNNAMED";
        Assert.Equal(unnamed.Data!.Id, Assert.Single(model.Sessions).Id);
        model.SearchText = "";
        string displayedDate = model.Sessions[1].Date;
        model.SearchText = displayedDate;
        Assert.Equal(second.Data!.Id, Assert.Single(model.Sessions).Id);
        model.SearchText = "";
        model.SelectedSession = model.Sessions[1];
        fake.Snapshot = fake.Snapshot with { Sessions = [first, unnamed] };
        await model.RefreshAsync();
        Assert.Null(model.SelectedSession);
        Assert.False(model.CanOpen); Assert.False(model.CanSummary);
        var newest = first with { Directory = Path.Combine(fixture.Root, "new"), Data = first.Data! with
            { Id = Guid.NewGuid(), Title = "New meeting", StartedAtUtc = first.Data!.StartedAtUtc.AddMinutes(1) } };
        fake.Snapshot = fake.Snapshot with { Sessions = [first, newest, unnamed] };
        await model.RefreshAsync();
        Assert.Equal(newest.Data!.Id, model.Sessions[0].Id);
        model.SearchText = "New meeting";
        fake.Snapshot = fake.Snapshot with { Sessions = [first, unnamed] };
        await model.RefreshAsync();
        Assert.Empty(model.Sessions);
        Assert.Equal(0, fake.Starts); Assert.Equal(0, fake.Summaries);
        model.Detach();
    }

    [AvaloniaFact]
    public async Task OtherMeetingProgressRefreshKeepsSelectedRowAndScrollPositionWithoutCollectionReset()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var basis = fake.Snapshot.Sessions[0];
        var meetings = Enumerable.Range(0, 40).Select(i => basis with
        {
            Directory = Path.Combine(fixture.Root, "meeting-" + i),
            Data = Published(basis.Data!) with { Id = Guid.NewGuid(), Title = "Meeting " + i,
                StartedAtUtc = basis.Data!.StartedAtUtc.AddMinutes(-i) }
        }).ToArray();
        fake.Snapshot = fake.Snapshot with { Sessions = meetings };
        var model = new MainViewModel(fake);
        var changes = new List<NotifyCollectionChangedAction>();
        model.Sessions.CollectionChanged += (_, e) => changes.Add(e.Action);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        var list = window.FindControl<ListBox>("SessionList")!;
        list.SelectedIndex = 20;
        list.ScrollIntoView(20); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        var viewer = list.GetVisualDescendants().OfType<ScrollViewer>().Single();
        Assert.True(viewer.Offset.Y > 0);
        var offset = viewer.Offset;
        var selected = model.SelectedSession;
        var unchanged = model.Sessions[21];
        changes.Clear();
        var data = meetings[0].Data!;
        meetings[0] = meetings[0] with { Data = data with { JobState = JobState.Running,
            Stages = new(data.Stages) { ["transcribe"] = new(true, StageState.Running, 3, 8) } } };
        fake.Snapshot = fake.Snapshot with { Sessions = meetings };
        await model.RefreshAsync(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        Assert.Same(selected, model.SelectedSession);
        Assert.Same(selected, list.SelectedItem);
        Assert.Same(unchanged, model.Sessions[21]);
        Assert.Equal(offset, viewer.Offset);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Replace }, changes);
        Assert.Equal("Chunks: 3/8", model.Sessions[0].Progress);
        Assert.True(model.CanOpen);
        window.FindControl<TextBox>("MeetingSearch")!.Text = "Meeting 20";
        var match = Assert.Single(model.Sessions);
        Assert.Equal(selected!.Id, match.Id);
        Assert.Same(match, model.SelectedSession);
        Assert.Same(match, list.SelectedItem);
        Assert.Equal("Title: Meeting 20", match.SearchMatch);
        window.FindControl<TextBox>("MeetingSearch")!.Text = "not present";
        Assert.Empty(model.Sessions);
        Assert.Null(list.SelectedItem); Assert.False(model.CanOpen);
        window.FindControl<TextBox>("MeetingSearch")!.Text = "";
        Assert.Equal(40, model.Sessions.Count);
        Close(window, model);
    }

    [AvaloniaTheory]
    [InlineData("empty", "No active jobs")]
    [InlineData("queued", "Processing queued")]
    [InlineData("running", "Processing: 3/8 chunks")]
    [InlineData("completed", "Processing complete")]
    [InlineData("paused", "Processing paused: open MeetTape")]
    [InlineData("retry", "Processing: retry scheduled")]
    [InlineData("multiple", "Processing: 2 jobs")]
    [InlineData("recording", "Processing deferred during recording")]
    [InlineData("recording-paused", "Processing deferred; jobs paused")]
    [InlineData("trim", "Waiting for trim choice")]
    [InlineData("naming", "Processing deferred: finish naming")]
    [InlineData("preparing", "Preparing audio")]
    [InlineData("summary", "Processing: Summary")]
    public async Task TraySummarizesExistingSnapshotsWithoutPrivateContent(string state, string expected)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        var data = Published(session.Data!) with { Title = "PRIVATE meeting contents", JobState = JobState.NotStarted,
            Stages = new(Published(session.Data!).Stages) { ["transcribe"] = new(true, StageState.Pending) } };
        if (state is "running" or "retry") data = data with { JobState = state == "retry" ? JobState.NotStarted : JobState.Running,
            Stages = new(data.Stages) { ["transcribe"] = new(true, StageState.Running, 3, 8) },
            Retry = state == "retry" ? new(3, 2, DateTimeOffset.UtcNow.AddMinutes(1)) : null };
        if (state == "completed") data = Published(data);
        if (state is "paused" or "recording-paused") data = data with { JobState = JobState.Paused,
            Stages = new(data.Stages) { ["transcribe"] = new(true, StageState.Paused) } };
        if (state is "trim" or "preparing" or "naming") data = session.Data!;
        if (state == "summary") data = Published(data) with { JobState = JobState.Running,
            Stages = new(Published(data).Stages) { ["summary"] = new(true, StageState.Running) } };
        var first = session with { Data = data };
        fake.Snapshot = fake.Snapshot with
        {
            Sessions = state == "empty" ? [] : state == "multiple" ?
                [first, first with { Directory = Path.Combine(fixture.Root, "second"), Data = data with { Id = Guid.NewGuid() } }] : [first],
            Capture = new(state.StartsWith("recording"), TimeSpan.FromSeconds(9), 0, 0, null),
            AwaitingTitleDirectory = state == "naming" ? fixture.SessionDirectory : null,
            Preparing = state == "preparing"
        };
        var model = new MainViewModel(fake);
        await model.RefreshAsync();
        Assert.Equal(expected, model.ProcessingText);
        Assert.StartsWith("MeetTape — " + model.CaptureText, model.TrayText);
        Assert.DoesNotContain("PRIVATE", model.TrayText);
        Assert.DoesNotContain(data.Processing.Transcription.ApiKeyEnvironmentVariable, model.TrayText);
        Assert.True(model.TrayText.Length <= 127);
        Assert.Equal(0, fake.Starts); Assert.Equal(0, fake.Resumes); Assert.Equal(0, fake.Summaries);
        model.Detach();
    }

    [AvaloniaFact]
    public async Task TrayClearsRecoveredJobFailuresAndKeepsUnpersistedFailuresVisible()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        var model = new MainViewModel(fake);
        await model.RefreshAsync();
        fake.Report(new(NoticeKind.Error, "Fixture storage failure: metadata could not be saved.", session.Data!.Id));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Processing paused: open MeetTape", model.ProcessingText);
        Assert.Contains("Error: open MeetTape", model.TrayText);
        fake.Report(new(NoticeKind.Information, "Job resumed with current settings.", session.Data!.Id));
        Dispatcher.UIThread.RunJobs();
        Assert.False(model.HasProcessingErrors);
        fake.Report(new(NoticeKind.Error, "Fixture provider failure.", session.Data!.Id));
        Dispatcher.UIThread.RunJobs();
        fake.Snapshot = fake.Snapshot with { Sessions = [session with { Data = Published(session.Data!) }] };
        await model.RefreshAsync();
        Assert.Equal("Processing complete", model.ProcessingText);
        Assert.DoesNotContain("Error", model.TrayText);
        model.Detach();
    }

    [AvaloniaFact]
    public async Task AudioLevelBarsUpdateIndependentlyAndResetAcrossStopAndQuickStart()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        var levels = window.FindControl<Grid>("AudioLevels")!;
        var me = window.FindControl<ProgressBar>("MeLevel")!;
        var them = window.FindControl<ProgressBar>("ThemLevel")!;
        Assert.False(levels.IsVisible);
        Click(window, "RecordButton");
        model.RefreshCapture(fake.Snapshot.Capture with { MeLevel = 0.8, ThemLevel = 0.2 });
        Assert.True(levels.IsVisible);
        Assert.Equal(80d, me.Value);
        Assert.Equal(20d, them.Value);
        model.RefreshCapture(fake.Snapshot.Capture with { MeLevel = 0, ThemLevel = 0.4 });
        Assert.Equal(0d, me.Value);
        Assert.Equal(40d, them.Value);
        Assert.False(model.HasError);
        Assert.DoesNotContain("Warning", model.TrayText);
        Click(window, "RecordButton");
        Assert.False(levels.IsVisible);
        Assert.Equal(0d, me.Value);
        Assert.Equal(0d, them.Value);
        Click(window, "StartNextRecording");
        Assert.True(levels.IsVisible);
        Assert.Equal(0d, me.Value);
        Assert.Equal(0d, them.Value);
        Assert.Equal(2, fake.Starts);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task MuteMeButtonShowsStateAndDoesNotStopRecordingOrMuteThem()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        var mute = window.FindControl<Button>("MuteMeButton")!;
        Assert.False(mute.IsVisible);
        Assert.False(mute.IsEnabled);

        Click(window, "RecordButton");
        Assert.True(mute.IsVisible);
        Assert.True(mute.IsEnabled);
        Assert.Equal("Mute Me", mute.Content);
        Click(window, "MuteMeButton");
        Assert.True(model.IsMeMuted);
        Assert.Equal("Unmute Me", mute.Content);
        Assert.Equal("Me: microphone muted", model.MeCaptureLabel);
        Assert.True(model.IsRecording);
        Assert.Null(fake.Snapshot.Capture.ThemUnavailable);
        Assert.Equal(0, fake.Stops);

        Click(window, "MuteMeButton");
        Assert.False(model.IsMeMuted);
        Click(window, "RecordButton");
        Assert.False(mute.IsVisible);
        Click(window, "StartNextRecording");
        Assert.True(mute.IsVisible);
        Assert.Equal("Mute Me", mute.Content);
        Assert.False(model.IsMeMuted);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task RecordingCardHidesCaptureTimingDiagnosticsWithoutSuppressingRecordingStatus()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        var data = session.Data! with { Capture = session.Data!.Capture with
        { MeDevice = new("mic", "Fixture microphone with a long device name", CaptureChannel.Me, true) } };
        fake.Snapshot = fake.Snapshot with
        {
            Sessions = [session with { Data = data }],
            Capture = new(true, TimeSpan.FromSeconds(9), 100, 100, null)
            {
                RecordingDirectory = fixture.SessionDirectory, ClockAdjustments = 2270,
                ThemTiming = new(2270, 2270, 0, 480, "Fixture QPC timing diagnostic")
            }
        };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Assert.Equal("Recording", window.FindControl<TextBlock>("CaptureStatus")!.Text);
        Assert.Equal("00:00:09", window.FindControl<TextBlock>("RecordingTimer")!.Text);
        Assert.Null(window.FindControl<Expander>("DiagnosticsExpander"));
        Assert.Null(window.FindControl<TextBox>("DiagnosticDetails"));
        Assert.Null(window.FindControl<Button>("CopyDiagnostics"));
        Assert.False(window.FindControl<TextBlock>("ErrorMessage")!.IsVisible);
        Assert.DoesNotContain("Warning", model.TrayText);
        Assert.DoesNotContain("Fixture QPC timing diagnostic",
            string.Join(" ", window.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text)));
        Assert.True(window.FindControl<Button>("RecordButton")!.IsEnabled);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task CaptureFailureShowsFullRecoveryMessageWithoutRecordingDetails()
    {
        using var fixture = new Fixture();
        var model = new MainViewModel(new FakeController(fixture));
        const string original = "Cannot start capture. Check microphone permissions and reconnect the selected device.";
        model.SetError(original);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Assert.Equal(original, window.FindControl<TextBlock>("ErrorMessage")!.Text);
        Assert.True(window.FindControl<TextBlock>("ErrorMessage")!.IsVisible);
        Assert.Null(window.FindControl<Expander>("DiagnosticsExpander"));
        Assert.Contains("Error: open MeetTape", model.TrayText);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task BackgroundIssuesAndPreparationFailuresStayVisibleWithoutRecordingDetails()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton");
        fake.Report(new(NoticeKind.Error, "Previous meeting: processing paused; saved chunks retained.", Guid.NewGuid()));
        fake.Report(new(NoticeKind.Information, "Job progress fixture diagnostic", Guid.NewGuid()));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(model.ErrorText);
        Assert.True(model.HasProcessingErrors);
        Assert.True(model.IsRecording);
        Assert.True(window.FindControl<TextBlock>("ProcessingIssues")!.IsVisible);
        Assert.Contains("Background processing reported an error", window.FindControl<TextBlock>("ProcessingIssues")!.Text);
        Assert.DoesNotContain("Job progress fixture", model.InfoText);
        fake.Report(new(NoticeKind.Warning, "Audio preparation paused; check FFmpeg and resume."));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Audio preparation paused; check FFmpeg and resume.",
            window.FindControl<TextBlock>("ErrorMessage")!.Text);
        Assert.Contains("Error: open MeetTape", model.TrayText);
        Assert.Null(window.FindControl<Expander>("DiagnosticsExpander"));
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task StartStopNamingAndTrimUseFakeServicesThroughActualControls()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show();
        await model.RefreshAsync();
        Click(window, "RecordButton");
        Assert.Equal(1, fake.Starts);
        Assert.Contains("Recording", window.FindControl<TextBlock>("CaptureStatus")!.Text);
        Click(window, "RecordButton");
        Assert.Equal(1, fake.Stops);
        Assert.True(model.IsNaming);
        window.FindControl<TextBox>("MeetingTitle")!.Text = "Planning meeting";
        Click(window, "ContinuePreparation");
        Assert.Equal("Planning meeting", fake.Title);
        Assert.True(model.ShowTrim);
        Assert.Equal("00:00:02", window.FindControl<TextBox>("TrimStart")!.Text);
        Assert.Equal("00:00:28", window.FindControl<TextBox>("TrimEnd")!.Text);
        Assert.Equal("Duration: 00:00:30", model.TrimDurationText);
        Assert.Null(window.FindControl<Button>("ManualTrim"));
        window.Width = 700; window.Height = 560;
        Dispatcher.UIThread.RunJobs();
        using (var frame = window.CaptureRenderedFrame())
        {
            Assert.NotNull(frame);
            string output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../dist/screenshots"));
            Directory.CreateDirectory(output);
            frame.Save(Path.Combine(output, "trim-ux-minimum.png"), PngBitmapEncoderOptions.Default);
        }
        window.FindControl<Slider>("TrimStartSlider")!.Value = 3;
        Assert.Equal("00:00:03", window.FindControl<TextBox>("TrimStart")!.Text);
        window.FindControl<TextBox>("TrimEnd")!.Text = "00:00:25";
        Assert.Equal(25, window.FindControl<Slider>("TrimEndSlider")!.Value);
        await model.RefreshAsync();
        Assert.Equal("00:00:03", window.FindControl<TextBox>("TrimStart")!.Text);
        Click(window, "AcceptTrim");
        Assert.Equal(TrimDecision.Accept, fake.Decision);
        Assert.Equal(3, fake.StartSeconds);
        Assert.Equal(25, fake.EndSeconds);
        Assert.False(model.ShowTrim);
        Assert.Equal(0, fake.Summaries);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task TrimRejectsInvalidManualTimesAndPreventsSliderCrossing()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton"); Click(window, "RecordButton"); Click(window, "ContinuePreparation");

        window.FindControl<TextBox>("TrimStart")!.Text = "00:00:29";
        window.FindControl<TextBox>("TrimEnd")!.Text = "00:00:25";
        Click(window, "AcceptTrim");
        Assert.Null(fake.Decision);
        Assert.Contains("Invalid trim boundaries", model.ErrorText);

        window.FindControl<TextBox>("TrimStart")!.Text = "00:00:05";
        window.FindControl<TextBox>("TrimEnd")!.Text = "00:00:25";
        window.FindControl<Slider>("TrimStartSlider")!.Value = 29;
        Assert.True(window.FindControl<Slider>("TrimStartSlider")!.Value < window.FindControl<Slider>("TrimEndSlider")!.Value);
        Assert.Equal(model.TrimStartPosition, window.FindControl<Slider>("TrimStartSlider")!.Value, precision: 5);
        Assert.True(model.TrimStartPosition < model.TrimEndPosition);
        window.FindControl<Slider>("TrimEndSlider")!.Value = 2;
        Assert.True(window.FindControl<Slider>("TrimEndSlider")!.Value > model.TrimStartPosition);
        Assert.Equal(model.TrimEndPosition, window.FindControl<Slider>("TrimEndSlider")!.Value, precision: 5);
        Assert.True(model.TrimEndPosition > model.TrimStartPosition);
        Click(window, "SkipTrim");
        Assert.Equal(TrimDecision.Skip, fake.Decision);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task TrimTextFieldsKeepBothSlidersSynchronizedWhenNewPairIsValid()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton"); Click(window, "RecordButton"); Click(window, "ContinuePreparation");
        window.FindControl<TextBox>("TrimStart")!.Text = "00:00:29";
        Assert.Equal(2, model.TrimStartPosition);
        window.FindControl<TextBox>("TrimEnd")!.Text = "00:00:30";
        Assert.Equal(29, model.TrimStartPosition);
        Assert.Equal(30, model.TrimEndPosition);
        Assert.Equal(29, window.FindControl<Slider>("TrimStartSlider")!.Value);
        Assert.Equal(30, window.FindControl<Slider>("TrimEndSlider")!.Value);
        Click(window, "AcceptTrim");
        Assert.Equal(29, fake.StartSeconds);
        Assert.Equal(30, fake.EndSeconds);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task TrimRejectsSubSampleTextIntervalWithoutMovingSlidersOrPreparingAudio()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton"); Click(window, "RecordButton"); Click(window, "ContinuePreparation");
        window.FindControl<TextBox>("TrimStart")!.Text = "00:00:05.000010";
        window.FindControl<TextBox>("TrimEnd")!.Text = "00:00:05.000012";
        Assert.Equal(5.000010, model.TrimStartPosition, precision: 6);
        Assert.Equal(28, model.TrimEndPosition);
        Click(window, "AcceptTrim");
        Assert.Null(fake.Decision);
        Assert.Equal(0, fake.TrimChoices);
        Assert.Contains("one audio sample", model.ErrorText);
        Assert.Equal(model.TrimStartPosition, window.FindControl<Slider>("TrimStartSlider")!.Value);
        Assert.Equal(model.TrimEndPosition, window.FindControl<Slider>("TrimEndSlider")!.Value);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task TrimUneditedFractionalEndRetainsExactDurationWhenAccepted()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        fake.Snapshot = fake.Snapshot with { Sessions = [session with { Data = session.Data! with { DurationSeconds = 30.99975 } }] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton"); Click(window, "RecordButton"); Click(window, "ContinuePreparation");
        fake.Snapshot = fake.Snapshot with { Suggestion = new(0, 30.99975, false) };
        await model.RefreshAsync();
        Assert.StartsWith("00:00:30.", model.TrimEnd);
        window.FindControl<TextBox>("TrimStart")!.Text = "00:00:05";
        Assert.Equal(30.99975, model.TrimEndPosition);
        Click(window, "AcceptTrim");
        Assert.Equal(5, fake.StartSeconds);
        Assert.Equal(30.99975, fake.EndSeconds);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task SliderCompletesPreviouslyInvalidTextBoundaryPair()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton"); Click(window, "RecordButton"); Click(window, "ContinuePreparation");
        window.FindControl<TextBox>("TrimStart")!.Text = "00:00:29";
        Assert.Equal(2, model.TrimStartPosition);
        window.FindControl<Slider>("TrimEndSlider")!.Value = 30;
        Assert.Equal(29, model.TrimStartPosition);
        Assert.Equal(30, model.TrimEndPosition);
        Assert.Equal(29, window.FindControl<Slider>("TrimStartSlider")!.Value);
        Click(window, "AcceptTrim");
        Assert.Equal(29, fake.StartSeconds);
        Assert.Equal(30, fake.EndSeconds);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task TrimRefreshCorrectsInitiallyMissingDurationWithoutResettingEdits()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var original = fake.Snapshot.Sessions[0];
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        string renamed = original.Directory + "-renamed";
        fake.Snapshot = fake.Snapshot with
        {
            PreparationDirectory = renamed,
            Suggestion = new(4, 20, true)
        };
        await model.RefreshAsync();
        Assert.Equal("Duration: 00:00:20", model.TrimDurationText);
        window.FindControl<TextBox>("TrimStart")!.Text = "00:00:05";
        fake.Snapshot = fake.Snapshot with { Sessions = [original with { Directory = renamed }] };
        await model.RefreshAsync();
        Assert.Equal("Duration: 00:00:30", model.TrimDurationText);
        Assert.Equal("00:00:05", model.TrimStart);
        Assert.Equal(30, window.FindControl<Slider>("TrimEndSlider")!.Maximum);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task TrimNewSuggestionReplacesPreviousIntervalWithoutSliderCoercion()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var original = fake.Snapshot.Sessions[0];
        fake.Snapshot = fake.Snapshot with { Sessions = [original with { Data = original.Data! with { DurationSeconds = 5400 } }] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton"); Click(window, "RecordButton"); Click(window, "ContinuePreparation");
        fake.Snapshot = fake.Snapshot with { Suggestion = new(100, 5300, true) };
        await model.RefreshAsync();
        Assert.Equal(5300, window.FindControl<Slider>("TrimEndSlider")!.Value);

        string nextDirectory = original.Directory + "-next";
        fake.Snapshot = fake.Snapshot with
        {
            Sessions = [original with { Directory = nextDirectory }],
            PreparationDirectory = nextDirectory,
            Suggestion = new(3, 20, true)
        };
        await model.RefreshAsync();
        Assert.Equal("00:00:03", model.TrimStart);
        Assert.Equal("00:00:20", model.TrimEnd);
        Assert.Equal(3, window.FindControl<Slider>("TrimStartSlider")!.Value);
        Assert.Equal(20, window.FindControl<Slider>("TrimEndSlider")!.Value);
        Assert.Equal(30, window.FindControl<Slider>("TrimEndSlider")!.Maximum);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task LongTrimSessionDisplaysHoursAndPreservesFractionalSuggestion()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        fake.Snapshot = fake.Snapshot with { Sessions = [session with { Data = session.Data! with { DurationSeconds = 5500.5 } }] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton"); Click(window, "RecordButton"); Click(window, "ContinuePreparation");
        fake.Snapshot = fake.Snapshot with { Suggestion = new(3600.125, 5490.25, true) };
        await model.RefreshAsync();
        Assert.Equal("Duration: 01:31:40.500", model.TrimDurationText);
        Assert.Equal(5500.5, window.FindControl<Slider>("TrimEndSlider")!.Maximum);
        Assert.Equal("01:00:00.125", window.FindControl<TextBox>("TrimStart")!.Text);
        Assert.Equal("01:31:30.250", window.FindControl<TextBox>("TrimEnd")!.Text);
        window.FindControl<TextBox>("TrimStart")!.Text = "01:00:03";
        Click(window, "AcceptTrim");
        Assert.Equal(3603, fake.StartSeconds);
        Assert.Equal(5490.25, fake.EndSeconds);
        Close(window, model);
    }

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("Next planning meeting")]
    public async Task StartNextRecordingSavesOptionalTitleWithoutContinueAndRejectsSecondStart(string title)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton");
        Click(window, "RecordButton");
        window.FindControl<TextBox>("MeetingTitle")!.Text = title;
        Assert.True(window.FindControl<Button>("StartNextRecording")!.IsEnabled);
        Click(window, "StartNextRecording");
        Assert.Equal(title, fake.Title);
        Assert.Equal(1, fake.Prepares);
        Assert.Equal(2, fake.Starts);
        Assert.True(model.IsRecording);
        Assert.False(model.IsNaming);
        Assert.False(model.CanTrim);
        Assert.False(model.CanStartNextRecording);
        Click(window, "StartNextRecording");
        Assert.Equal(2, fake.Starts);
        Assert.Equal(0, fake.Summaries);
        Assert.Equal(0, fake.Resumes);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task StartNextRecordingRejectsRepeatedClickWhilePreparing()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton"); Click(window, "RecordButton");
        fake.PrepareCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(window, "StartNextRecording");
        Assert.True(model.IsBusy);
        Assert.False(window.FindControl<Button>("StartNextRecording")!.IsEnabled);
        Click(window, "StartNextRecording");
        Assert.Equal(1, fake.Prepares);
        Assert.Equal(1, fake.Starts);
        fake.PrepareCompletion.SetResult();
        await WaitFor(() => model.IsRecording);
        Assert.Equal(2, fake.Starts);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task FailedNextStartRetainsPreviousMeetingAndAllowsRetryButNotAfterExit()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Click(window, "RecordButton"); Click(window, "RecordButton");
        Guid id = fake.Snapshot.Sessions[0].Data!.Id;
        fake.FailStart = true;
        Click(window, "StartNextRecording");
        Assert.True(model.HasError);
        Assert.DoesNotContain("private-secret", model.ErrorText);
        Assert.False(model.IsNaming);
        Assert.True(model.CanRecord);
        Assert.Equal(id, model.Sessions[0].Id);
        model.SelectedSession = model.Sessions[0];
        Assert.True(model.CanPrepare);
        fake.FailStart = false;
        Click(window, "RecordButton");
        Assert.True(model.IsRecording);
        Click(window, "RecordButton");
        Assert.True(await model.ShutdownAsync());
        Assert.False(model.CanStartNextRecording);
        Click(window, "StartNextRecording");
        Assert.Equal(2, fake.Starts);
        Close(window, model);
    }

    [AvaloniaTheory]
    [InlineData(TrimDecision.Accept)]
    [InlineData(TrimDecision.Skip)]
    public async Task DeferredTrimCanResumeAfterRestartAndChooseWithoutAutomaticSummary(TrimDecision decision)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        window.FindControl<ListBox>("SessionList")!.SelectedIndex = 0;
        Click(window, "PrepareSession");
        Assert.True(model.IsNaming);
        Click(window, "ContinuePreparation");
        Click(window, decision == TrimDecision.Accept ? "AcceptTrim" : "SkipTrim");
        Assert.Equal(decision, fake.Decision);
        Assert.False(model.ShowTrim);
        Assert.Equal(0, fake.Summaries);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task WindowCloseHidesDuringRecordingAndExplicitExitWaitsForFinalization()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync(); Click(window, "RecordButton");
        window.Close();
        Assert.False(window.IsVisible);
        Assert.True(fake.Snapshot.Capture.IsActive);
        Assert.Equal(0, fake.Shutdowns);
        fake.ShutdownCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> exit = model.ShutdownAsync();
        Assert.False(exit.IsCompleted);
        Assert.True(model.IsBusy);
        fake.ShutdownCompletion.SetResult();
        Assert.True(await exit);
        Assert.False(fake.Snapshot.Capture.IsActive);
        Assert.Equal(1, fake.Shutdowns);
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task CaptureFailuresStayVisibleAndProcessingControlsAreDisabledWhileRecording()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        window.FindControl<ListBox>("SessionList")!.SelectedIndex = 0;
        Click(window, "RecordButton");
        Assert.False(window.FindControl<MenuItem>("ResumeSession")!.IsEnabled);
        fake.Snapshot = fake.Snapshot with { Capture = new(false, TimeSpan.FromSeconds(9), 0, 0, "Device stopped; originals retained.") };
        await model.RefreshAsync();
        Assert.Equal("Device stopped; originals retained.", window.FindControl<TextBlock>("ErrorMessage")!.Text);
        Assert.Contains("Error: open MeetTape", model.TrayText);
        fake.FailStart = true;
        Click(window, "RecordButton");
        Assert.DoesNotContain("private-secret", model.ErrorText);
        Assert.Equal(0, fake.Summaries);
        Close(window, model);
    }

    [AvaloniaFact]
    [Trait("Category", "WindowsOnly")]
    public async Task SecondStartupReopensHiddenWindowWithoutInterruptingExistingRecording()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        string primaryName = @"Local\MeetTape.UiTest." + Guid.NewGuid().ToString("N");
        using var primary = new DesktopInstance(primaryName);
        try
        {
            window.Show();
            await model.RefreshAsync();
            await model.ToggleAsync();
            Assert.True(model.IsRecording);
            window.Close();
            Assert.False(window.IsVisible);
            primary.Listen(() => Dispatcher.UIThread.Post(window.Show));
            await Task.Run(() =>
            {
                using var second = new DesktopInstance(primaryName);
                Assert.False(second.IsPrimary);
                second.ActivateExisting();
            });
            await WaitFor(() => window.IsVisible);
            Assert.True(model.IsRecording);
            Assert.Equal(1, fake.Starts);
            Assert.Equal(0, fake.Stops);
            Assert.Equal(0, fake.Shutdowns);
        }
        finally { Close(window, model); }
    }

    [AvaloniaFact]
    public async Task RetryProgressResumeAndSummaryRequireExplicitActions()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        var data = session.Data!;
        data = data with { Retry = new(3, 2, DateTimeOffset.UtcNow.AddSeconds(20)),
            Stages = new(data.Stages) { ["trim"] = new(false, StageState.Disabled), ["transcribe"] = new(true, StageState.Running, 2, 5) } };
        fake.Snapshot = fake.Snapshot with { Sessions = [session with { Data = data }] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        Assert.Contains("Retry 2", model.Sessions[0].Status);
        Assert.Equal("Chunks: 2/5", model.Sessions[0].Progress);
        Assert.Equal(40, model.Sessions[0].ProgressPercent);
        Assert.Equal(0, fake.Resumes); Assert.Equal(0, fake.Summaries);
        window.FindControl<ListBox>("SessionList")!.SelectedIndex = 0;
        Click(window, "ResumeSession");
        Assert.Equal(0, fake.Resumes);
        fake.Snapshot = fake.Snapshot with { Sessions = [session with { Data = data with
        {
            JobState = JobState.Paused,
            Stages = new(data.Stages) { ["transcribe"] = new(true, StageState.Paused, 2, 5) }
        } }] };
        await model.RefreshAsync();
        Click(window, "ResumeSession");
        Assert.Equal(1, fake.Resumes);
        File.WriteAllText(Path.Combine(fixture.SessionDirectory, "transcription.md"), "Fixture transcript");
        fake.Snapshot = fake.Snapshot with { Sessions = [session with { Data = Published(data) }] };
        await model.RefreshAsync();
        Click(window, "RequestSummary");
        Assert.Equal(1, fake.Summaries);
        Click(window, "RequestSummary");
        Assert.Equal(1, fake.Summaries);
        Close(window, model);
    }

    [AvaloniaTheory]
    [InlineData("paused", true)]
    [InlineData("paused-with-retry", true)]
    [InlineData("retry", false)]
    [InlineData("completed", false)]
    [InlineData("interrupted", false)]
    [InlineData("failed", false)]
    [InlineData("invalid", false)]
    [InlineData("trim", false)]
    public async Task ResumeOnlyOffersRecoverablePausedProcessing(string state, bool allowed)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        var data = session.Data! with { JobState = JobState.Paused,
            Stages = new(session.Data!.Stages) { ["trim"] = new(false, StageState.Disabled), ["transcribe"] = new(true, StageState.Paused) } };
        data = state switch
        {
            "paused-with-retry" => data with { Retry = new(1, 2, DateTimeOffset.UtcNow.AddMinutes(1)) },
            "retry" => data with { JobState = JobState.NotStarted, Retry = new(1, 2, DateTimeOffset.UtcNow.AddMinutes(1)),
                Stages = new(data.Stages) { ["transcribe"] = new(true, StageState.Running) } },
            "completed" => Published(data),
            "interrupted" => data with { RecordingState = RecordingState.Interrupted },
            "failed" => data with { RecordingState = RecordingState.Failed },
            "trim" => data with { Stages = new(data.Stages) { ["trim"] = new(true, StageState.AwaitingUser) } },
            _ => data
        };
        fake.Snapshot = fake.Snapshot with { Sessions = [session with { Data = state == "invalid" ? null : data }] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        window.FindControl<ListBox>("SessionList")!.SelectedIndex = 0;
        Assert.Equal(allowed, window.FindControl<MenuItem>("ResumeSession")!.IsEnabled);
        Click(window, "ResumeSession");
        Assert.Equal(allowed ? 1 : 0, fake.Resumes);
        Close(window, model);
    }

    [AvaloniaTheory]
    [InlineData("ready", true)]
    [InlineData("disabled", true)]
    [InlineData("incomplete", false)]
    [InlineData("unpublished", false)]
    [InlineData("pending", false)]
    [InlineData("running", false)]
    [InlineData("paused", false)]
    [InlineData("saved", false)]
    [InlineData("restore", true)]
    [InlineData("lost-checkpoint", false)]
    public async Task SummaryRequiresPublishedTranscriptWithoutExistingRequestRegardlessOfAutomaticSetting(string state, bool allowed)
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var session = fake.Snapshot.Sessions[0];
        var data = Published(session.Data!);
        if (state == "incomplete") data = data with { Stages = new(data.Stages) { ["transcribe"] = new(true, StageState.Pending) } };
        if (state == "unpublished") data = data with { TranscriptSha256 = null };
        if (state is "pending" or "running" or "paused") data = data with
        { Stages = new(data.Stages) { ["summary"] = new(true, Enum.Parse<StageState>(state, true)) } };
        if (state is "saved" or "restore" or "lost-checkpoint") data = data with
        { Stages = new(data.Stages) { ["summary"] = new(true, StageState.Completed) } };
        File.WriteAllText(Path.Combine(fixture.SessionDirectory, "transcription.md"), "Fixture transcript");
        if (state == "saved") File.WriteAllText(Path.Combine(fixture.SessionDirectory, "summary.md"), "Fixture summary");
        if (state == "restore") File.WriteAllText(Path.Combine(fixture.SessionDirectory, "summary.json"), "Fixture paid checkpoint");
        fake.Snapshot = fake.Snapshot with { SummaryEnabled = state != "disabled", Sessions = [session with { Data = data }] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        window.FindControl<ListBox>("SessionList")!.SelectedIndex = 0;
        Assert.Equal(allowed, window.FindControl<MenuItem>("RequestSummary")!.IsEnabled);
        Assert.Equal(state == "restore" ? "Restore Summary" : "Request Summary", window.FindControl<MenuItem>("RequestSummary")!.Header);
        Click(window, "RequestSummary");
        Assert.Equal(allowed ? 1 : 0, fake.Summaries);
        if (allowed)
        {
            await model.RefreshAsync();
            Assert.False(window.FindControl<MenuItem>("RequestSummary")!.IsEnabled);
        }
        Close(window, model);
    }

    [AvaloniaFact]
    public async Task ChangingSelectionAndBackgroundRefreshUpdateActions()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var first = fake.Snapshot.Sessions[0];
        var second = first with { Directory = Path.Combine(fixture.Root, "second"), Data = Published(first.Data!) with { Id = Guid.NewGuid() } };
        var paused = first with { Data = first.Data! with { JobState = JobState.Paused,
            Stages = new(first.Data!.Stages) { ["trim"] = new(false, StageState.Disabled), ["transcribe"] = new(true, StageState.Paused) } } };
        fake.Snapshot = fake.Snapshot with { Sessions = [paused, second] };
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        window.Show(); await model.RefreshAsync();
        var list = window.FindControl<ListBox>("SessionList")!;
        list.SelectedIndex = 0;
        Assert.True(model.CanResume);
        list.SelectedIndex = 1;
        Assert.False(model.CanResume);
        list.SelectedIndex = 0;
        fake.Snapshot = fake.Snapshot with { Sessions = [first with { Data = Published(first.Data!) }, second] };
        await model.RefreshAsync();
        Assert.Equal(first.Data!.Id, model.SelectedSession!.Id);
        Assert.False(window.FindControl<MenuItem>("ResumeSession")!.IsEnabled);
        File.WriteAllText(Path.Combine(fixture.SessionDirectory, "transcription.md"), "Fixture transcript");
        await model.RefreshAsync();
        Assert.True(window.FindControl<MenuItem>("RequestSummary")!.IsEnabled);
        fake.Snapshot = fake.Snapshot with { SummaryEnabled = false };
        await model.RefreshAsync();
        Assert.True(window.FindControl<MenuItem>("RequestSummary")!.IsEnabled);
        Close(window, model);
    }

    private static SessionData Published(SessionData data) => data with
    {
        JobState = JobState.Completed, Retry = null, TranscriptSha256 = new string('A', 64),
        Audio = new("processed", [new(1, "processed/chunk.mp3", 0, 48000, 0, 48000, 0)]),
        Stages = new(data.Stages) { ["trim"] = new(false, StageState.Disabled), ["transcribe"] = new(true, StageState.Completed, 1, 1),
            ["assemble"] = new(true, StageState.Completed), ["summary"] = new(true, StageState.AwaitingRequest) }
    };

    [AvaloniaFact]
    public async Task SettingsValidateBeforeSavingAndNeverSerializeOrDisplayExistingSecrets()
    {
        using var fixture = new Fixture();
        var writes = new List<(string Name, string Value, EnvironmentVariableTarget Target)>();
        var model = new SettingsViewModel(fixture.ConfigPath,
            [new("mic", "Fixture microphone", CaptureChannel.Me, true)],
            (name, value, target) => writes.Add((name, value, target)));
        string original = File.ReadAllText(fixture.ConfigPath);
        string prompt = File.ReadAllText(Path.Combine(fixture.Root, "prompts", "transcription.md"));
        Assert.Empty(model.NewTranscriptionKey);
        var window = new SettingsWindow { DataContext = model };
        window.Show();
        var sections = window.FindControl<TabControl>("SettingsSections")!;
        sections.SelectedItem = window.FindControl<TabItem>("ProcessingTab");
        var chunk = window.FindControl<TextBox>("ChunkDuration")!;
        chunk.Text = "9999";
        await window.SaveFieldAsync(chunk);
        Assert.False(model.Saved); Assert.Empty(writes);
        Assert.Equal(original, File.ReadAllText(fixture.ConfigPath));
        Assert.Contains("chunkSeconds", window.FindControl<TextBlock>("SettingsMessage")!.Text);
        chunk.Text = "90";
        await window.SaveFieldAsync(chunk);
        sections.SelectedItem = window.FindControl<TabItem>("RecordingTab");
        window.FindControl<ComboBox>("MicrophoneChoice")!.SelectedIndex = 1;
        await WaitFor(() => !model.IsBusy);
        sections.SelectedItem = window.FindControl<TabItem>("ApiTab");
        var key = window.FindControl<TextBox>("TranscriptionKey")!;
        Assert.Equal('●', key.PasswordChar);
        key.Text = "fixture-secret-4821";
        Click(window, "ApplyTranscription"); await WaitFor(() => !model.IsBusy);
        Assert.Equal(2, writes.Count);
        Assert.Contains(writes, w => w.Target == EnvironmentVariableTarget.User);
        Assert.Contains(writes, w => w.Target == EnvironmentVariableTarget.Process);
        Assert.DoesNotContain("fixture-secret", File.ReadAllText(fixture.ConfigPath));
        Assert.Empty(key.Text!);
        Assert.Equal(prompt, File.ReadAllText(Path.Combine(fixture.Root, "prompts", "transcription.md")));
        Assert.Equal("mic", ConfigurationLoader.Load(fixture.ConfigPath).Settings.Capture.MicrophoneDeviceId);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrEmptyProcessingPromptDoesNotDisableRecordingOnGuiStartup(bool empty)
    {
        using var fixture = new Fixture();
        string prompt = Path.Combine(fixture.Root, "prompts", "transcription.md");
        if (empty) File.WriteAllText(prompt, " "); else File.Delete(prompt);
        var config = ConfigurationLoader.LoadForCapture(fixture.ConfigPath);
        var source = new CaptureSource();
        using var capture = new CaptureCoordinator(() => new(source, new CaptureSource()));
        using var http = new HttpClient(new NoRequests());
        var controller = new DesktopController(config, capture, http, _ => throw new Exception("No key read expected"));
        var model = new MainViewModel(controller);
        var window = new MainWindow { DataContext = model };
        try
        {
            await controller.InitializeAsync();
            window.Show();
            await model.RefreshAsync();
            Assert.True(window.FindControl<Button>("RecordButton")!.IsEnabled);
            await model.ToggleAsync();
            Assert.True(source.Started);
            Assert.True(capture.Status.IsActive);
            Assert.Empty(model.ErrorText);
        }
        finally { await controller.ShutdownAsync(); Close(window, model); }
    }

    private sealed class CaptureSource : NAudio.Wave.IWaveIn
    {
        public bool Started;
        public NAudio.Wave.WaveFormat WaveFormat { get; set; } = new(48000, 16, 1);
        public event EventHandler<NAudio.Wave.WaveInEventArgs>? DataAvailable { add { } remove { } }
        public event EventHandler<NAudio.Wave.StoppedEventArgs>? RecordingStopped;
        public void StartRecording() => Started = true;
        public void StopRecording() => RecordingStopped?.Invoke(this, new NAudio.Wave.StoppedEventArgs());
        public void Dispose() { }
    }

    private sealed class NoRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new Exception("No API request expected");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedSettingsApplyImmediatelyWhileInvalidSettingsKeepRuntimeAndCapture(bool recording)
    {
        using var fixture = new Fixture();
        var config = ConfigurationLoader.Load(fixture.ConfigPath);
        var source = new CaptureSource();
        using var capture = new CaptureCoordinator(() => new(source, new CaptureSource()));
        using var http = new HttpClient(new NoRequests());
        var controller = new DesktopController(config, capture, http);
        int applies = 0;
        var keys = new Dictionary<(string, EnvironmentVariableTarget), string>();
        var settings = new SettingsViewModel(fixture.ConfigPath, [],
            (name, value, target) => keys[(name, target)] = value, async updated =>
            { applies++; await controller.ApplyConfigurationAsync(updated); });
        try
        {
            if (recording) await controller.StartAsync();
            string original = File.ReadAllText(fixture.ConfigPath);
            settings.ChunkSeconds = "9999"; settings.Summary = true;
            await settings.SaveAsync();
            Assert.False(settings.Saved);
            Assert.Equal(0, applies);
            Assert.Equal(original, File.ReadAllText(fixture.ConfigPath));
            Assert.False((await controller.ReadAsync()).SummaryEnabled);
            Assert.Equal(recording, capture.Status.IsActive);
            settings.ChunkSeconds = "90";
            settings.NewTranscriptionKey = "fixture-new-secret";
            await settings.SaveAsync();
            Assert.True(settings.Saved);
            Assert.Equal(1, applies);
            Assert.True((await controller.ReadAsync()).SummaryEnabled);
            Assert.Equal(recording, capture.Status.IsActive);
            Assert.Equal("fixture-new-secret", ApiKeyProvider.Get(config.Settings.Transcription,
                (name, target) => keys.GetValueOrDefault((name, target))));
            Assert.DoesNotContain("fixture-new-secret", File.ReadAllText(fixture.ConfigPath));
            Assert.DoesNotContain("fixture-new-secret", settings.Message);
            Assert.Empty(settings.NewTranscriptionKey);
            Assert.Contains("next recording", settings.Message);
            Assert.DoesNotContain("restart", settings.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { await controller.ShutdownAsync(); }
    }

    [AvaloniaFact]
    public async Task SettingsRejectConcurrentChangesAndPreserveUserPrompt()
    {
        using var fixture = new Fixture();
        var model = new SettingsViewModel(fixture.ConfigPath, [], (_, _, _) => throw new Exception("No secret write expected"));
        model.ChunkSeconds = "90";
        string external = File.ReadAllText(fixture.ConfigPath).Replace("120", "80");
        File.WriteAllText(fixture.ConfigPath, external);
        await model.SaveAsync();
        Assert.False(model.Saved);
        Assert.Contains("changed during editing", model.Message);
        Assert.Equal(external, File.ReadAllText(fixture.ConfigPath));
    }

    [AvaloniaFact]
    public async Task MainSwitchesBetweenLightAndDarkAndRendersCaptureStatesAndSettings()
    {
        using var fixture = new Fixture();
        var fake = new FakeController(fixture);
        var model = new MainViewModel(fake);
        var window = new MainWindow { DataContext = model };
        string output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../dist/screenshots"));
        Directory.CreateDirectory(output);
        foreach (var (theme, name) in new[] { (ThemeVariant.Light, "main-light.png"), (ThemeVariant.Dark, "main-dark.png") })
        {
            string button = theme == ThemeVariant.Light ? "LightThemeButton" : "DarkThemeButton";
            window.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.Show(); await model.RefreshAsync();
            Assert.Equal(theme, window.ActualThemeVariant);
            using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame);
            frame.Save(Path.Combine(output, name), PngBitmapEncoderOptions.Default); window.Hide();
        }
        Assert.Equal(ThemeVariant.Light, Application.Current!.RequestedThemeVariant);
        var basis = fake.Snapshot.Sessions[0];
        var started = basis.Data!.StartedAtUtc;
        var completed = basis with { Directory = Path.Combine(fixture.Root, "completed"), Data = Published(basis.Data!) with
            { Id = Guid.NewGuid(), Title = "Completed meeting", StartedAtUtc = started.AddDays(-1), DurationSeconds = 28 * 60 + 17 } };
        var paused = basis with { Directory = Path.Combine(fixture.Root, "paused"), Data = basis.Data! with
            { Id = Guid.NewGuid(), Title = "Paused meeting", StartedAtUtc = started.AddDays(-2), JobState = JobState.Paused, DurationSeconds = 42 * 60 + 11,
                Stages = new(basis.Data.Stages) { ["trim"] = new(false, StageState.Disabled), ["transcribe"] = new(true, StageState.Paused, 2, 3) } },
                Diagnostic = "Fixture provider response was rejected. Saved chunks retained; fix Settings and Resume." };
        fake.Snapshot = fake.Snapshot with { Sessions = [basis with { Data = basis.Data with { Title = "Unnamed meeting", RecordingState = RecordingState.Recording } }, completed, paused],
            Capture = new(true, TimeSpan.FromSeconds(874), 1, 1, null) { MeLevel = 0.64, ThemLevel = 0.38, RecordingDirectory = fixture.SessionDirectory } };
        window.Show(); await model.RefreshAsync();
        Assert.Equal("14:34", model.Sessions[0].Duration);
        Dispatcher.UIThread.RunJobs();
        using (var frame = window.CaptureRenderedFrame()) { Assert.NotNull(frame); frame.Save(Path.Combine(output, "main-recording.png"), PngBitmapEncoderOptions.Default); }
        window.Width = 700; window.Height = 560; Dispatcher.UIThread.RunJobs();
        var body = window.FindControl<ScrollViewer>("MainContent")!;
        Assert.True(body.Extent.Width <= body.Viewport.Width + 1);
        using (var frame = window.CaptureRenderedFrame()) { Assert.NotNull(frame); frame.Save(Path.Combine(output, "main-recording-minimum.png"), PngBitmapEncoderOptions.Default); }
        window.Width = 1050; window.Height = 820;
        fake.Snapshot = fake.Snapshot with { Capture = fake.Snapshot.Capture with { IsActive = false }, AwaitingTitleDirectory = fixture.SessionDirectory,
            Sessions = [basis with { Data = basis.Data with { Title = "Unnamed meeting" } }, completed, paused] };
        await model.RefreshAsync();
        Dispatcher.UIThread.RunJobs();
        using (var frame = window.CaptureRenderedFrame()) { Assert.NotNull(frame); frame.Save(Path.Combine(output, "main-after-stop.png"), PngBitmapEncoderOptions.Default); }
        window.Width = 700; window.Height = 560;
        Dispatcher.UIThread.RunJobs(); Assert.True(body.Extent.Width <= body.Viewport.Width + 1);
        using (var frame = window.CaptureRenderedFrame()) { Assert.NotNull(frame); frame.Save(Path.Combine(output, "main-after-stop-minimum.png"), PngBitmapEncoderOptions.Default); }
        fake.Snapshot = fake.Snapshot with { AwaitingTitleDirectory = null };
        await model.CancelNamedRecordingAsync(); await model.RefreshAsync();
        fake.Snapshot = fake.Snapshot with { Sessions = [basis with { Data = basis.Data with
            { Title = new string('W', 180), JobState = JobState.Running,
                Stages = new(basis.Data.Stages) { ["trim"] = new(false, StageState.Disabled), ["transcribe"] = new(true, StageState.Running, 2, 3) } } }, completed, paused] };
        await model.RefreshAsync(); Dispatcher.UIThread.RunJobs();
        Assert.Equal("Processing", model.Sessions[0].DisplayStatus);
        Assert.Equal("Paused", model.Sessions[2].DisplayStatus);
        Assert.True(window.FindControl<Button>("RecordButton")!.Bounds.Width >= 180);
        Assert.True(body.Extent.Width <= body.Viewport.Width + 1);
        using (var frame = window.CaptureRenderedFrame()) { Assert.NotNull(frame); frame.Save(Path.Combine(output, "main-minimum.png"), PngBitmapEncoderOptions.Default); }
        window.Width = 1050; window.Height = 820; await model.RefreshAsync();
        var menuRow = window.FindControl<ListBox>("SessionList")!.ContainerFromIndex(0)!;
        var overflow = menuRow.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SessionActions");
        overflow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
        using (var frame = window.CaptureRenderedFrame()) { Assert.NotNull(frame); frame.Save(Path.Combine(output, "main-processing-menu.png"), PngBitmapEncoderOptions.Default); }
        window.FindControl<ListBox>("SessionList")!.ContextMenu!.Close();
        var settings = new SettingsWindow
        {
            DataContext = new SettingsViewModel(fixture.ConfigPath, [], (_, _, _) => { }),
            RequestedThemeVariant = window.ActualThemeVariant
        };
        settings.ConfigureAbout(model, new SnapshotUpdates(), () => Task.CompletedTask);
        settings.Show();
        using (var frame = settings.CaptureRenderedFrame()) { Assert.NotNull(frame); frame.Save(Path.Combine(output, "settings.png"), PngBitmapEncoderOptions.Default); }
        settings.Width = 520; settings.Height = 480;
        settings.RequestedThemeVariant = ThemeVariant.Light;
        Dispatcher.UIThread.RunJobs();
        var settingsTabs = settings.FindControl<TabControl>("SettingsSections")!;
        foreach (var tab in settingsTabs.Items.OfType<TabItem>())
        {
            var position = tab.TranslatePoint(default, settingsTabs);
            Assert.NotNull(position);
            Assert.InRange(position.Value.X + tab.Bounds.Width, 1, settingsTabs.Bounds.Width + 1);
            Assert.InRange(position.Value.Y + tab.Bounds.Height, 1, settingsTabs.Bounds.Height + 1);
        }
        using (var frame = settings.CaptureRenderedFrame()) { Assert.NotNull(frame); frame.Save(Path.Combine(output, "settings-light-minimum.png"), PngBitmapEncoderOptions.Default); }
        settings.Width = 660; settings.Height = 730;
        settings.FindControl<TabControl>("SettingsSections")!.SelectedItem = settings.FindControl<TabItem>("ApiTab");
        using (var frame = settings.CaptureRenderedFrame()) { Assert.NotNull(frame); frame.Save(Path.Combine(output, "settings-prompts.png"), PngBitmapEncoderOptions.Default); }
        settings.FindControl<TabControl>("SettingsSections")!.SelectedItem = settings.FindControl<TabItem>("AboutTab");
        await model.CheckUpdatesAsync(new SnapshotUpdates()); Dispatcher.UIThread.RunJobs();
        using (var frame = settings.CaptureRenderedFrame()) { Assert.NotNull(frame); frame.Save(Path.Combine(output, "settings-about.png"), PngBitmapEncoderOptions.Default); }
        settings.Close(); Close(window, model);
        Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
    }

    private sealed class SnapshotUpdates : IAppUpdates
    {
        public bool IsInstalled => true;
        public string CurrentVersion => "0.0.8";
        public Task<Velopack.UpdateInfo?> CheckAsync() => Task.FromResult<Velopack.UpdateInfo?>(
            new(new Velopack.VelopackAsset { Version = Velopack.SemanticVersion.Parse("0.0.9") }, false));
        public Task DownloadAsync(Velopack.UpdateInfo update, Action<int> progress) => throw new Exception("Render fixture must not download");
        public void ApplyAndRestart(Velopack.UpdateInfo update) => throw new Exception("Render fixture must not apply");
    }

    private static void Click(Window window, string name)
    {
        var control = window.FindControl<Control>(name)!;
        if (control is MenuItem menu) menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        else ((Button)control).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    private static void Close(MainWindow window, MainViewModel model) { model.Detach(); window.AllowClose = true; window.Close(); }
    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class FakeController : IDesktopController
    {
        public DesktopSnapshot Snapshot { get; set; }
        public int Starts, Stops, Summaries, Resumes, Recovers, Shutdowns, Prepares, Cancels, Deletes;
        public string? RecoveredDirectory;
        public Guid? RecoveredId;
        public bool FailDelete;
        public bool FailStart;
        public string? Title;
        public TrimDecision? Decision;
        public int TrimChoices;
        public double? StartSeconds, EndSeconds;
        public TaskCompletionSource? ShutdownCompletion;
        public TaskCompletionSource? ImportCompletion;
        public TaskCompletionSource? PrepareCompletion;
        public TaskCompletionSource? StartCompletion;
        public TaskCompletionSource? StopCompletion;
        public TaskCompletionSource? RecoverCompletion;
        public string? RecoverFailure;
        public event Action<OperationNotice>? Notice;
        public event Action<CaptureStatus>? RecordingChanged;
        public void Report(OperationNotice notice) => Notice?.Invoke(notice);
        public void ReportCapture(CaptureStatus status) => RecordingChanged?.Invoke(status);
        public FakeController(Fixture fixture)
        {
            var config = ConfigurationLoader.Load(fixture.ConfigPath);
            var data = new SessionData
            {
                Id = Guid.NewGuid(), Title = "Design review", StartedAtUtc = DateTimeOffset.UtcNow, DurationSeconds = 30,
                RecordingState = RecordingState.Recorded,
                Capture = new(null, null, new(48000, 32, 1, "float"), new(48000, 32, 1, "float")),
                Processing = new(120, config.Settings.Transcription, config.Settings.Summary, config.Directory),
                Stages = new() { ["trim"] = new(true, StageState.AwaitingUser), ["transcribe"] = new(true, StageState.Pending),
                    ["summary"] = new(true, StageState.AwaitingRequest) }
            };
            Snapshot = new(new(false, TimeSpan.Zero, 0, 0, null),
                [new(fixture.SessionDirectory, data, true, true, null)], null, null, false, null) { SummaryEnabled = true };
        }
        public Task<DesktopSnapshot> ReadAsync() => Task.FromResult(Snapshot);
        public TaskCompletionSource<DesktopSnapshot>? ExportRead;
        public int ExportReads;
        Task<DesktopSnapshot> IDesktopController.ReadForExportAsync()
        {
            ExportReads++;
            return ExportRead?.Task ?? ReadAsync();
        }
        public string? ImportedPath;
        public async Task ImportMediaAsync(string path)
        {
            ImportedPath = path;
            if (ImportCompletion is not null) await ImportCompletion.Task;
            var session = Snapshot.Sessions[0];
            Snapshot = Snapshot with { AwaitingTitleDirectory = session.Directory,
                Sessions = [session with { Data = session.Data! with { ImportedMedia = true } }] };
        }
        public async Task StartAsync()
        {
            if (FailStart) throw new IOException("private-secret diagnostic");
            Starts++;
            if (StartCompletion is not null) await StartCompletion.Task;
            Snapshot = Snapshot with { Capture = new(true, TimeSpan.FromSeconds(9), 100, 100, null) };
            ReportCapture(Snapshot.Capture);
        }
        public Task SetMeMutedAsync(bool muted)
        {
            if (!Snapshot.Capture.IsActive) throw new InvalidOperationException("No capture is active.");
            Snapshot = Snapshot with { Capture = Snapshot.Capture with { MeMuted = muted, MeLevel = muted ? 0 : Snapshot.Capture.MeLevel } };
            ReportCapture(Snapshot.Capture);
            return Task.CompletedTask;
        }
        public async Task<string?> StopAsync()
        {
            if (StopCompletion is not null) await StopCompletion.Task;
            Stops++; string directory = Snapshot.Sessions[0].Directory;
            Snapshot = Snapshot with { Capture = Snapshot.Capture with { IsActive = false, MeMuted = false }, AwaitingTitleDirectory = directory };
            ReportCapture(Snapshot.Capture);
            return directory;
        }
        public async Task PrepareAsync(string directory, string? title)
        {
            Prepares++;
            if (PrepareCompletion is not null) await PrepareCompletion.Task;
            Title = title;
            Snapshot = Snapshot with { AwaitingTitleDirectory = null, PreparationDirectory = directory, Suggestion = new(2, 28, true) };
        }
        public Task ChooseTrimAsync(TrimDecision decision, double? start = null, double? end = null)
        {
            TrimChoices++;
            if (decision != TrimDecision.Skip) AudioTrimmer.Validate(start ?? double.NaN, end ?? double.NaN,
                Snapshot.Sessions[0].Data!.DurationSeconds!.Value);
            Decision = decision; StartSeconds = start; EndSeconds = end;
            var session = Snapshot.Sessions[0]; var data = session.Data!;
            Snapshot = Snapshot with { Sessions = [session with { Data = data with { Stages = new(data.Stages) { ["trim"] = new(true, StageState.Completed) } } }] };
            return Task.CompletedTask;
        }
        public Task ResumeAsync(string directory) { Resumes++; return Task.CompletedTask; }
        public async Task RecoverAsync(string directory, Guid id)
        {
            Recovers++; RecoveredDirectory = directory; RecoveredId = id;
            if (RecoverCompletion is not null) await RecoverCompletion.Task;
            if (RecoverFailure is not null) throw new InvalidDataException(RecoverFailure);
            Snapshot = Snapshot with { Sessions = Snapshot.Sessions.Select(session => session.Directory == directory && session.Data?.Id == id
                ? session with { Data = session.Data with { RecordingState = RecordingState.Recorded, JobState = JobState.Paused,
                    Error = null } } : session).ToArray() };
        }
        public Task CancelProcessingAsync(string directory)
        {
            Cancels++;
            Snapshot = Snapshot with { AwaitingTitleDirectory = Snapshot.AwaitingTitleDirectory == directory ? null : Snapshot.AwaitingTitleDirectory,
                Sessions = Snapshot.Sessions.Select(session => session.Directory == directory ? session with
                    { Data = session.Data! with { JobState = JobState.Canceled, Error = null, Retry = null } } : session).ToArray() };
            return Task.CompletedTask;
        }
        public Task DeleteRecordingAsync(string directory, Guid id)
        {
            Deletes++;
            if (FailDelete) throw new IOException("private-secret Recycle Bin failure");
            Snapshot = Snapshot with { Sessions = Snapshot.Sessions.Where(s => s.Directory != directory || s.Data?.Id != id).ToArray() };
            return Task.CompletedTask;
        }
        public Task SummaryAsync(string directory)
        {
            Summaries++;
            Snapshot = Snapshot with { Sessions = Snapshot.Sessions.Select(s => s.Directory == directory && s.Data is { } data
                ? s with { Data = data with { Stages = new(data.Stages) { ["summary"] = new(true, StageState.Pending) } } } : s).ToArray() };
            return Task.CompletedTask;
        }
        public async Task ShutdownAsync()
        {
            Shutdowns++; if (ShutdownCompletion is not null) await ShutdownCompletion.Task;
            Snapshot = Snapshot with { Capture = Snapshot.Capture with { IsActive = false } };
            ReportCapture(Snapshot.Capture);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../dist/ui-tests/" + Guid.NewGuid().ToString("N")));
        public string ConfigPath => Path.Combine(Root, "config.json");
        public string SessionDirectory => Path.Combine(Root, "Meetings", "fixture-session");
        public Fixture()
        {
            ConfigurationBootstrap.Initialize(ConfigPath, Path.Combine(Root, "Meetings"));
            Directory.CreateDirectory(SessionDirectory);
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}

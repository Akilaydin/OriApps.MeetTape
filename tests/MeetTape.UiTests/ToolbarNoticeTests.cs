using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MeetTape.UiTests;

public sealed class ToolbarNoticeTests
{
    [AvaloniaFact]
    public void InformationalFooterExpiresWithoutHidingErrorsOrClearingANewerNotice()
    {
        var dismissals = new List<Action>();
        var model = new MainViewModel
        {
            ScheduleInfoDismissal = dismiss =>
            {
                dismissals.Add(dismiss);
                return new TimerStub();
            }
        };
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            var footer = window.FindControl<Border>("InfoNotice")!;
            var error = window.FindControl<TextBlock>("ErrorMessage")!;
            Assert.False(footer.IsVisible);

            model.SetInfo("First notice");
            model.SetInfo("Latest notice");
            model.SetError("Persistent capture error");
            Dispatcher.UIThread.RunJobs();
            Assert.True(footer.IsVisible);
            Assert.True(error.IsVisible);

            dismissals[0]();
            Assert.Equal("Latest notice", model.InfoText);
            Assert.True(footer.IsVisible);

            dismissals[1]();
            Dispatcher.UIThread.RunJobs();
            Assert.False(footer.IsVisible);
            Assert.True(error.IsVisible);
            Assert.Equal("Persistent capture error", error.Text);
        }
        finally { model.Detach(); window.AllowClose = true; window.Close(); }
    }

    [AvaloniaFact]
    public void ImportIsInTheTopToolbarAndFitsAtMinimumWindowWidth()
    {
        var model = new MainViewModel();
        var window = new MainWindow { DataContext = model, Width = 700, Height = 560 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var toolbar = window.FindControl<Border>("TopToolbar")!;
            var import = window.FindControl<Button>("ImportMediaButton")!;
            var settings = window.FindControl<Button>("SettingsButton")!;
            Assert.Contains(toolbar, import.GetVisualAncestors());
            Assert.Same(settings.GetVisualParent(), import.GetVisualParent());
            Assert.True(import.IsVisible);
            Assert.InRange(import.TranslatePoint(new Point(import.Bounds.Width, 0), window)!.Value.X, 0, 700);
            Assert.InRange(settings.TranslatePoint(new Point(settings.Bounds.Width, 0), window)!.Value.X, 0, 700);
        }
        finally { model.Detach(); window.AllowClose = true; window.Close(); }
    }

    private sealed class TimerStub : IDisposable
    {
        public void Dispose() { }
    }
}

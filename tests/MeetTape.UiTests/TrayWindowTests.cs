using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

namespace MeetTape.UiTests;

public sealed class TrayWindowTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void RepeatedExplicitActivationKeepsWindowVisible(bool startInTray)
    {
        var app = new App();
        var model = new MainViewModel();
        var window = new MainWindow { DataContext = model, ShowInTaskbar = !startInTray,
            WindowState = startInTray ? WindowState.Minimized : WindowState.Normal };
        int opened = 0;
        window.Opened += (_, _) => opened++;
        app.AttachWindowStartup(window, startInTray, () => Task.FromResult(true));
        try
        {
            window.Show();
            Assert.Equal(!startInTray, window.IsVisible);

            for (int i = 0; i < 3; i++)
            {
                app.ShowWindow();
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.IsVisible);
                Assert.True(window.ShowInTaskbar);
                Assert.Equal(WindowState.Normal, window.WindowState);
                window.Close();
                Assert.False(window.IsVisible);
            }
            Assert.Equal(startInTray ? 4 : 3, opened);
        }
        finally { model.Detach(); window.AllowClose = true; window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupCompletionRespectsExplicitActivation(bool activateDuringStartup)
    {
        var app = new App();
        var model = new MainViewModel();
        var window = new MainWindow { DataContext = model, ShowInTaskbar = false, WindowState = WindowState.Minimized };
        var ready = new TaskCompletionSource<bool>();
        app.AttachWindowStartup(window, true, () => ready.Task);
        try
        {
            window.Show();
            if (activateDuringStartup) app.ShowWindow();
            ready.SetResult(true);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(activateDuringStartup, window.IsVisible);
            app.ShowWindow();
            Assert.True(window.IsVisible);
        }
        finally { model.Detach(); window.AllowClose = true; window.Close(); }
    }
}

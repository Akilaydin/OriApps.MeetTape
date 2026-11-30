using Avalonia.Threading;
using Microsoft.Toolkit.Uwp.Notifications;
using OriApps.MeetTape.Audio;

namespace OriApps.MeetTape.Platform.Windows;

internal sealed class WindowsRecordingEndNotifications(Action<Guid, bool> onAction, Action unavailable) : IDisposable
{
    private bool disposed;
    private readonly OnActivated activated = e => Deliver(e.Argument, onAction);

    internal void Initialize() => ToastNotificationManagerCompat.OnActivated += activated;

    internal void Show(RecordingEndOffer offer)
    {
        if (disposed) return;
        try
        {
            new ToastContentBuilder()
                .AddText("Still recording?")
                .AddText(offer.Reason + " Your recording is still running.")
                .AddArgument("source", "recording-end")
                .AddArgument("action", "dismiss")
                .AddButton(new ToastButton().SetContent("Stop recording")
                    .AddArgument("source", "recording-end").AddArgument("action", "stop").AddArgument("token", offer.Token.ToString("N")))
                .AddButton(new ToastButton().SetContent("Keep recording")
                    .AddArgument("source", "recording-end").AddArgument("action", "keep").AddArgument("token", offer.Token.ToString("N")))
                .Show();
        }
        catch (Exception) { unavailable(); }
    }

    private static void Deliver(string arguments, Action<Guid, bool> onAction)
    {
        if (TryParse(arguments, out Guid token, out bool stop))
            Dispatcher.UIThread.Post(() => onAction(token, stop));
    }

    internal static bool TryParse(string arguments, out Guid token, out bool stop)
    {
        token = Guid.Empty;
        stop = false;
        try
        {
            var parsed = ToastArguments.Parse(arguments);
            if (!parsed.TryGetValue("source", out string? source) || source != "recording-end"
                || !parsed.TryGetValue("action", out string? action) || action is not ("stop" or "keep")
                || !parsed.TryGetValue("token", out string? id) || !Guid.TryParseExact(id, "N", out token) || token == Guid.Empty)
                return false;
            stop = action == "stop";
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (FormatException) { return false; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ToastNotificationManagerCompat.OnActivated -= activated;
    }
}

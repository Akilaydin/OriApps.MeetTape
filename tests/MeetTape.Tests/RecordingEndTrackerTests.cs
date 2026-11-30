using OriApps.MeetTape.Audio;
using OriApps.MeetTape.Settings;

namespace MeetTape.Tests;

public sealed class RecordingEndTrackerTests
{
    private const string First = "recording1";
    private static CaptureStatus Capture(int seconds, string? directory = First, double me = 0, double them = 0) =>
        new(directory is not null, TimeSpan.FromSeconds(seconds), 0, 0, null)
        { RecordingDirectory = directory, MeLevel = me, ThemLevel = them };

    [Fact]
    public void BothTracksMustRemainQuietAndNotificationIsOncePerQuietPeriod()
    {
        var tracker = new RecordingEndTracker(new() { SilenceMinutes = 1 });
        for (int second = 0; second < 60; second++)
            Assert.Null(tracker.ObserveCapture(Capture(second)));
        var first = Assert.IsType<RecordingEndOffer>(tracker.ObserveCapture(Capture(60)));
        Assert.Equal(First, tracker.Consume(first.Token));
        for (int second = 61; second <= 120; second++)
            Assert.Null(tracker.ObserveCapture(Capture(second)));
        Assert.Null(tracker.ObserveCapture(Capture(121, me: 0.02)));
        for (int second = 122; second <= 179; second++)
            Assert.Null(tracker.ObserveCapture(Capture(second)));
        Assert.Null(tracker.ObserveCapture(Capture(180, them: 0.02)));
        for (int second = 181; second < 240; second++)
            Assert.Null(tracker.ObserveCapture(Capture(second)));
        Assert.NotNull(tracker.ObserveCapture(Capture(240)));
    }

    [Fact]
    public void MissingEndpointOrSamplingGapDoesNotCountAsSilence()
    {
        var tracker = new RecordingEndTracker(new() { SilenceMinutes = 1 });
        Assert.Null(tracker.ObserveCapture(Capture(0)));
        Assert.Null(tracker.ObserveCapture(Capture(120)));
        for (int second = 121; second < 180; second++)
            Assert.Null(tracker.ObserveCapture(Capture(second)));
        Assert.Null(tracker.ObserveCapture(Capture(180) with { ThemUnavailable = "missing" }));
        for (int second = 181; second < 240; second++)
            Assert.Null(tracker.ObserveCapture(Capture(second)));
        Assert.NotNull(tracker.ObserveCapture(Capture(240)));
    }

    [Fact]
    public void MicrophoneReleaseRequiresObservedAllowedActivityAndDelay()
    {
        var tracker = new RecordingEndTracker(new()
        { NotifyOnSilence = false, NotifyOnMicrophoneRelease = true, MicrophoneReleaseSeconds = 5 });
        MicrophoneSession[] active = [new(2, "Teams")];
        tracker.ObserveCapture(Capture(0));
        Assert.Null(tracker.ObserveMicrophone([]));
        Assert.Null(tracker.ObserveMicrophone(active));
        tracker.ObserveCapture(Capture(1));
        Assert.Null(tracker.ObserveMicrophone(active));
        tracker.ObserveCapture(Capture(2));
        Assert.Null(tracker.ObserveMicrophone([]));
        tracker.ObserveCapture(Capture(6));
        Assert.Null(tracker.ObserveMicrophone([]));
        tracker.ObserveCapture(Capture(7));
        var offer = Assert.IsType<RecordingEndOffer>(tracker.ObserveMicrophone([]));
        tracker.ObserveCapture(Capture(45));
        Assert.Null(tracker.ObserveMicrophone([]));
        tracker.ObserveCapture(Capture(0, "recording2"));
        Assert.Null(tracker.Consume(offer.Token));
        Assert.Null(tracker.ObserveMicrophone([]));
    }

    [Fact]
    public void FailedMicrophoneScanInvalidatesDisappearanceEvidence()
    {
        var tracker = new RecordingEndTracker(new()
        { NotifyOnSilence = false, NotifyOnMicrophoneRelease = true, MicrophoneReleaseSeconds = 5 });
        tracker.ObserveCapture(Capture(0));
        tracker.ObserveMicrophone([new(2, "Teams")]);
        tracker.ObserveMicrophone([new(2, "Teams")]);
        tracker.ObserveMicrophone([]);
        tracker.MicrophoneScanFailed();
        tracker.ObserveCapture(Capture(10));
        Assert.Null(tracker.ObserveMicrophone([]));
    }

    [Fact]
    public void DisabledRemindersNeverOfferStop()
    {
        var tracker = new RecordingEndTracker(new() { NotifyOnSilence = false });
        for (int second = 0; second < 400; second++)
            Assert.Null(tracker.ObserveCapture(Capture(second)));
    }

    [Fact]
    public void AllowlistMatchesOnlyExplicitProcessNamesAndExcludesOwnAndUnknown()
    {
        MicrophoneSession[] sessions = [new(1, "Teams"), new(2, "Telegram"), new(3, "teams"),
            new(4, "Chrome"), new(5, null), new(6, "TeamsUpdater")];
        var allowed = MicrophoneApplicationFilter.Filter(sessions, ["TEAMS.exe", "chrome"], ownPid: 1);
        Assert.Equal(new[] { 3, 4 }, allowed.Select(s => s.Pid));
        Assert.Empty(MicrophoneApplicationFilter.Filter(sessions, [], 1));
    }
}

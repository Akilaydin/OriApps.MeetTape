using OriApps.MeetTape.Settings;

namespace OriApps.MeetTape.Audio;

internal sealed record RecordingEndOffer(Guid Token, string Directory, string Reason);

// Advisory only: acoustic levels and microphone sessions are imperfect meeting signals.
// Use the capture's monotonic duration and identity rather than the wall clock.
internal sealed class RecordingEndTracker(RecordingEndSettings settings)
{
    private string? directory;
    private TimeSpan duration;
    private TimeSpan quietSince;
    private bool silenceNotified;
    private int microphoneSamples;
    private TimeSpan? microphoneMissingSince;
    private bool microphoneNotified;
    private RecordingEndOffer? pending;
    private TimeSpan? lastOfferAt;
    private readonly double meThreshold = Math.Pow(10, settings.MeSilenceThresholdDb / 20d);
    private readonly double themThreshold = Math.Pow(10, settings.ThemSilenceThresholdDb / 20d);

    internal RecordingEndOffer? ObserveCapture(CaptureStatus capture)
    {
        string? current = capture.IsActive ? capture.RecordingDirectory : null;
        if (!string.Equals(current, directory, StringComparison.OrdinalIgnoreCase) || capture.Duration < duration)
        {
            directory = current;
            quietSince = capture.Duration;
            silenceNotified = false;
            microphoneSamples = 0;
            microphoneMissingSince = null;
            microphoneNotified = false;
            pending = null;
            lastOfferAt = null;
        }
        bool observationGap = capture.Duration - duration > TimeSpan.FromSeconds(2);
        duration = capture.Duration;
        if (directory is null || !settings.NotifyOnSilence) return null;
        // Lost endpoints and long observation gaps are not evidence of quiet.
        if (observationGap || capture.Error is not null || capture.MeUnavailable is not null || capture.ThemUnavailable is not null
            || (!capture.MeMuted && capture.MeLevel >= meThreshold) || capture.ThemLevel >= themThreshold)
        {
            quietSince = duration;
            silenceNotified = false;
            return null;
        }
        if (silenceNotified || duration - quietSince < TimeSpan.FromMinutes(settings.SilenceMinutes)) return null;
        var offer = CreateOffer($"Both audio tracks have been quiet for {settings.SilenceMinutes} min.");
        if (offer is not null) silenceNotified = true;
        return offer;
    }

    internal RecordingEndOffer? ObserveMicrophone(IReadOnlyList<MicrophoneSession> allowedSessions)
    {
        if (directory is null || !settings.NotifyOnMicrophoneRelease) return null;
        if (allowedSessions.Count > 0)
        {
            microphoneSamples = Math.Min(2, microphoneSamples + 1);
            microphoneMissingSince = null;
            microphoneNotified = false;
            return null;
        }
        if (microphoneSamples < 2)
        {
            microphoneSamples = 0;
            return null;
        }
        microphoneMissingSince ??= duration;
        if (microphoneNotified || duration - microphoneMissingSince.Value < TimeSpan.FromSeconds(settings.MicrophoneReleaseSeconds))
            return null;
        var offer = CreateOffer("Allowed applications have stopped using the microphone.");
        if (offer is not null) microphoneNotified = true;
        return offer;
    }

    internal void MicrophoneScanFailed()
    {
        microphoneMissingSince = null;
        microphoneSamples = 0;
    }

    private RecordingEndOffer? CreateOffer(string reason)
    {
        if (lastOfferAt is { } last && duration - last < TimeSpan.FromSeconds(30)) return null;
        lastOfferAt = duration;
        return pending = new(Guid.NewGuid(), directory!, reason);
    }

    internal string? Consume(Guid token)
    {
        if (pending is not { } offer || offer.Token != token) return null;
        pending = null;
        return offer.Directory;
    }
}

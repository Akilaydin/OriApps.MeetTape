using System.Diagnostics;
using OriApps.MeetTape.Audio;
using OriApps.MeetTape.Diagnostics;

namespace OriApps.MeetTape.Desktop;

internal sealed record MicrophoneApplicationChoice(string ProcessName, string Label, bool Selected);

internal static class MicrophoneApplicationChoices
{
    private static readonly (string Name, string Label)[] Common =
    [
        ("ms-teams", "Microsoft Teams"), ("Teams", "Teams (classic)"), ("Zoom", "Zoom"),
        ("slack", "Slack"), ("Discord", "Discord"), ("Webex", "Webex"),
        ("chrome", "Google Chrome"), ("msedge", "Microsoft Edge"), ("brave", "Brave"), ("firefox", "Firefox")
    ];

    internal static string[] Parse(string? text) => (text ?? "").Split([',', ';', '\n', '\r'],
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    internal static IReadOnlyList<MicrophoneApplicationChoice> Build(string? current, IEnumerable<string> running,
        IEnumerable<string> usingMicrophone)
    {
        var selected = Parse(current).DistinctBy(MicrophoneApplicationFilter.Normalize, StringComparer.OrdinalIgnoreCase).ToArray();
        var active = usingMicrophone.Where(MicrophoneApplicationFilter.IsValid)
            .Select(MicrophoneApplicationFilter.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, MicrophoneApplicationChoice>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in selected) Add(name, null, true);
        foreach (var (name, label) in Common) Add(name + ".exe", label, false);
        foreach (string name in running.Concat(active))
            if (MicrophoneApplicationFilter.IsValid(name)) Add(MicrophoneApplicationFilter.Normalize(name) + ".exe", null, false);
        return names.Values.OrderByDescending(x => x.Selected)
            .ThenByDescending(x => active.Contains(MicrophoneApplicationFilter.Normalize(x.ProcessName)))
            .ThenByDescending(x => Common.Any(c => string.Equals(c.Name, MicrophoneApplicationFilter.Normalize(x.ProcessName), StringComparison.OrdinalIgnoreCase)))
            .ThenBy(x => x.Label, StringComparer.OrdinalIgnoreCase).ToArray();

        void Add(string name, string? friendly, bool isSelected)
        {
            string key = MicrophoneApplicationFilter.Normalize(name);
            if (names.TryGetValue(key, out var existing))
            {
                if (friendly is not null)
                    names[key] = existing with { Label = Describe(existing.ProcessName, friendly) };
                return;
            }
            names[key] = new(name, Describe(name, friendly), isSelected);
        }
        string Describe(string name, string? friendly) =>
            (friendly is null ? name : $"{friendly} ({name})")
            + (active.Contains(MicrophoneApplicationFilter.Normalize(name)) ? " · using microphone" : "");
    }

    internal static IReadOnlyList<MicrophoneApplicationChoice> Discover(string current)
    {
        var running = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id != Environment.ProcessId && process.MainWindowHandle != IntPtr.Zero)
                        running.Add(process.ProcessName);
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                    or NotSupportedException) { }
            }
        }
        string[] active = [];
        try
        {
            active = new WasapiMicrophoneSessionScanner().Scan()
                .Where(s => s.Pid != Environment.ProcessId && s.Application is not null)
                .Select(s => s.Application!).ToArray();
        }
        catch (Exception error) { AppDiagnostics.Error("settings", "Discover microphone applications", error); }
        return Build(current, running, active);
    }
}

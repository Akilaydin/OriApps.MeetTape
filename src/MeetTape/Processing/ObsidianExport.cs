using System.Globalization;
using System.Text;
using System.Text.Json;
using OriApps.MeetTape.Diagnostics;
using OriApps.MeetTape.Sessions;

namespace OriApps.MeetTape.Processing;

internal enum ExportResult { Exported, Skipped, Failed }

internal static class ObsidianExport
{
    internal static (int Exported, int Skipped, int Failed) All(string folder, IReadOnlyList<StoredSession> sessions, CancellationToken token = default)
    {
        int exported = 0, skipped = 0, failed = 0;
        foreach (var session in sessions)
        {
            if (token.IsCancellationRequested) break;
            if (session.Data is null) { failed++; continue; }
            switch (Write(folder, session.Directory, session.Data.Id))
            {
                case ExportResult.Exported: exported++; break;
                case ExportResult.Skipped: skipped++; break;
                case ExportResult.Failed: failed++; break;
            }
        }
        return (exported, skipped, failed);
    }

    internal static ExportResult Write(string folder, string directory, Guid expectedId)
    {
        try
        {
            var data = SessionStore.Read(directory);
            if (data.Id != expectedId) return ExportResult.Failed;
            if (!ProcessingJobs.DocumentsReady(data)) return ExportResult.Skipped;
            var summary = data.Stages.GetValueOrDefault("summary")?.Status;

            var library = MeetingLibraryMetadata.Read(directory);
            string title = library.Title ?? data.Title ?? "Unnamed meeting";
            string name = PostRecordingWorkflow.SafeTitle(title);
            if (name.Length > 200) name = name[..(char.IsHighSurrogate(name[199]) ? 199 : 200)];
            if (name.Length == 0) name = "Unnamed meeting";
            var start = data.StartedAtUtc.ToLocalTime();
            string target = Path.Combine(folder, start.ToString("yyyy", CultureInfo.InvariantCulture),
                start.ToString("MM", CultureInfo.InvariantCulture));
            string path = Path.Combine(target, FormattableString.Invariant($"{start:yyyy-MM-dd HH-mm} {name}.md"));
            if (File.Exists(path)) return ExportResult.Skipped;

            var note = new StringBuilder()
                .AppendLine("---")
                .AppendLine("type: meeting")
                .AppendLine("source: MeetTape")
                .AppendLine($"title: {JsonSerializer.Serialize(title)}")
                .AppendLine(CultureInfo.InvariantCulture, $"date: {start:yyyy-MM-dd}")
                .AppendLine(CultureInfo.InvariantCulture, $"time: \"{start:HH:mm:ss}\"");
            if (data.DurationSeconds is { } seconds)
                note.AppendLine(CultureInfo.InvariantCulture, $"durationSeconds: {seconds}");
            note.AppendLine($"meetingId: {data.Id}")
                .AppendLine($"tags: {JsonSerializer.Serialize(library.Tags)}")
                .AppendLine("---").AppendLine()
                .AppendLine($"# {title}").AppendLine();
            if (summary == StageState.Completed)
                note.AppendLine("## Summary").AppendLine().AppendLine(File.ReadAllText(Path.Combine(directory, "summary.md"))).AppendLine();
            note.AppendLine("## Transcript").AppendLine().Append(File.ReadAllText(Path.Combine(directory, "transcription.md")));

            Directory.CreateDirectory(target);
            string temporary = Path.Combine(target, Path.GetRandomFileName());
            bool created = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    using (var writer = new StreamWriter(stream, leaveOpen: true)) writer.Write(note);
                    stream.Flush(flushToDisk: true);
                }
                var current = SessionStore.Read(directory);
                if (current.Id != expectedId) return ExportResult.Failed;
                if (!ProcessingJobs.DocumentsReady(current) || current.Stages.GetValueOrDefault("summary")?.Status != summary)
                    return ExportResult.Skipped;
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path)) { return ExportResult.Skipped; }
                return ExportResult.Exported;
            }
            finally { if (created) File.Delete(temporary); }
        }
        catch (Exception error)
        {
            AppDiagnostics.Error("export", $"Obsidian export for {expectedId}", error);
            return ExportResult.Failed;
        }
    }
}

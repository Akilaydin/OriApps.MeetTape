using System.Text.Json;

namespace OriApps.MeetTape.Sessions;

// Independent of session.json so processing checkpoints and older builds cannot overwrite library edits.
internal sealed record MeetingLibraryMetadata(string? Title, string[] Tags)
{
    internal static readonly MeetingLibraryMetadata Empty = new(null, []);
    public DateTimeOffset? TagsEditedAtUtc { get; init; }
    private static readonly object MetadataGate = new();
    private const string FileName = "library.json";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static MeetingLibraryMetadata Read(string directory)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(directory, FileName), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var data = JsonSerializer.Deserialize<MeetingLibraryMetadata>(stream, Options);
            return data is null ? Empty : data with { Tags = Normalize(data.Tags ?? []) };
        }
        catch (FileNotFoundException) { return Empty; }
        catch (DirectoryNotFoundException) { return Empty; }
    }

    internal static string[] Normalize(IEnumerable<string> tags) => tags
        .Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static void SaveTags(string directory, Guid id, IEnumerable<string> tags) => Update(directory, id, old =>
        old with { Tags = Normalize(tags), TagsEditedAtUtc = DateTimeOffset.UtcNow });

    internal static void SaveTitle(string directory, Guid id, string? title) => Update(directory, id, old =>
        old with { Title = title?.Trim() });

    private static void Update(string directory, Guid id, Func<MeetingLibraryMetadata, MeetingLibraryMetadata> change)
    {
        lock (MetadataGate)
        {
            if (SessionStore.Read(directory).Id != id)
                throw new InvalidOperationException("The selected meeting changed.");
            Write(directory, change(Read(directory)));
        }
    }

    private static void Write(string directory, MeetingLibraryMetadata data)
    {
        string temporary = Path.Combine(directory, $".library-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, data, Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, Path.Combine(directory, FileName), overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

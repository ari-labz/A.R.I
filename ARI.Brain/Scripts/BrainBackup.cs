using System.IO.Compression;
using System.Text.Json;

namespace ARI.BrainVault;

public record BackupSummary(string FileName, DateTime Created, long SizeBytes, int NoteCount);

public static class BrainBackup
{
    private const string BACKUP_PREFIX = "ARI-Brain-";

    private static readonly JsonSerializerOptions writeOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static string Folder { get; set; } = "./Backups";
    internal static int MaxBackups { get; set; } = 5;

    private record BackupNote(string Title, string Folder, string Content, IReadOnlyList<string>? Aliases, IReadOnlyList<string>? Keywords);

    public static int NoteCount() => Database.AllNotes().Count();

    public static string Backup()
    {
        Directory.CreateDirectory(Folder);
        List<BackupNote> notes = Database.AllNotes()
            .Select(note => new BackupNote(note.Title, note.Folder, note.ToPrompt(), note.Aliases, note.Keywords.Count > 0 ? note.Keywords : null))
            .ToList();

        string json = JsonSerializer.Serialize(new { timestamp = DateTime.UtcNow, noteCount = notes.Count, notes },
            writeOptions);
        string fileName = $"{BACKUP_PREFIX}{DateTime.UtcNow:yyyy-MM-ddTHH-mm-ss}.zip";
        string zipPath = Path.Combine(Folder, fileName);
        using (FileStream stream = File.Create(zipPath))
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create))
        using (StreamWriter writer = new(zip.CreateEntry("brain.json").Open()))
            writer.Write(json);

        List<string> existing = Directory.EnumerateFiles(Folder, $"{BACKUP_PREFIX}*.zip").OrderByDescending(file => file).ToList();
        foreach (string stale in existing.Skip(MaxBackups))
            File.Delete(stale);
        return $"Backed up {notes.Count} notes to {fileName}.";
    }

    public static List<BackupSummary> ListBackups()
    {
        if (!Directory.Exists(Folder))
            return new List<BackupSummary>();

        List<BackupSummary> backups = new();
        foreach (string file in Directory.EnumerateFiles(Folder, $"{BACKUP_PREFIX}*.zip").OrderByDescending(file => file))
        {
            using FileStream stream = File.OpenRead(file);
            using ZipArchive zip = new(stream, ZipArchiveMode.Read);
            using StreamReader reader = new(zip.GetEntry("brain.json")!.Open());
            JsonDocument document = JsonDocument.Parse(reader.ReadToEnd());
            backups.Add(new BackupSummary(Path.GetFileName(file), File.GetCreationTimeUtc(file),
                new FileInfo(file).Length, document.RootElement.GetProperty("noteCount").GetInt32()));
        }
        return backups;
    }

    // Additive: recreates missing notes, overwrites existing ones, never deletes.
    public static string RestoreBackup(string fileName)
    {
        string zipPath = Path.Combine(Folder, fileName);
        using FileStream stream = File.OpenRead(zipPath);
        using ZipArchive zip = new(stream, ZipArchiveMode.Read);
        using StreamReader reader = new(zip.GetEntry("brain.json")!.Open());
        JsonDocument document = JsonDocument.Parse(reader.ReadToEnd());

        int restored = 0;
        foreach (JsonElement element in document.RootElement.GetProperty("notes").EnumerateArray())
        {
            string title = element.GetProperty("title").GetString()!;
            string folder = element.GetProperty("folder").GetString() ?? string.Empty;
            string content = element.GetProperty("content").GetString()!;
            List<string> aliases = element.TryGetProperty("aliases", out JsonElement aliasElement) && aliasElement.ValueKind == JsonValueKind.Array
                ? aliasElement.EnumerateArray().Select(alias => alias.GetString()!).ToList()
                : new List<string>();
            List<string> keywords = element.TryGetProperty("keywords", out JsonElement keywordElement) && keywordElement.ValueKind == JsonValueKind.Array
                ? keywordElement.EnumerateArray().Select(keyword => keyword.GetString()!).ToList()
                : new List<string>();

            int bodyStart = content.StartsWith("Path: ") ? content.IndexOf('\n') + 1 : 0;
            Note.Write(Brain.PathFor(folder.Length > 0 ? $"{folder}/{title}" : title), content[bodyStart..].TrimStart('\n'), aliases, null, keywords: keywords.Count > 0 ? keywords : null);
            restored++;
        }
        Brain.Index();
        return $"Restored {restored} notes from {fileName}.";
    }
}

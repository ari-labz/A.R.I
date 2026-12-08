using System.Text.Json;
using ARI.Common;

namespace ARI.LLM;

// Gaps a dream found in the brain, kept until a wake asks about them, so one dream's findings aren't lost to the next.
internal static class DreamQuestions
{
    private const int MAX_OPEN = 30;
    private static readonly object Lock = new();
    private static string FilePath => Path.Combine(Paths.PersistentData, "DreamQuestions.json");

    internal sealed record Question(int Id, DateTime Added, string Text, string Why);

    internal static int Add(string text, string why)
    {
        lock (Lock)
        {
            List<Question> open = Load();
            int id = open.Count == 0 ? 1 : open.Max(q => q.Id) + 1;
            open.Add(new Question(id, DateTime.Now, text.Trim(), why.Trim()));
            Save(open.OrderByDescending(q => q.Added).Take(MAX_OPEN).ToList());
            return id;
        }
    }

    internal static bool Close(int id)
    {
        lock (Lock)
        {
            List<Question> open = Load();
            int removed = open.RemoveAll(q => q.Id == id);
            if (removed > 0)
                Save(open);
            return removed > 0;
        }
    }

    internal static string Digest()
    {
        List<Question> open;
        lock (Lock) { open = Load(); }
        if (open.Count == 0)
            return "";
        return "Questions earlier dreams saved about gaps in your brain, not yet asked (id: question — why):\n" +
               string.Join("\n", open.OrderBy(q => q.Added).Select(q => $"- {q.Id}: {q.Text} — {q.Why}"));
    }

    private static List<Question> Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Question>>(File.ReadAllText(FilePath)) ?? new() : new();
        }
        catch { return new(); }
    }

    private static void Save(List<Question> open)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(open));
    }
}

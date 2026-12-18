using System.Text.Json;
using ARI.BrainVault;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

// Short answers to the questions recall is asked most, written while Ari is idle and rewritten after the brain changes.
// A message close enough in meaning to one of them gets the answer straight away, without a model call. They are kept
// beside the brain's index (derived data, like the vectors), so a DevMode brain has its own and the real one is never touched.
// The questions can be edited in the file; answers are rebuilt from the brain.
internal static class StandingAnswers
{
    private sealed class Saved
    {
        // The master user's name as it appears in their own conversations, so "the user" can be asked about by name.
        public string? Owner { get; set; }
        public List<Entry> Answers { get; set; } = new();
    }

    private sealed class Entry
    {
        public string Question { get; set; } = "";
        public string Answer { get; set; } = "";
        public DateTime UpdatedUtc { get; set; }
    }

    private static readonly string[] defaultQuestions =
    [
        "Who is the user, and what matters most to them right now?",
        "What is the user working on or planning at the moment?",
        "Who are the important people in the user's life, and how are they connected to them?",
        "What has happened recently between the user and Ari?",
        "What does Ari know about herself: her likes, her habits and how she has been lately?",
    ];

    // Brain writes come in bursts during a sweep, so answers wait this long after the last one.
    private static readonly TimeSpan settle = TimeSpan.FromMinutes(5);
    private const int MAX_ANSWER_CHARS = 1200;

    private static readonly object gate = new();
    private static List<Entry>? entries;
    private static string? owner;
    private static string? loadedFrom;
    private static Dictionary<string, float[]> questionVectors = new(StringComparer.Ordinal);

    private static string FilePath => Path.Combine(Brain.VaultRoot, ".ari", "standing.json");

    private static List<Entry> Entries()
    {
        lock (gate)
        {
            if (entries is not null && loadedFrom == FilePath)
                return entries;
            loadedFrom = FilePath;
            questionVectors = new(StringComparer.Ordinal);
            try
            {
                if (File.Exists(FilePath) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath)) is { } saved)
                {
                    owner = saved.Owner;
                    if (saved.Answers.Count > 0)
                        return entries = saved.Answers.Where(e => !string.IsNullOrWhiteSpace(e.Question)).ToList();
                }
            }
            catch (Exception ex) { Shared.Logger.LogWarning("[Standing] could not read {File}: {Err}", FilePath, ex.Message); }
            return entries = defaultQuestions.Select(q => new Entry { Question = q }).ToList();
        }
    }

    private static void Save()
    {
        lock (gate)
        {
            if (entries is null)
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new Saved { Owner = owner, Answers = entries }, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, FilePath, overwrite: true);
        }
    }

    // Recall sees the owner's name in their own (unguarded) conversations.
    internal static void NoteOwner(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Equals("ARI", StringComparison.OrdinalIgnoreCase))
            return;
        Entries();
        lock (gate)
        {
            if (owner == name)
                return;
            owner = name;
            // Answers about someone else are out of date.
            foreach (Entry e in entries!)
                e.UpdatedUtc = DateTime.MinValue;
            questionVectors = new(StringComparer.Ordinal);
        }
        Save();
    }

    private static string Asked(string question) => owner is null ? question
        : question.Replace("the user's", $"{owner}'s").Replace("the user", owner).Replace("The user", owner);

    // The answered question nearest the message in meaning, if any.
    internal static async Task<(string Question, string Answer, double Similarity)?> BestMatch(float[] query, CancellationToken ct)
    {
        List<Entry> answered = Entries().Where(e => e.Answer.Length > 0).ToList();
        if (answered.Count == 0)
            return null;
        List<string> missing = answered.Select(e => Asked(e.Question)).Where(q => !questionVectors.ContainsKey(q)).ToList();
        if (missing.Count > 0 && await NoteVectors.EmbedPlainAsync(missing, ct) is { } got)
            lock (gate)
                for (int i = 0; i < missing.Count; i++)
                    questionVectors[missing[i]] = got[i];
        (Entry Entry, double Sim)? best = answered
            .Where(e => questionVectors.ContainsKey(Asked(e.Question)))
            .Select(e => (e, NoteVectors.Similarity(query, questionVectors[Asked(e.Question)])))
            .OrderByDescending(x => x.Item2)
            .Select(x => ((Entry, double)?)x)
            .FirstOrDefault();
        return best is { } b ? (Asked(b.Entry.Question), b.Entry.Answer, b.Sim) : null;
    }

    // One stale answer per call, so idle work yields quickly when someone talks. True when it did something.
    internal static async Task<bool> RefreshOne(Memory memory, Func<bool> stillIdle, CancellationToken ct = default)
    {
        if (!Brain.Ready || NoteVectors.Embed is null)
            return false;
        Entries();
        if (owner is not { } who)
            return false;
        DateTime brainChanged = Brain.LatestNoteUpdateUtc();
        if (brainChanged == DateTime.MinValue || DateTime.UtcNow - brainChanged < settle)
            return false;
        Entry? stale = Entries().Where(e => e.UpdatedUtc < brainChanged).OrderBy(e => e.UpdatedUtc).FirstOrDefault();
        if (stale is null || !stillIdle())
            return false;

        string question = Asked(stale.Question);
        // Asked as the owner, so their own note is part of what is read.
        List<ThreadMessage> asOwner = [new ThreadMessage(MessageRole.User, who, question)];
        string? notes = await memory.GetNotes(asOwner, question, null, ct, PrivacyMode.Unrestricted, useStanding: false);
        string answer = string.IsNullOrWhiteSpace(notes) || Agent.IsNothingNew(notes) ? "" : (await memory.Summarise(question, notes, ct)).Trim();
        if (answer.Length > MAX_ANSWER_CHARS)
            answer = answer[..MAX_ANSWER_CHARS].TrimEnd() + "…";
        lock (gate)
        {
            stale.Answer = answer;
            stale.UpdatedUtc = DateTime.UtcNow;
        }
        Save();
        Shared.Logger.LogInformation("[Standing] refreshed \"{Question}\" ({Chars} chars).", question, answer.Length);
        return true;
    }
}

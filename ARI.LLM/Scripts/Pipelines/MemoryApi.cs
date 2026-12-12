using ARI.BrainVault;
using System.Text;
using System.Text.Json;

namespace ARI.LLM;

internal sealed class MemoryApi(Memory memory, Thread thread, string? contextSummary, PrivacyMode privacy)
{
    private const int TOP_LEADS = 3;

    private const int QUICK_NOTES = 10;
    // About what the model reads in two or three seconds.
    private const int QUICK_CHARS = 9000;
    private const int QUICK_OTHER_NAMES = 12;

    /// <summary>The message for a Recall that answers with line numbers: the conversation, the likeliest lines, and what else there is by name.</summary>
    public string? QuickMessage(string message, string since, NoteLines lines)
    {
        if (memory.HopLimit <= 0 || !thread.HasMemoryAccess)
            return null;
        Memory.MemoryPrep prep = memory.Prepare(thread.GetChatHistory(), message, contextSummary, privacy);
        StringBuilder shown = new();
        List<string> others = [];
        int notes = 0;
        List<Note> offered = prep.Offered.Select(n => Brain.GetNote(n)).OfType<Note>().Where(n => n.Content.Trim().Length > 0).ToList();
        Dictionary<System.Text.RegularExpressions.Regex, double> terms = NoteLines.Weigh(prep.Terms, offered);
        // What was just said counts most: words carried over from earlier in the chat kept the last topic's notes on top.
        Dictionary<System.Text.RegularExpressions.Regex, double> saidNow = NoteLines.Weigh(prep.Terms.Where(t => message.Contains(t, StringComparison.OrdinalIgnoreCase)), offered);
        offered = offered.Select((n, rank) => (Note: n, Score: saidNow.Sum(t => t.Key.IsMatch(n.Title + "\n" + n.Content) ? t.Value : 0) + 2.0 / (1 + rank / 3.0)))
            .OrderByDescending(n => n.Score).Select(n => n.Note).ToList();
        foreach (Note note in offered)
        {
            if (notes >= QUICK_NOTES || shown.Length >= QUICK_CHARS)
            {
                others.Add(note.Title);
                continue;
            }
            if (lines.ShowRelevant(note, terms) is not { } relevant)
            {
                others.Add(note.Title);
                continue;
            }
            shown.Append(relevant).AppendLine();
            // One already in view costs nothing to mention.
            if (relevant.Contains('\n', StringComparison.Ordinal) && relevant.IndexOf('\n') < relevant.Length - 1)
                notes++;
        }
        StringBuilder text = new();
        text.Append("SAID SINCE YOU LAST LOOKED:\n").AppendLine(since).AppendLine();
        text.AppendLine(notes > 0 ? "LINES THAT MIGHT HELP, BEST MATCH FIRST:\n" + shown.ToString().TrimEnd() : "No note matched the words used. Search for what the message is about, if it is about anything ARI might have notes on.").AppendLine();
        if (others.Count > 0)
            text.AppendLine("OTHER NOTES, BY NAME: " + string.Join("; ", others.Take(QUICK_OTHER_NAMES))).AppendLine();
        return text.Append("Which lines does ARI need to answer the latest message?").ToString();
    }

    // Notes already in front of it are marked, so it doesn't re-open them.
    public StartingPoints Start(string message, Thread? recall = null)
    {
        string audience = thread.IsGuarded
            ? "GUARDED. The person talking is not the Master. Share what is safe and relevant; leave out anything private or sensitive."
            : "MASTER. The person talking is the Master, so everything relevant can be shared.";
        // Nothing for a conversation without memory access.
        if (memory.HopLimit <= 0 || !thread.HasMemoryAccess)
            return new StartingPoints(null, audience, []);
        Memory.MemoryPrep prep = memory.Prepare(thread.GetChatHistory(), message, contextSummary, privacy);
        bool IsOpen(string name) => recall is not null && Brain.GetNote(name) is { } note && recall.HasInView(note.Content);
        string Mark(string name) => IsOpen(name) ? $"{name} (already open above)" : name;
        // The walker has to open a note to use it.
        StringBuilder text = new();
        if (prep.SpeakerNoteName is { Length: > 0 })
            text.AppendLine("THE SPEAKER'S OWN NOTE: " + Mark(prep.SpeakerNoteName)).AppendLine();
        if (Brain.GetNote("ARI") is { } self)
            text.AppendLine(IsOpen(self.Title) ? $"ARI'S OWN NOTE (who she is): {self.Title} (already open above)" : "ARI'S OWN NOTE (who she is; open it first): " + self.Title).AppendLine();
        if (prep.Terms.Count > 0)
            text.AppendLine("WORDS FROM THE MESSAGE THAT WERE SEARCHED FOR: " + string.Join(", ", prep.Terms)).AppendLine();
        text.AppendLine(prep.Offered.Count > 0
            ? "NOTES THAT MIGHT BE RELEVANT, BEST MATCH FIRST (names only: open a note with recall_memory to read it):\n" + string.Join("\n", prep.Offered.Select(n => "- " + Mark(n)))
            : "No note matched those words directly. Search for the people and things the conversation is about.");
        // ARI doesn't know them yet.
        string speaker = thread.History.OfType<Prompt>().Select(p => p.AuthorName).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)) ?? "";
        List<string> unknown = System.Text.RegularExpressions.Regex.Matches(message, @"(?<![.!?]\s)(?<!^)\b[A-Z][a-zA-Z'’-]{2,}\b").Select(m => m.Value).Distinct()
            .Where(w => !w.Equals(speaker, StringComparison.OrdinalIgnoreCase) && !w.Equals("ARI", StringComparison.OrdinalIgnoreCase) && !w.Equals("Ari", StringComparison.OrdinalIgnoreCase))
            .Where(w => !prep.Offered.Any(n => n.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Where(w => Brain.GetNote(w) is null).ToList();
        if (unknown.Count > 0)
            text.AppendLine().AppendLine("NAMES IN THE MESSAGE WITH NO NOTE AT ALL: " + string.Join(", ", unknown) + ". Nothing is known about them yet.");
        List<string> unreadLeads = prep.Offered.Take(TOP_LEADS).Where(n => !IsOpen(n)).ToList();
        return new StartingPoints(text.ToString().TrimEnd(), audience, unreadLeads);
    }

}

// Null tells the reply agent there is no access, not no memories.
internal sealed record StartingPoints(string? Text, string Audience, IReadOnlyList<string> UnreadLeads);

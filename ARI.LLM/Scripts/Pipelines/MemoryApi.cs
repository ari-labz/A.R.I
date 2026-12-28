using ARI.BrainVault;
using System.Text;
using System.Text.Json;

namespace ARI.LLM;

internal sealed class MemoryApi(Memory memory, Thread thread, string? contextSummary, PrivacyMode privacy)
{
    private const int TOP_LEADS = 3;
    // Enough to cover where the right note usually lands, few enough to read in a moment.
    private const int NOTES_WITH_A_LINE = 10;

    private const int QUICK_NOTES = 10;
    // About what the model reads in two seconds, most of it while they are still talking.
    private const int QUICK_CHARS = 6000;
    private const int QUICK_OTHER_NAMES = 12;
    // Kept free for what is said next, as most of it is filled between turns from what was said last.
    private const int QUICK_NEW_CHARS = 3000;
    private const int QUICK_LATE_CHARS = 1500;
    // Asked for by name, so more than a look, but a whole long note takes seconds to read.
    private const int FETCH_CHARS = 4000;
    private List<string> others = [];

    // Between turns, while they are still talking, or once the message is finished.
    internal enum When { Between, Talking, Finished }

    /// <summary>Adds the likeliest lines for these words to what Recall has in front of it, after the conversation so far. False when there was nothing to add.</summary>
    public bool LayOut(string message, string soFar, NoteLines lines, When when)
    {
        if (memory.HopLimit <= 0 || !thread.HasMemoryAccess)
            return false;
        Memory.MemoryPrep prep = memory.Prepare(thread.GetChatHistory(), message, contextSummary, privacy);
        // The same words find the same notes, and reading more of them at the end is a wait.
        if (!lines.SearchFor(prep.Terms) && lines.LaidOut.Count > 0)
            return false;
        StringBuilder shown = new();
        others = [];
        int notes = 0, room = when switch
        {
            When.Between => QUICK_CHARS - QUICK_NEW_CHARS,
            When.Talking => QUICK_CHARS - lines.LaidOutChars,
            _            => Math.Max(QUICK_LATE_CHARS, QUICK_CHARS - lines.LaidOutChars),
        };
        if (room <= 0)
            return false;
        List<Note> offered = prep.Offered.Select(n => Brain.GetNote(n)).OfType<Note>().Where(n => n.Content.Trim().Length > 0).ToList();
        Dictionary<System.Text.RegularExpressions.Regex, double> terms = NoteLines.Weigh(prep.Terms, offered);
        // What was just said counts most: words carried over from earlier in the chat kept the last topic's notes on top.
        Dictionary<System.Text.RegularExpressions.Regex, double> saidNow = NoteLines.Weigh(prep.Terms.Where(t => message.Contains(t, StringComparison.OrdinalIgnoreCase)), offered);
        offered = offered.Select((n, rank) => (Note: n, Score: saidNow.Sum(t => t.Key.IsMatch(n.Title + "\n" + n.Content) ? t.Value : 0) + 2.0 / (1 + rank / 3.0)))
            .OrderByDescending(n => n.Score).Select(n => n.Note).ToList();
        foreach (Note note in offered)
        {
            if (notes >= QUICK_NOTES || shown.Length >= room || lines.ShowRelevant(note, terms) is not { } relevant)
            {
                others.Add(note.Title);
                continue;
            }
            // One already in view is a line on its own, worth a mention once.
            bool fresh = relevant.IndexOf('\n') < relevant.Length - 1;
            if (!fresh && lines.LaidOut.Any(t => t.Contains($" {note.Title}\n", StringComparison.Ordinal)))
                continue;
            shown.Append(relevant).AppendLine();
            if (fresh)
                notes++;
        }
        if (shown.Length == 0)
            return false;
        string before = lines.LaidOut.Count == 0 && soFar.Length > 0 ? $"THE CONVERSATION SO FAR:\n{soFar}\n\n" : "";
        lines.LaidOut.Add($"{before}LINES THAT MIGHT HELP WITH WHAT IS SAID NEXT:\n{shown.ToString().TrimEnd()}");
        return true;
    }

    /// <summary>What follows the lines: the finished message, and what is asked.</summary>
    public string Question(string message, string username, string soFar, NoteLines lines)
    {
        StringBuilder text = new();
        if (lines.LaidOut.Count == 0)
            text.Append(soFar.Length > 0 ? $"THE CONVERSATION SO FAR:\n{soFar}\n\n" : "").AppendLine("No note matched the words used.").AppendLine();
        if (others.Count > 0)
            text.AppendLine("OTHER NOTES, BY NAME: " + string.Join("; ", others.Take(QUICK_OTHER_NAMES))).AppendLine();
        text.AppendLine("THE LATEST MESSAGE:").Append(username).Append(": ").AppendLine(message).AppendLine();
        return text.Append("Which lines does ARI need to answer the latest message?").ToString();
    }

    /// <summary>The notes it asked to see, whole, or the best matches for words that name no note. Null when there was nothing to show.</summary>
    public string? Fetch(List<string> requests, IReadOnlyList<string> words, NoteLines lines)
    {
        StringBuilder text = new();
        foreach (string asked in requests.Select(lines.TitleOf))
        {
            Note? named = Brain.GetNote(asked);
            if (named is not null && thread.IsGuarded && named.Path.StartsWith("Private/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (text.Length >= FETCH_CHARS)
                break;
            if (named is not null && named.Content.Length <= FETCH_CHARS)
            {
                text.Append(lines.ShowAll(named)).AppendLine();
                continue;
            }
            if (named is not null)
            {
                text.Append(lines.ShowRelevant(named, NoteLines.Weigh(asked.Split(' ').Concat(words), [named])) ?? "").AppendLine();
                continue;
            }
            Memory.MemoryPrep prep = memory.Prepare(thread.GetChatHistory(), asked, null, privacy);
            List<Note> found = prep.Offered.Select(n => Brain.GetNote(n)).OfType<Note>().ToList();
            Dictionary<System.Text.RegularExpressions.Regex, double> terms = NoteLines.Weigh(prep.Terms, found);
            foreach (Note note in found.Take(TOP_LEADS))
                if (lines.ShowRelevant(note, terms) is { } relevant)
                    text.Append(relevant).AppendLine();
        }
        return text.Length == 0 ? null : $"WHAT YOU ASKED FOR:\n{text}\nWhich of these lines does ARI need? Nothing more can be opened for this message.";
    }

    // Notes already in front of it are marked, so it doesn't re-open them.
    public StartingPoints Start(string message, Thread? recall = null)
    {
        string audience = thread.IsGuarded
            ? "GUARDED. The person talking is not the master user. Share what is safe and relevant; leave out anything private or sensitive."
            : "MASTER USER. The person talking is the master user, so everything relevant can be shared.";
        // Nothing for a conversation without memory access.
        if (memory.HopLimit <= 0 || !thread.HasMemoryAccess)
            return new StartingPoints(null, audience, []);
        Memory.MemoryPrep prep = memory.Prepare(thread.GetChatHistory(), message, contextSummary, privacy);
        bool IsOpen(string name) => recall is not null && Brain.GetNote(name) is { } note && recall.HasInView(note.Content);
        string Mark(string name) => (IsOpen(name) ? $"{name} (already open above)" : name)
                                    + (Brain.GetNote(name)?.HappenedText is { } when ? $" — happened {when}" : "");
        // By name alone, a note that puts the same thing in other words looks unrelated and is never opened.
        string FirstLine(string name)
        {
            if (Brain.GetNote(name) is not { } note)
                return "";
            string content = note.Content;
            // Opening a private note comes with its warning, which a line on its own would leave out.
            if (privacy == PrivacyMode.Guarded || note.IsSensitive || content.Contains("[!sensitive]", StringComparison.OrdinalIgnoreCase))
                return "";
            return Memory.Snippet(content) is { Length: > 0 } line ? ": " + line : "";
        }
        // The walker has to open a note to use it.
        StringBuilder text = new();
        if (prep.SpeakerNoteName is { Length: > 0 })
            text.AppendLine("THE SPEAKER'S OWN NOTE: " + Mark(prep.SpeakerNoteName)).AppendLine();
        if (Brain.GetNote("ARI") is { } self)
            text.AppendLine(IsOpen(self.Title) ? $"ARI'S OWN NOTE (who she is): {self.Title} (already open above)" : "ARI'S OWN NOTE (who she is; open it first): " + self.Title).AppendLine();
        if (prep.Terms.Count > 0)
            text.AppendLine("WORDS FROM THE MESSAGE THAT WERE SEARCHED FOR: " + string.Join(", ", prep.Terms)).AppendLine();
        text.AppendLine(prep.Offered.Count > 0
            ? "NOTES THAT MIGHT BE RELEVANT, BEST MATCH FIRST (some with their first line; the message may put the same thing in other words. Open a note with recall_memory to read it):\n"
              + string.Join("\n", prep.Offered.Select((n, rank) => "- " + Mark(n) + (rank < NOTES_WITH_A_LINE && !IsOpen(n) ? FirstLine(n) : "")))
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

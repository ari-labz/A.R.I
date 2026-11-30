using ARI.BrainVault;
using System.Text;
using System.Text.Json;

namespace ARI.LLM;

internal sealed class MemoryApi(Memory memory, Thread thread, string? contextSummary, PrivacyMode privacy)
{
    private const int TOP_LEADS = 3;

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

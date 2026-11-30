using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ARI.BrainVault;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

// Merge folds note A into B; Type gives A a type; Link links B to A, which nothing points at yet;
// Stale rewrites sentence B of A, which says Ari can't do something her tools now cover, as Value.
[JsonConverter(typeof(JsonStringEnumConverter<ProposalKind>))]
public enum ProposalKind
{
    [JsonStringEnumMemberName("merge")] Merge,
    [JsonStringEnumMemberName("type")] Type,
    [JsonStringEnumMemberName("link")] Link,
    [JsonStringEnumMemberName("stale")] Stale,
}

[JsonConverter(typeof(JsonStringEnumConverter<ProposalStatus>))]
public enum ProposalStatus
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("approved")] Approved,
    [JsonStringEnumMemberName("dismissed")] Dismissed,
    [JsonStringEnumMemberName("failed")] Failed,
}

public sealed class BrainProposal
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public DateTime Created { get; set; } = DateTime.UtcNow;
    public ProposalKind Kind { get; set; }
    public string A { get; set; } = "";
    public string B { get; set; } = "";
    public string Value { get; set; } = "";
    public string Why { get; set; } = "";
    public ProposalStatus Status { get; set; } = ProposalStatus.Pending;
    public string? Result { get; set; }
}

internal static class BrainCuration
{
    private const int MAX_PENDING = 12;

    private static readonly object gate = new();
    // Kept apart so a dev run never touches the real suggestions.
    private static string StorePath => Path.Combine(Paths.PersistentData, Shared.DevMode ? "BrainProposals.devrun.json" : "BrainProposals.json");
    private static readonly string[] types = ["person", "place", "event", "relationship", "concept", "project", "thing"];

    internal static List<BrainProposal> List()
    {
        lock (gate)
        {
            try
            {
                if (File.Exists(StorePath))
                    return JsonSerializer.Deserialize<List<BrainProposal>>(File.ReadAllText(StorePath)) ?? new();
            }
            catch { }
            return new();
        }
    }

    private static void Save(List<BrainProposal> all)
    {
        lock (gate)
            File.WriteAllText(StorePath, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static bool Seen(List<BrainProposal> all, ProposalKind kind, string a, string b = "") =>
        all.Any(p => p.Kind == kind && ((p.A == a && p.B == b) || (p.A == b && p.B == a && kind == ProposalKind.Merge)));

    internal static async Task<int> Suggest(Agent model, int max, CancellationToken ct)
    {
        if (!Brain.Ready)
            return 0;
        List<BrainProposal> all = List();
        if (all.Count(p => p.Status == ProposalStatus.Pending) >= MAX_PENDING)
            return 0;
        BrainHealthReport scan = BrainHealth.Scan();
        List<BrainProposal> fresh = new();

        foreach ((string a, string b) in scan.DuplicateCandidates)
        {
            if (fresh.Count >= max)
                break;
            if (Seen(all, ProposalKind.Merge, a, b) || Brain.GetNote(a) is not { } na || Brain.GetNote(b) is not { } nb)
                continue;
            string answer = await Ask(model, $"Two notes in a personal knowledge graph have similar titles.\n\nNOTE \"{na.Title}\":\n{Clip(na.Content)}\n\nNOTE \"{nb.Title}\":\n{Clip(nb.Content)}\n\n" +
                "Are they about the same single thing? If yes, answer exactly: SAME | <title of the note to keep> | <one-sentence reason>. If not, answer exactly: DIFFERENT", ct);
            Match m = Regex.Match(answer, @"SAME\s*\|\s*(?<keep>[^|]+)\|\s*(?<why>.+)", RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                all.Add(new BrainProposal { Kind = ProposalKind.Merge, A = a, B = b, Status = ProposalStatus.Dismissed, Why = "judged different" });
                continue;
            }
            string keep = m.Groups["keep"].Value.Trim().Trim('"');
            (string from, string into) = keep.Equals(na.Title, StringComparison.OrdinalIgnoreCase) ? (nb.Title, na.Title) : (na.Title, nb.Title);
            fresh.Add(new BrainProposal { Kind = ProposalKind.Merge, A = from, B = into, Why = m.Groups["why"].Value.Trim() });
        }

        foreach (string t in scan.Untyped)
        {
            if (fresh.Count >= max)
                break;
            if (Seen(all, ProposalKind.Type, t) || Brain.GetNote(t) is not { } n)
                continue;
            string answer = await Ask(model, $"NOTE \"{n.Title}\":\n{Clip(n.Content)}\n\nWhat kind of thing is this note about? Choose one of: {string.Join(", ", types)}.\nAnswer exactly: TYPE | <kind> | <one-sentence reason>", ct);
            Match m = Regex.Match(answer, @"TYPE\s*\|\s*(?<k>\w+)\s*\|\s*(?<why>.+)", RegexOptions.IgnoreCase);
            if (!m.Success || !types.Contains(m.Groups["k"].Value.ToLowerInvariant()))
                continue;
            fresh.Add(new BrainProposal { Kind = ProposalKind.Type, A = n.Title, Value = m.Groups["k"].Value.ToLowerInvariant(), Why = m.Groups["why"].Value.Trim() });
        }

        foreach (string t in scan.Orphans)
        {
            if (fresh.Count >= max)
                break;
            if (all.Any(p => p.Kind == ProposalKind.Link && p.A == t) || Brain.GetNote(t) is not { } n)
                continue;
            // Diary days are reached through their month, not from each other.
            if (n.Name.StartsWith("Conversations/", StringComparison.OrdinalIgnoreCase))
                continue;
            string[] words = Regex.Split(n.Title + " " + string.Join(" ", n.Keywords), @"\W+").Where(w => w.Length > 2).Distinct().Take(6).ToArray();
            List<string> candidates = words.Length == 0 ? new() : Brain.Search(words, 10).Select(r => r.Note.Title).Where(x => !x.Equals(n.Title, StringComparison.OrdinalIgnoreCase)).Distinct().Take(8).ToList();
            if (candidates.Count == 0)
            {
                all.Add(new BrainProposal { Kind = ProposalKind.Link, A = t, Status = ProposalStatus.Dismissed, Why = "no candidates" });
                continue;
            }
            string answer = await Ask(model, $"NOTE \"{n.Title}\":\n{Clip(n.Content)}\n\nNothing in the knowledge graph links to this note yet. Which ONE of these notes should link to it, because it is closely about the same person, place or thing?\n" +
                string.Join("\n", candidates.Select(c => "- " + c)) + "\n\nAnswer exactly: LINK | <title from the list> | <one-sentence reason>, or NONE if none fits.", ct);
            Match m = Regex.Match(answer, @"LINK\s*\|\s*(?<to>[^|]+)\|\s*(?<why>.+)", RegexOptions.IgnoreCase);
            string? from = m.Success ? candidates.FirstOrDefault(c => c.Equals(m.Groups["to"].Value.Trim().Trim('"'), StringComparison.OrdinalIgnoreCase)) : null;
            if (from is null)
            {
                all.Add(new BrainProposal { Kind = ProposalKind.Link, A = t, Status = ProposalStatus.Dismissed, Why = "no good link" });
                continue;
            }
            fresh.Add(new BrainProposal { Kind = ProposalKind.Link, A = t, B = from, Why = m.Groups["why"].Value.Trim() });
        }

        // A note that says she can't keeps telling her so.
        Regex cant = new(@"[^.\n]*\b(?<who>I|Ari|ARI|A\.R\.I|she)\s+(can't|cannot|can not|is unable to|am unable to|isn't able to|has no way to|have no way to|doesn't have (a|the) (way|ability))\b[^.\n]*[.\n]?", RegexOptions.IgnoreCase);
        List<string> toolNames = ToolFactories.AllNames().Concat(ToolRegistry.SystemTools).Append("revert_file").Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).ToList();
        string tools = string.Join(", ", toolNames);
        foreach (Note n in Brain.Search(["can't", "cannot", "unable", "ability"], 30).Select(r => r.Note).DistinctBy(n => n.Title))
        {
            if (fresh.Count >= max)
                break;
            if (n.IsSensitive)
                continue;
            bool ariNote = Regex.IsMatch(n.Title, @"^(ari|a\.r\.i)$", RegexOptions.IgnoreCase);
            foreach (Match sm in cant.Matches(n.Content).Cast<Match>().Take(3))
            {
                // The whole paragraph is rewritten so the rest of it still reads.
                int start = n.Content.LastIndexOf('\n', Math.Max(0, sm.Index - 1)) + 1;
                int end = n.Content.IndexOf('\n', sm.Index);
                string sentence = n.Content[start..(end < 0 ? n.Content.Length : end)].Trim();
                if (sm.Groups["who"].Value.Equals("she", StringComparison.OrdinalIgnoreCase) && !ariNote)
                    continue;
                if (sentence.Contains("[!sensitive]", StringComparison.OrdinalIgnoreCase) || sentence.TrimStart().StartsWith('>'))
                    continue;
                if (sentence.Length < 12 || Seen(all, ProposalKind.Stale, n.Title, sentence))
                    continue;
                string answer = await Ask(model, $"A paragraph in Ari's memory (Ari is an AI assistant) says:\n\"{sentence}\"\n\nFrom the note \"{n.Title}\":\n{Clip(n.Content)}\n\n" +
                    $"Ari's tools today are: {tools}.\n\nIs this paragraph about something ARI herself can't do, which one of those tools now lets her do? " +
                    "If yes, answer exactly: STALE | <the whole paragraph rewritten to be true now, same voice and detail, nothing left that says she can't, no tool names> | <one-sentence reason naming the tool>. Otherwise answer exactly: FINE", ct);
                Match m = Regex.Match(answer, @"STALE\s*\|\s*(?<fix>[^|]+)\|\s*(?<why>.+)", RegexOptions.IgnoreCase);
                bool namesATool = m.Success && toolNames.Any(t => m.Groups["why"].Value.Contains(t, StringComparison.OrdinalIgnoreCase));
                if (!namesATool)
                {
                    all.Add(new BrainProposal { Kind = ProposalKind.Stale, A = n.Title, B = sentence, Status = ProposalStatus.Dismissed, Why = "still true" });
                    continue;
                }
                fresh.Add(new BrainProposal { Kind = ProposalKind.Stale, A = n.Title, B = sentence, Value = m.Groups["fix"].Value.Trim(), Why = m.Groups["why"].Value.Trim() });
                if (fresh.Count >= max)
                    break;
            }
        }

        all.AddRange(fresh);
        Save(all);
        return fresh.Count;
    }

    internal static BrainProposal? Decide(string id, bool approve)
    {
        List<BrainProposal> all = List();
        BrainProposal? p = all.FirstOrDefault(x => x.Id == id && x.Status == ProposalStatus.Pending);
        if (p is null)
            return null;
        if (!approve)
        {
            p.Status = ProposalStatus.Dismissed;
            Save(all);
            return p;
        }
        try
        {
            switch (p.Kind)
            {
                case ProposalKind.Merge:
                    if (!Brain.MergeNotes(p.A, p.B))
                        throw new InvalidOperationException("one of the notes is gone");
                    p.Result = $"Merged \"{p.A}\" into \"{p.B}\".";
                    break;
                case ProposalKind.Type:
                    Note n = Brain.GetNote(p.A) ?? throw new InvalidOperationException("the note is gone");
                    Brain.EditNote(p.A, n.Content, n.Aliases, type: p.Value);
                    p.Result = $"\"{p.A}\" is now a {p.Value}.";
                    break;
                case ProposalKind.Link:
                    Note target = Brain.GetNote(p.B) ?? throw new InvalidOperationException("the note is gone");
                    string bare = p.A.Contains('/') ? p.A[(p.A.LastIndexOf('/') + 1)..] : p.A;
                    string body = target.Content.TrimEnd();
                    body = Regex.IsMatch(body, @"^## Related\s*$", RegexOptions.Multiline)
                        ? Regex.Replace(body, @"(^## Related\s*\n(?:- .*\n?)*)", m => m.Value.TrimEnd() + $"\n- [[{bare}]]\n", RegexOptions.Multiline)
                        : body + $"\n\n## Related\n- [[{bare}]]\n";
                    Brain.EditNote(p.B, body, target.Aliases);
                    p.Result = $"\"{p.B}\" now links to \"{p.A}\".";
                    break;
                case ProposalKind.Stale:
                    Note old = Brain.GetNote(p.A) ?? throw new InvalidOperationException("the note is gone");
                    if (!old.Content.Contains(p.B))
                        throw new InvalidOperationException("the note no longer says that");
                    Brain.EditNote(p.A, old.Content.Replace(p.B, p.Value), old.Aliases);
                    p.Result = $"\"{p.A}\" now says: {p.Value}";
                    break;
                default: throw new InvalidOperationException("unknown kind");
            }
            p.Status = ProposalStatus.Approved;
            Shared.Logger.LogInformation("[BrainCuration] {Result}", p.Result);
        }
        catch (Exception ex)
        {
            p.Status = ProposalStatus.Failed;
            p.Result = ex.Message;
        }
        Save(all);
        return p;
    }

    private static async Task<string> Ask(Agent model, string text, CancellationToken ct)
    {
        try
        {
            Thread scratch = new(ThreadPipeline.Dialogue, $"curate:{Guid.NewGuid():N}") { Internal = true, ReadOnlyTools = true };
            return await model.Prompt(scratch, text, new PromptOptions { MaxTokensOverride = 200, Ct = ct });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[BrainCuration] couldn't ask: {Err}", ex.Message);
            return "";
        }
    }

    private static string Clip(string s) => s.Length <= 1500 ? s : s[..1500] + "…";
}

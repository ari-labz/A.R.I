using ARI.Common;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ARI.BrainVault;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

internal class Memory : Agent
{
    internal static Memory? Current { get; set; }

    [JsonPropertyName("hopLimit")] public int HopLimit { get; init; }

    private const int TRANSCRIPT_LIMIT = 5;
    private const int SEED_NEAR_LIMIT = 25;
    private const int TOP_CANDIDATES = 25;
    private const int THINKING_BUDGET = 400;
    private const int EXTRACT_BUDGET = 300;
    private const int SNIPPET_LENGTH = 160;
    private const int MAX_SEARCH_TERMS = 15;
    // The closest notes by meaning, one of the four searches recall merges.
    private const int MEANING_LIMIT = 15;
    // Measured on a real brain: the right note scored 0.27–0.51, unrelated ones mostly under 0.30.
    // A loose extra costs little, since the Recall model picks from the list.
    private const double MEANING_FLOOR = 0.28;
    private const int MEANING_TIMEOUT_MS = 1500;

    internal override bool SuppressLog => true;

    public Memory() { }

    private static readonly HashSet<string> stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "and", "or", "but", "in", "on", "at", "to", "for", "of",
        "with", "by", "from", "up", "about", "into", "through", "is", "are", "was",
        "were", "be", "been", "being", "have", "has", "had", "do", "does", "did",
        "will", "would", "could", "should", "may", "might", "must", "can", "not",
        "no", "nor", "so", "yet", "both", "either", "it", "its", "this", "that",
        "these", "those", "what", "which", "who", "whom", "how", "when", "where",
        "why", "all", "any", "each", "few", "more", "most", "other", "some", "such",
        "than", "too", "very", "just", "i", "me", "my", "we", "our", "you", "your",
        "he", "she", "his", "her", "they", "their", "them", "us", "if", "as", "then",
        "also", "now", "here", "there", "out", "off", "over", "under", "again",
        "once", "dont", "doesnt", "isnt", "wasnt", "cant", "wont", "ive", "im",
        "like", "get", "got", "let", "know", "think", "want", "need", "going",
        "said", "say", "see", "look", "come", "go", "make", "take", "hey", "ari",
        "okay", "yes", "yep", "nope", "sure", "right", "yeah", "oh", "ok", "hi",
        "hello", "please", "tell", "ask", "can", "could", "would", "really", "actually",
        "maybe", "well", "bit", "lot", "one", "two", "three", "new", "old", "good",
        "bad", "big", "little", "something", "anything", "nothing", "everything",
        "someone", "anyone", "everyone", "thing", "things", "much", "many", "long",
        "time", "day", "days", "way", "use", "used", "using", "put", "set", "try"
    };

    // The Context agent's summary is structured, so its sections are seeds of their own.
    private static readonly HashSet<string> summaryLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "TODAY", "ENTITIES", "PRONOUN", "MAP", "PRIMARY", "TOPIC", "TOPICS", "SECONDARY",
        "HISTORY", "User", "Assistant", "None", "Started", "shifted", "updated",
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday",
        "January", "February", "March", "April", "May", "June", "July", "August",
        "September", "October", "November", "December"
    };

    // The speaker is talking about themselves.
    private static readonly Regex selfReference = new(@"\b(i|me|my|myself|mine|i'?m)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static List<string> Tokenize(string text) => Regex.Split(text, @"[^a-zA-Z0-9']+")
        .Select(t => t.Trim('\''))
        .Where(t => t.Length >= 3 && !stopwords.Contains(t))
        .ToList();

    internal sealed record MemoryPrep(
        bool Done, string Early, string Pinned, string Transcript, string PickPrompt, IReadOnlyList<string> Offered,
        string? SpeakerNoteName, IReadOnlyList<string> Terms, int Candidates, int Paths, string ThreadKey, string IncomingPrompt, string? ContextSummary,
        string CandidateText = "", bool Disabled = false);

    // A standing answer this close to the message is shown with the recalled notes; this close, it is the whole recall.
    internal const double STANDING_SHOW = 0.60;
    internal const double STANDING_ONLY = 0.75;

    internal MemoryPrep Prepare(List<ThreadMessage> chatHistory, string incomingPrompt, string? contextSummary = null, PrivacyMode privacyMode = PrivacyMode.Unrestricted, bool useStanding = true)
    {
        string threadKey = $"memory:{Guid.NewGuid()}";

        string? speakerName = chatHistory.LastOrDefault(m => m.Username != "ARI")?.Username;
        if (privacyMode == PrivacyMode.Unrestricted && useStanding && !string.IsNullOrWhiteSpace(speakerName))
            StandingAnswers.NoteOwner(speakerName);
        Note? userNote = string.IsNullOrWhiteSpace(speakerName) ? null : Brain.GetNote(speakerName);
        string pinnedBlock = string.Empty;
        if (userNote is not null)
        {
            try { pinnedBlock = $"[{userNote.Title}|{userNote.Url}]\n{userNote.SensitivityNotice}{userNote.ToHeader()}\n\n"; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                WarnMissing(userNote);
                ReindexAfterMissing();
                userNote = null;
            }
        }
        string pinnedOnly() => string.IsNullOrEmpty(pinnedBlock) ? string.Empty : pinnedBlock.TrimEnd();
        MemoryPrep Finished(string early, IReadOnlyList<string> terms, int candidates = 0, int paths = 0) =>
            new(true, early, pinnedBlock, "", "", [], userNote?.Name, terms, candidates, paths, threadKey, incomingPrompt, contextSummary);

        // Fast enough that a keyword gate only ever costs a recall.

        // A self-referential prompt carries no names to seed from.
        // Only when the message has no other words to search: the speaker's own note is offered separately, and their
        // name matches nearly every note title in an owner's brain, so seeding it alongside real words ("remind me to
        // sort my car insurance") buried the insurance under the speaker's whole cluster (health, family, history).
        // Voice notes would be searched as if they were said: "microphone", "room", "name".
        string spoken = VoiceNotes.Strip(incomingPrompt);
        List<string> selfSeed = new();
        if (selfReference.IsMatch(spoken) && Tokenize(spoken).Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(speakerName))
                selfSeed.Add(speakerName);
        }

        // Not the full transcript, to avoid noisy seeds from ARI's own words.
        List<string> terms = selfSeed
            .Concat(Tokenize(spoken))
            .Concat(Tokenize(contextSummary ?? string.Empty).Where(t => !summaryLabels.Contains(t)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MAX_SEARCH_TERMS)
            .ToList();

        // Searched before the words so it joins the merge as an equal; a slow embedding server only loses this voice.
        float[]? asked = EmbedMessage(spoken);
        List<(Note Note, double Similarity)> byMeaning = asked is null ? new() : MeaningMatches(asked, privacyMode);

        // Never in a guarded conversation: a standing answer is about the owner and isn't filtered note by note.
        if (useStanding && asked is not null && privacyMode != PrivacyMode.Guarded && StandingMatch(asked) is { } standing && standing.Similarity >= STANDING_SHOW)
        {
            string block = $"[What you already know: {standing.Question}]\n{standing.Answer}\n\n";
            Shared.Logger.LogInformation("[Memory] standing answer \"{Question}\" {Sim:0.00}{Only}", standing.Question, standing.Similarity, standing.Similarity >= STANDING_ONLY ? " — used alone, no recall call" : "");
            pinnedBlock = block + pinnedBlock;
            if (standing.Similarity >= STANDING_ONLY)
            {
                SessionRecorder.StandaloneNote("Memory", threadKey, "standing", new Dictionary<string, object?>
                {
                    ["incoming_prompt"] = incomingPrompt,
                    ["question"]        = standing.Question,
                    ["similarity"]      = Math.Round(standing.Similarity, 3),
                });
                return Finished(pinnedOnly(), terms);
            }
        }
        TimeWindow? window = TimeWindow.Parse(spoken, DateOnly.FromDateTime(DateTime.Now));

        if (terms.Count == 0 && byMeaning.Count == 0 && window is null)
        {
            Shared.Logger.LogInformation("[Memory] complete 0.0s — no search terms");
            SessionRecorder.StandaloneNote("Memory", threadKey, "no-terms", new Dictionary<string, object?>
            {
                ["incoming_prompt"] = incomingPrompt,
                ["outcome"]         = "no search terms survived tokenisation — nothing to recall",
            });
            return Finished(pinnedOnly(), terms);
        }

        RecallResult recall = Brain.Recall(terms, HopLimit, SEED_NEAR_LIMIT, TOP_CANDIDATES, byMeaning, window);

        // Private notes never reach anyone but the master user.
        List<SearchResult> candidates = privacyMode == PrivacyMode.Guarded
            ? recall.Candidates.Where(c => !c.Note.Path.StartsWith("Private/", StringComparison.OrdinalIgnoreCase)).ToList()
            : recall.Candidates.ToList();

        Shared.Logger.LogInformation("[Memory] terms [{Terms}]{Window} → {Candidates} candidate(s) ({Meaning} near in meaning), {Paths} path(s)",
            string.Join(", ", terms), window is { } w ? $" from {w.From:yyyy-MM-dd} to {w.To:yyyy-MM-dd}" : "", candidates.Count, byMeaning.Count, recall.Paths.Count);

        if (candidates.Count == 0)
        {
            Shared.Logger.LogInformation("[Memory] complete 0.0s, 0 tokens, 0.0 t/s — no candidates found");
            SessionRecorder.StandaloneNote("Memory", threadKey, "no-candidates", new Dictionary<string, object?>
            {
                ["incoming_prompt"] = incomingPrompt,
                ["context_summary"] = contextSummary,
                ["search_terms"]    = terms,
                ["outcome"]         = "no candidate notes found — nothing shown to the model",
            });
            return Finished(pinnedOnly(), terms);
        }

        // A well-separated top score is a fast decision.
        StringBuilder transcriptBuilder = new();
        foreach (ThreadMessage msg in chatHistory.TakeLast(TRANSCRIPT_LIMIT))
            transcriptBuilder.AppendLine($"{msg.Username}: {msg.Content}");
        string transcript = transcriptBuilder.ToString();

        StringBuilder candidateBlock = new();
        bool missingNote = false;
        List<SearchResult> readable = new();
        foreach (SearchResult candidate in candidates)
        {
            string aliasNote = candidate.Note.Aliases.Count > 0
                ? $"(aka {string.Join(", ", candidate.Note.Aliases)}) "
                : string.Empty;
            string snippet;
            try { snippet = Snippet(candidate.Note.Content); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                WarnMissing(candidate.Note);
                missingNote = true;
                continue;
            }
            candidateBlock.AppendLine($"- {candidate.Note.Title}: {aliasNote}{snippet}");
            readable.Add(candidate);
        }
        candidates = readable;
        if (missingNote)
            ReindexAfterMissing();
        if (candidates.Count == 0)
            return Finished(pinnedOnly(), terms);

        string pathBlock = recall.Paths.Count > 0
            ? "\nCONNECTIONS FOUND:\n" + string.Join("\n", recall.Paths.Select(p =>
                $"- {p.From.Title} connects to {p.To.Title} via {string.Join(" -> ", p.Notes.Select(n => n.Title))}"))
            : string.Empty;

        // The model often echoes the whole decorated candidate line.
        string prompt = ResolveTemplate("HopPrompt", "",
            ("transcript", transcript),
            ("candidates", candidateBlock + pathBlock));

        return new MemoryPrep(false, "", pinnedBlock, transcript, prompt, candidates.Select(c => c.Note.Name).ToList(),
            userNote?.Name, terms, candidates.Count, recall.Paths.Count, threadKey, incomingPrompt, contextSummary, candidateBlock + pathBlock);
    }

    // Bounded, so a slow or missing embedding server only costs meaning search and standing answers, never the reply.
    private static float[]? EmbedMessage(string text)
    {
        if (NoteVectors.Embed is null || string.IsNullOrWhiteSpace(text))
            return null;
        try
        {
            using CancellationTokenSource timeout = new(MEANING_TIMEOUT_MS);
            return NoteVectors.EmbedQueryAsync(text, timeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Shared.Logger.LogInformation("[Memory] meaning search skipped: {Error}", ex.Message);
            return null;
        }
    }

    // Keywords miss a note that says the same thing in other words.
    private static List<(Note Note, double Similarity)> MeaningMatches(float[] asked, PrivacyMode privacyMode)
    {
        List<(Note Note, double Similarity)> near = NoteVectors.Nearest(asked, MEANING_LIMIT, MEANING_FLOOR)
            .Where(n => privacyMode != PrivacyMode.Guarded || !n.Note.Path.StartsWith("Private/", StringComparison.OrdinalIgnoreCase)).ToList();
        if (near.Count > 0)
            Shared.Logger.LogInformation("[Memory] by meaning: {Hits}", string.Join(", ", near.Select(n => $"{n.Note.Title} {n.Similarity:0.00}")));
        return near;
    }

    private static (string Question, string Answer, double Similarity)? StandingMatch(float[] asked)
    {
        try
        {
            using CancellationTokenSource timeout = new(MEANING_TIMEOUT_MS);
            return StandingAnswers.BestMatch(asked, timeout.Token).GetAwaiter().GetResult();
        }
        catch { return null; }
    }

    // A standing answer: what the recalled notes say about the question, short and plain, nothing added.
    internal async Task<string> Summarise(string question, string notes, CancellationToken ct)
    {
        Thread t = new Thread(ThreadPipeline.Dialogue, $"standing:{Guid.NewGuid()}") { Internal = true };
        string prompt = ResolveTemplate("StandingPrompt", STANDING_FALLBACK, ("question", question), ("notes", notes));
        return await Prompt(t, prompt, new PromptOptions { Ct = ct, ThinkingBudget = EXTRACT_BUDGET });
    }

    internal const string STANDING_FALLBACK =
        "Answer the question using only these notes from Ari's memory. Write for Ari, in the third person for the user and " +
        "\"you\" for Ari, in at most 150 words of plain sentences. Keep names and dates. Leave out anything the notes don't say. " +
        "Keep any [!sensitive] marking on the sentence it applies to. If the notes say nothing useful, answer with nothing at all.\n\n" +
        "QUESTION: {question}\n\nNOTES:\n{notes}";

    // So the same second half can run on the Memory agent or another.
    internal sealed record MemoryModelSteps(Func<string, string, string, Task<string>> Extract, Func<string, string, Task<string>> FilterPrivacy);

    internal async Task<string> Finish(string pickRaw, MemoryPrep prep, PrivacyMode privacyMode, MemoryModelSteps? steps, CancellationToken ct,
        Stopwatch? timer = null, int completionTokens = 0, double tokPerSec = 0)
    {
        timer ??= Stopwatch.StartNew();
        string incomingPrompt = prep.IncomingPrompt;
        string transcript = prep.Transcript;
        string pinnedBlock = prep.Pinned;
        IReadOnlyList<string> terms = prep.Terms;
        List<string> selected = ParseSelection(pickRaw);

        if (selected.Count == 0)
        {
            Shared.Logger.LogInformation("[Memory] complete {Seconds}s, {Tokens} tokens, {TokPerSec} t/s — model selected nothing",
                timer.Elapsed.TotalSeconds.ToString("F1"), completionTokens, tokPerSec.ToString("F1"));
            SessionRecorder.StandaloneNote("Memory", prep.ThreadKey, "no-recall", new Dictionary<string, object?>
            {
                ["incoming_prompt"]    = incomingPrompt,
                ["search_terms"]       = terms,
                ["candidates_offered"] = prep.Candidates,
                ["elapsed_s"]          = Math.Round(timer.Elapsed.TotalSeconds, 3),
                ["completion_tokens"]  = completionTokens,
                ["tok_per_sec"]        = Math.Round(tokPerSec, 2),
                ["outcome"]            = "model declined to select any candidate — no memories recalled",
            });
            return string.IsNullOrEmpty(pinnedBlock) ? string.Empty : pinnedBlock.TrimEnd();
        }

        HashSet<string> offered = prep.Offered.ToHashSet();

        List<string> fetched = new();
        List<string> fuzzy = new();
        List<string> unresolved = new();
        // So the model-selected pass never repeats the pinned note.
        HashSet<string> seen = prep.SpeakerNoteName is not null ? new() { prep.SpeakerNoteName } : new();
        List<(Note Note, bool ViaFuzzy)> resolved = new();
        foreach (string title in selected)
        {
            Note? note = Resolve(title, offered, out bool viaFuzzy);
            if (note is null)
            {
                unresolved.Add(title);
                continue;
            }
            if (!seen.Add(note.Name))
                continue;
            try { _ = note.Content; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                WarnMissing(note);
                ReindexAfterMissing();
                continue;
            }
            if (viaFuzzy)
                fuzzy.Add(title);
            fetched.Add(note.Title);
            resolved.Add((note, viaFuzzy));
        }

        Task<string>[] extractionTasks = resolved.Select(r => ExtractRelevant(r.Note, incomingPrompt, transcript, ct, steps?.Extract)).ToArray();
        string[] extractions = await Task.WhenAll(extractionTasks);

        StringBuilder result = new();
        for (int i = 0; i < resolved.Count; i++)
        {
            Note note = resolved[i].Note;
            string extracted = extractions[i];
            result.AppendLine($"[{note.Title}|{note.Url}]");
            // The extraction call may lose a whole-note sensitivity flag.
            result.Append(note.SensitivityNotice);
            result.AppendLine(string.IsNullOrWhiteSpace(extracted) ? note.ToPrompt() : $"Path: {note.Name}\n\n{extracted}");
            result.AppendLine();
        }
        if (fuzzy.Count > 0)
            Shared.Logger.LogInformation("[Memory] recovered decorated pick(s) via scored resolve: {Fuzzy}", string.Join(", ", fuzzy));
        if (unresolved.Count > 0)
            Shared.Logger.LogWarning("[Memory] model selected title(s) not found in the brain: {Unresolved}", string.Join(", ", unresolved));

        Shared.Logger.LogInformation("[Memory] complete {Seconds}s, {Tokens} tokens, {TokPerSec} t/s",
            timer.Elapsed.TotalSeconds.ToString("F1"), completionTokens, tokPerSec.ToString("F1"));
        SessionRecorder.StandaloneNote("Memory", prep.ThreadKey, "recalled", new Dictionary<string, object?>
        {
            ["incoming_prompt"]    = incomingPrompt,
            ["search_terms"]       = terms,
            ["candidates_offered"] = prep.Candidates,
            ["paths_found"]        = prep.Paths,
            ["elapsed_s"]          = Math.Round(timer.Elapsed.TotalSeconds, 3),
            ["completion_tokens"]  = completionTokens,
            ["tok_per_sec"]        = Math.Round(tokPerSec, 2),
            ["recalled"]           = fetched,
            ["resolved_by_fuzzy"]  = fuzzy,
            ["unresolved"]         = unresolved,
        });
        string combined = (pinnedBlock + result.ToString()).TrimEnd();

        if (privacyMode == PrivacyMode.Guarded && !string.IsNullOrWhiteSpace(combined))
        {
            Shared.Logger.LogInformation("[Memory] privacy filter: guarded mode — filtering recalled notes.");
            combined = await FilterForPrivacy(combined, transcript, ct, steps?.FilterPrivacy);
        }

        return combined;
    }

    internal async Task<string?> GetNotes(List<ThreadMessage> chatHistory, string incomingPrompt, string? contextSummary = null, CancellationToken ct = default, PrivacyMode privacyMode = PrivacyMode.Unrestricted, bool useStanding = true)
    {
        if (HopLimit <= 0)
            return null;

        MemoryPrep prep = Prepare(chatHistory, incomingPrompt, contextSummary, privacyMode, useStanding);
        if (prep.Done)
            return prep.Early;

        Thread memThread = new Thread(ThreadPipeline.Dialogue, prep.ThreadKey) { Internal = true };
        Stopwatch timer = Stopwatch.StartNew();
        string raw = await Prompt(memThread, prep.PickPrompt, new PromptOptions { Ct = ct, ThinkingBudget = THINKING_BUDGET });
        timer.Stop();

        Response? last     = memThread.History.OfType<Response>().LastOrDefault();
        int    completionTokens = last?.Data.CompletionTokens ?? 0;
        double elapsed          = last?.TotalSeconds ?? last?.ThinkingSeconds ?? 0;
        double tokPerSec        = elapsed > 0 ? completionTokens / elapsed : 0;

        return await Finish(raw, prep, privacyMode, steps: null, ct, timer, completionTokens, tokPerSec);
    }

    private const int PRIVACY_BUDGET = 400;

    private async Task<string> FilterForPrivacy(string recallBlock, string transcript, CancellationToken ct, Func<string, string, Task<string>>? run = null)
    {
        try
        {
            if (run is not null)
            {
                string viaStep = await run(recallBlock, transcript);
                if (string.IsNullOrWhiteSpace(viaStep))
                    return recallBlock;
                Shared.Logger.LogInformation("[Memory] privacy filter applied.");
                return viaStep.Trim();
            }
            Thread filterThread = new Thread(ThreadPipeline.Dialogue, $"privacy-filter:{Guid.NewGuid()}") { Internal = true };
            string prompt = ResolveTemplate("PrivacyFilter", PRIVACY_FILTER_FALLBACK,
                ("memories", recallBlock),
                ("transcript", transcript));
            string filtered = await Prompt(filterThread, prompt, new PromptOptions { Ct = ct, ThinkingBudget = PRIVACY_BUDGET });
            if (string.IsNullOrWhiteSpace(filtered))
                return recallBlock;
            Shared.Logger.LogInformation("[Memory] privacy filter applied.");
            return filtered.Trim();
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning(ex, "[Memory] privacy filter failed — passing unfiltered (safe: guarded context will still have platform-level instructions).");
            return recallBlock;
        }
    }

    internal const string PRIVACY_FILTER_FALLBACK =
        "You are ARI's privacy filter. You are in a GUARDED context — the person you are talking to is NOT your master user.\n\n" +
        "Below are memories recalled for this conversation. Review each one and decide:\n" +
        "- KEEP: the memory is safe to share (general knowledge, shared projects, non-sensitive facts)\n" +
        "- OMIT: the memory contains private, sensitive, or intimate information about the master user\n\n" +
        "For each memory you keep, reproduce it exactly as-is. For memories you omit, do not include them.\n" +
        "At the end, add a line: \"[Privacy: N memory/memories omitted — not appropriate to share in this context]\"\n" +
        "If all memories are safe, reproduce them all with no privacy line.\n\n" +
        "Use the keywords on each note to guide your judgement. Keywords like intimate, health, legal, financial, mental-health, identity, relationship " +
        "are strong signals that the memory is private. Keywords like gaming, technology, work (in shared project contexts) are usually safe.\n\n" +
        "MEMORIES:\n{memories}\n\nCONVERSATION:\n{transcript}\n\nOutput ONLY the filtered memory block.";

    private static Note? Resolve(string pick, HashSet<string> offered, out bool viaFuzzy)
    {
        viaFuzzy = false;
        Note? note = Brain.GetNote(pick);
        if (note is not null)
            return note;

        List<string> tokens = Tokenize(pick);
        if (tokens.Count == 0)
            return null;

        SearchResult? best = Brain.Search(tokens, TOP_CANDIDATES)
            .FirstOrDefault(r => offered.Contains(r.Note.Name));
        if (best is null)
            return null;

        viaFuzzy = true;
        return best.Note;
    }

    // Never during the deciding step, to keep it cheap.
    internal static string Snippet(string content)
    {
        string line = content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(l => !l.TrimStart().StartsWith('#'))?.Trim() ?? string.Empty;
        return line.Length > SNIPPET_LENGTH ? line[..SNIPPET_LENGTH] + "…" : line;
    }

    private async Task<string> ExtractRelevant(Note note, string request, string transcript, CancellationToken ct, Func<string, string, string, Task<string>>? run = null)
    {
        try
        {
            if (run is not null)
                return await run(request, transcript, note.ToPrompt());
            Thread extractThread = new Thread(ThreadPipeline.Dialogue, $"extract:{Guid.NewGuid()}") { Internal = true };
            string prompt = ResolveTemplate("ExtractPrompt", "",
                ("request", request),
                ("transcript", transcript),
                ("note_content", note.ToPrompt()));
            return await Prompt(extractThread, prompt, new PromptOptions { Ct = ct, ThinkingBudget = EXTRACT_BUDGET });
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning(ex, "[Memory] extraction failed for '{Title}', falling back to full content", note.Title);
            return string.Empty;
        }
    }

    private static void WarnMissing(Note note) =>
        Shared.Logger.LogWarning("[Memory] note '{Title}' is in the index but its file is missing ({Path}) — skipping it and re-indexing.", note.Title, note.Path);

    private static int reindexing;

    // So recall carries on without waiting.
    private static void ReindexAfterMissing()
    {
        if (Interlocked.Exchange(ref reindexing, 1) == 1)
            return;
        _ = Task.Run(() =>
        {
            try { Brain.Index(); }
            catch (Exception ex) { Shared.Logger.LogWarning("[Memory] re-index after a missing note failed: {Err}", ex.Message); }
            finally { Interlocked.Exchange(ref reindexing, 0); }
        });
    }

    private static List<string> ParseSelection(string raw)
    {
        try
        {
            raw = raw.Trim();
            int start = raw.IndexOf('{');
            if (start >= 0)
                raw = raw[start..];
            using JsonDocument doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("select", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                return arr.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .ToList();
        }
        catch { }
        return [];
    }
}

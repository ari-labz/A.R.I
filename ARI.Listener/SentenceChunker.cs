using System.Text;

namespace ARI.Listener;

// Each chunk has to be made before the one ahead of it finishes playing, so they stay short and about the same size. One long
// chunk after a short one was the pause heard between her sentences.
internal sealed class SentenceChunker
{
    private const int MIN_SENTENCE_CHARS = 12;
    private const int MIN_CHUNK_CHARS = 60;
    private const int MAX_CHUNK_SENTENCES = 3;
    // A sentence longer than this is cut at its next clause.
    private const int LONG_SENTENCE_CHARS = 60;
    // The opening chunk ends at the first clause: for a first line, latency matters more than prosody.
    private const int MIN_FIRST_CLAUSE_CHARS = 20;
    // With no clause in sight, the opening chunk ends before a joining word: a voice can take over a second to make a longer one.
    private const int FIRST_CHUNK_SOFT_CHARS = 40;
    private static readonly System.Text.RegularExpressions.Regex joiningWord =
        new(@"\G\s(and|but|so|because|which|while|when|with|for|then|after|before|since|until|where)\s", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    // She sometimes writes a line as a transcript ("User: ..."), and the label was read out.
    private static readonly System.Text.RegularExpressions.Regex speakerLabel =
        new(@"^(?:[A-Z][A-Za-z]{1,14}): (?=\S)", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Compiled);
    private int chunksEmitted;

    private readonly Action<string> onSentence;
    private string full = "";
    private int emitted = 0;
    private readonly List<string> pendingSentences = [];

    public SentenceChunker(Action<string> onSentence) => this.onSentence = onSentence;

    public void Feed(string cumulative)
    {
        if (string.IsNullOrEmpty(cumulative))
            return;
        cumulative = speakerLabel.Replace(WithoutMarkers(cumulative), "");
        if (cumulative.Length < emitted)
        {
            full = "";
            emitted = 0;
            chunksEmitted = 0;
            pendingSentences.Clear();
        }
        full = cumulative;

        for (int i = emitted; i < full.Length; i++)
        {
            char c = full[i];
            bool opening = chunksEmitted == 0 && pendingSentences.Count == 0;
            bool clause = (opening || i - emitted >= LONG_SENTENCE_CHARS) && c is ',' or ';' or ':' or '—';
            bool join = opening && c == ' ' && i - emitted >= FIRST_CHUNK_SOFT_CHARS && joiningWord.IsMatch(full, i);
            if (c is not ('.' or '!' or '?' or '\n') && !clause && !join)
                continue;
            if (!join && (i + 1 >= full.Length || !char.IsWhiteSpace(full[i + 1])))
                continue;

            string candidate = full.Substring(emitted, i - emitted + 1).Trim();
            if (candidate.Length < (clause ? MIN_FIRST_CLAUSE_CHARS : MIN_SENTENCE_CHARS))
                continue;

            string clean = CleanMarkdown(candidate);
            if (clean.Length == 0)
            {
                emitted = i + 1;
                continue;
            }

            pendingSentences.Add(clean);
            emitted = i + 1;

            TryEmitChunk(force: false);
        }
    }

    // The screen's own markers (a failed tool, an image) travel in the text and were read aloud; one still arriving waits.
    // Code blocks belong on the screen too.
    private static string WithoutMarkers(string text)
    {
        if (text.Contains("```", StringComparison.Ordinal))
        {
            text = System.Text.RegularExpressions.Regex.Replace(text, @"```.*?```", " ", System.Text.RegularExpressions.RegexOptions.Singleline);
            int fence = text.IndexOf("```", StringComparison.Ordinal);
            if (fence >= 0)
                text = text[..fence];
        }
        if (!text.Contains("<!", StringComparison.Ordinal))
            return text;
        text = System.Text.RegularExpressions.Regex.Replace(text, @"<!--.*?-->", "", System.Text.RegularExpressions.RegexOptions.Singleline);
        int open = text.IndexOf("<!", StringComparison.Ordinal);
        return open < 0 ? text : text[..open];
    }

    /// <summary>Said straight away, ahead of anything still being written.</summary>
    public void SayNow(string text)
    {
        chunksEmitted++;
        onSentence(CleanMarkdown(text));
    }

    /// <summary>Nothing more has come for a moment. Whole sentences are said; half of one waits for its end.</summary>
    public void Paused()
    {
        if (full.Length > emitted && full.AsSpan().TrimEnd()[^1] is '.' or '!' or '?')
            Flush();
        else if (pendingSentences.Count > 0)
            TryEmitChunk(force: true);
    }

    public void Flush()
    {
        if (emitted < full.Length)
        {
            string rest = CleanMarkdown(full.Substring(emitted).Trim());
            // Not the space at the end: it can change once a tool has run, and the next sentence lost its first letter.
            emitted = Math.Max(emitted, full.TrimEnd().Length);
            if (rest.Length > 0)
                pendingSentences.Add(rest);
        }
        if (pendingSentences.Count > 0)
            TryEmitChunk(force: true);
    }

    private void TryEmitChunk(bool force)
    {
        int totalChars = 0;
        foreach (string sentence in pendingSentences)
            totalChars += sentence.Length;

        bool ready = force
            // The second has only the first one's second or so to be made in.
            || chunksEmitted <= 1
            || totalChars >= MIN_CHUNK_CHARS
            || pendingSentences.Count >= MAX_CHUNK_SENTENCES;

        if (!ready)
            return;

        string chunk = string.Join(" ", pendingSentences);
        pendingSentences.Clear();
        chunksEmitted++;
        onSentence(chunk);
    }

    private static string CleanMarkdown(string sentence)
    {
        StringBuilder sb = new StringBuilder(sentence.Length);
        foreach (char c in sentence)
        {
            if (c == '*' || c == '`' || c == '#')
                continue;
            if (char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.OtherSymbol
                or System.Globalization.UnicodeCategory.Surrogate) continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }
}

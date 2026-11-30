using System.Text;

namespace ARI.Listener;

// Two or three sentences per chunk give the synthesiser enough context to keep a natural tone.
internal sealed class SentenceChunker
{
    private const int MIN_SENTENCE_CHARS = 12;
    private const int MIN_CHUNK_CHARS = 80;
    private const int MAX_CHUNK_CHARS = 200;
    private const int MAX_CHUNK_SENTENCES = 4;
    // The opening chunk ends at the first clause: for a first line, latency matters more than prosody.
    private const int MIN_FIRST_CLAUSE_CHARS = 20;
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
            bool clause = chunksEmitted == 0 && pendingSentences.Count == 0 && c is ',' or ';' or ':' or '—';
            if (c is not ('.' or '!' or '?' or '\n') && !clause)
                continue;
            if (i + 1 >= full.Length || !char.IsWhiteSpace(full[i + 1]))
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

    public void Flush()
    {
        if (emitted < full.Length)
        {
            string rest = CleanMarkdown(full.Substring(emitted).Trim());
            emitted = full.Length;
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
            || chunksEmitted == 0
            || totalChars >= MAX_CHUNK_CHARS
            || (totalChars >= MIN_CHUNK_CHARS && pendingSentences.Count >= 2)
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

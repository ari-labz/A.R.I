using System.Net;
using System.Text.RegularExpressions;

namespace ARI.LLM;

// The sentences of a result page that mention the search's words. Reading the top few results here, at once, means a search
// answers from the pages themselves and she doesn't need a round of opening each one. Only the first result on each site is read,
// a few pages in all, and a page that asks to log in is skipped rather than read.
internal static class Passages
{
    internal const int PAGES = 3, PER_PAGE = 2, SENTENCE_CHARS = 280;
    // A result can be a film or a database dump; a page of text never needs this much.
    private const int MAX_PAGE_BYTES = 4 * 1024 * 1024;
    private static readonly TimeSpan timeout = TimeSpan.FromSeconds(8);
    private static readonly HttpClient http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = true }) { Timeout = timeout };
    private static readonly Regex sentenceEnd = new(@"(?<=[.!?])\s+", RegexOptions.Compiled);

    // Adds a passage to each of the first hits from different sites; the others keep their snippet.
    internal static async Task<List<BrowserSearch.Hit>> AddTo(List<BrowserSearch.Hit> hits, string query, CancellationToken ct)
    {
        string[] terms = BrowserSearch.Terms(query);
        if (terms.Length == 0 || hits.Count == 0)
            return hits;
        List<BrowserSearch.Hit> picked = hits.Where(h => !LoginGated(h.Url)).DistinctBy(h => Host(h.Url)).Take(PAGES).ToList();
        string[] passages = await Task.WhenAll(picked.Select(h => ReadPassage(h.Url, terms, ct)));
        Dictionary<string, string> byUrl = picked.Select((h, i) => (h.Url, passages[i])).ToDictionary(p => p.Url, p => p.Item2);
        return hits.Select(h => byUrl.TryGetValue(h.Url, out string? passage) && passage.Length > 0 ? h with { Passage = passage } : h).ToList();
    }

    private static async Task<string> ReadPassage(string url, string[] terms, CancellationToken ct)
    {
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, url);
            req.Headers.Add("Accept", "text/html,application/xhtml+xml,*/*;q=0.8");
            req.Headers.Add("User-Agent", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            req.Headers.Add("Accept-Language", "en-US,en;q=0.9");
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            using HttpResponseMessage resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (resp.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml" or "text/plain"))
                return "";
            if (!resp.IsSuccessStatusCode || LoginGated(resp.RequestMessage?.RequestUri?.AbsoluteUri ?? url))
                return "";
            await resp.Content.LoadIntoBufferAsync(MAX_PAGE_BYTES, limit.Token);
            string text = PageReader.Extract(await resp.Content.ReadAsStringAsync(limit.Token), url);
            return Best(text, terms);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ""; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return ""; }
    }

    // The sentences with the most of the search's words, in the order they appear in the page.
    internal static string Best(string text, string[] terms)
    {
        if (text.Length == 0)
            return "";
        string[] sentences = sentenceEnd.Split(Regex.Replace(text, @"\s+", " "));
        var scored = sentences.Select((s, i) => (Text: s, Index: i, Score: terms.Count(t => s.Contains(t, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Index).Take(PER_PAGE).OrderBy(x => x.Index).ToList();
        return string.Join(" … ", scored.Select(x => x.Text.Length > SENTENCE_CHARS ? x.Text[..SENTENCE_CHARS] + "…" : x.Text));
    }

    // Some sites answer with a login form for anyone without an account. Reading that gives nothing, so it's left alone.
    internal static bool LoginGated(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && u.Host.EndsWith("reddit.com", StringComparison.OrdinalIgnoreCase);

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri? u) ? u.Host : url;
}

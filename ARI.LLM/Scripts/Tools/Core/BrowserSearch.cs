using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ARI.Common;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;

namespace ARI.LLM;

// Searching the way a person does: a search engine's page, or the search box of one site.
// A page that asks for a human check is left alone; the person can pass it with a handover, and she never tries to get round it.
internal static class BrowserSearch
{
    private const int MAX_RESULTS = 8;
    private const int SETTLE_MS = 1_200;
    private const int BOX_TIMEOUT_MS = 8_000;
    // An engine that asked for a human check is left in peace for a while: asking again only keeps it wary.
    private static readonly TimeSpan restAfterCheck = TimeSpan.FromHours(1);

    private sealed record Engine(string Name, string Address);

    // Bing comes last: it always answers, but it matches loosely.
    private static readonly Engine[] engines =
    [
        new("DuckDuckGo", "https://duckduckgo.com/?q="),
        new("Brave", "https://search.brave.com/search?q="),
        new("Bing", "https://www.bing.com/search?q="),
    ];

    // Sites whose results page has a fixed address. Any other site is searched through its own search box.
    private static readonly Dictionary<string, string> siteSearches = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wikipedia.org"] = "https://en.wikipedia.org/w/index.php?fulltext=1&ns0=1&search=",
        ["github.com"] = "https://github.com/search?type=repositories&q=",
        ["stackoverflow.com"] = "https://stackoverflow.com/search?q=",
        ["arxiv.org"] = "https://arxiv.org/search/?searchtype=all&query=",
        ["pubmed.ncbi.nlm.nih.gov"] = "https://pubmed.ncbi.nlm.nih.gov/?term=",
        ["developer.mozilla.org"] = "https://developer.mozilla.org/en-US/search?q=",
        ["archive.org"] = "https://archive.org/search?query=",
        ["news.ycombinator.com"] = "https://hn.algolia.com/?q=",
        ["youtube.com"] = "https://www.youtube.com/results?search_query=",
    };

    private static readonly ConcurrentDictionary<string, DateTime> resting = new();

    internal sealed record Hit(string Title, string Url, string Snippet, string Passage = "");

    internal static async Task<string> Run(IPage page, string query, string site, CancellationToken ct, Func<Task<IPage>> newTab)
    {
        query = query.Trim();
        if (query.Length == 0)
            return "[Error: say what to search for in text.]";
        return site.Trim().Length > 0 ? await SearchSite(page, query, site.Trim(), ct) : await SearchWeb(page, query, ct, newTab);
    }

    /// <summary>The same search in her browser, when search_web came back with nothing. Null when that finds nothing either. A page
    /// she already has open is left as it is and the search gets one of its own: the first search left its page open, and every later one gave up.</summary>
    internal static async Task<string?> Instead(Thread thread, string? query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
            return null;
        bool pageOpen = BrowserHost.SessionOf(thread.Key)?.Page is not null;
        string searchPage = pageOpen ? $"{thread.Key}:search" : thread.Key;
        try
        {
            string found = await SearchWeb(await BrowserHost.PageFor(searchPage, create: true), query.Trim(), ct);
            return found.StartsWith(WebRoles.NO_RELEVANT_PREFIX, StringComparison.Ordinal) ? null : OutsideText.Mark("browser", found);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            Shared.Logger.LogInformation("[Browser] searching instead of search_web failed: {Error}", e.Message.Split('\n')[0]);
            return null;
        }
        finally
        {
            if (pageOpen)
                await BrowserHost.Close(searchPage);
        }
    }

    /// <summary>An engine the person has just answered the human check for can be asked again.</summary>
    internal static async Task Passed(IPage page)
    {
        Engine? engine = engines.FirstOrDefault(e => SameHost(e.Address, page.Url));
        if (engine is not null && !await AsksForHuman(page, null))
            resting.TryRemove(engine.Name, out _);
    }

    private static bool SameHost(string a, string b)
        => Uri.TryCreate(a, UriKind.Absolute, out Uri? x) && Uri.TryCreate(b, UriKind.Absolute, out Uri? y) && x.Host == y.Host;

    private static async Task<string> SearchWeb(IPage page, string query, CancellationToken ct, Func<Task<IPage>>? newTab = null)
    {
        // The first check that comes up is left open, so the person can answer it where it is.
        (IPage Page, string Engine)? check = null;
        List<string> tried = new();
        foreach (Engine engine in engines)
        {
            ct.ThrowIfCancellationRequested();
            if (resting.TryGetValue(engine.Name, out DateTime until) && until > DateTime.UtcNow)
            {
                tried.Add($"{engine.Name} (asked for a human check earlier)");
                continue;
            }
            try
            {
                string address = engine.Address + Uri.EscapeDataString(query);
                IResponse? response = await page.GoToAsync(address, WaitUntilNavigation.DOMContentLoaded);
                await Task.Delay(SETTLE_MS, ct);
                if (await AsksForHuman(page, response))
                {
                    resting[engine.Name] = DateTime.UtcNow + restAfterCheck;
                    tried.Add($"{engine.Name} (asked for a human check)");
                    if (check is null && newTab is not null)
                    {
                        check = (page, engine.Name);
                        page = await newTab();
                    }
                    continue;
                }
                List<Hit> hits = await Passages.AddTo(Relevant(await Collect(page, outsideOnly: true), query), query, ct);
                if (hits.Count > 0)
                    return Format($"Search results for \"{query}\" ({engine.Name}, in your browser):", hits, tried);
                tried.Add($"{engine.Name} (nothing relevant)");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                Shared.Logger.LogInformation("[Browser] {Engine} search failed: {Error}", engine.Name, e.Message.Split('\n')[0]);
                tried.Add($"{engine.Name} (didn't load)");
            }
        }
        // Most facts people ask about are there, and it welcomes readers.
        try
        {
            string wiki = await SearchSite(page, query, "wikipedia.org", ct);
            if (wiki.StartsWith("Results for", StringComparison.Ordinal))
                return $"The search engines gave nothing ({string.Join(", ", tried)}), so this is from Wikipedia only.\n\n{wiki}";
            tried.Add("Wikipedia (nothing relevant)");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { Shared.Logger.LogInformation("[Browser] Wikipedia search failed: {Error}", e.Message.Split('\n')[0]); }
        StringBuilder none = new();
        none.AppendLine($"{WebRoles.NO_RELEVANT_PREFIX} \"{query}\" in your browser. Tried: {string.Join(", ", tried)}.");
        none.Append("This says nothing about whether the thing exists. Next: search inside a site likely to have it (action search with url set to that site, such as a news site, a museum, the maker's site or the documentation), " +
                    "or open a likely page directly.");
        if (check is { } waiting)
            none.Append($" Better still, if the person is here: {waiting.Engine}'s human check is open in the browser at {waiting.Page.Url}. Open that address, use handover to ask them to answer it, then search again.");
        else if (tried.Any(t => t.Contains("human check")))
            none.Append($" Better still, if the person is here: open {engines[0].Address}{Uri.EscapeDataString(query)} and use handover to ask them to answer the human check, then search again.");
        return none.ToString();
    }

    private static async Task<string> SearchSite(IPage page, string query, string site, CancellationToken ct)
    {
        if (!Uri.TryCreate(site.Contains("://") ? site : "https://" + site, UriKind.Absolute, out Uri? home) || home.Scheme is not ("http" or "https"))
            return "[Error: url should be the site to search, such as wikipedia.org.]";
        string? direct = siteSearches.FirstOrDefault(s => home.Host.Equals(s.Key, StringComparison.OrdinalIgnoreCase)
                                                       || home.Host.EndsWith("." + s.Key, StringComparison.OrdinalIgnoreCase)).Value;
        // Another language's Wikipedia is searched on its own address.
        if (direct is not null && home.Host.EndsWith(".wikipedia.org", StringComparison.OrdinalIgnoreCase))
            direct = direct.Replace("en.wikipedia.org", home.Host.Replace("www.", "en.", StringComparison.OrdinalIgnoreCase));

        IResponse? response = await page.GoToAsync(direct is null ? home.AbsoluteUri : direct + Uri.EscapeDataString(query), WaitUntilNavigation.DOMContentLoaded);
        await Task.Delay(SETTLE_MS, ct);
        if (await AsksForHuman(page, response))
            return $"[{home.Host} wants a person to confirm they're human. Use handover if it really matters, or look somewhere else.]";
        if (direct is null && !await UseSearchBox(page, query, ct))
            return $"[Error: {home.Host} has no search box I could find. Use elements to look for one, or links to browse the site.]";

        List<Hit> hits = await Passages.AddTo(Relevant(await Collect(page, outsideOnly: false), query), query, ct);
        // A search that matches one thing exactly often goes straight to its page.
        return hits.Count > 0
            ? Format($"Results for \"{query}\" on {home.Host}:", hits, [])
            : $"{WebRoles.NO_RELEVANT_PREFIX} \"{query}\" as links on {home.Host}. The browser is now at {page.Url} — \"{await page.GetTitleAsync()}\". " +
              "It may have gone straight to the right page, so check with find or text.";
    }

    private static async Task<bool> UseSearchBox(IPage page, string query, CancellationToken ct)
    {
        const string FIND_BOX = @"() => {
            document.querySelectorAll('[data-ari-search]').forEach(e => e.removeAttribute('data-ari-search'));
            const words = i => [i.name, i.id, i.placeholder, i.getAttribute('aria-label')].join(' ');
            const box = [...document.querySelectorAll('input,textarea')].filter(i => i.getClientRects().length && !i.disabled && !i.readOnly
                && ['', 'text', 'search'].includes(i.getAttribute('type') || '')
                && (i.type === 'search' || /search|query|find|\bq\b/i.test(words(i))))[0];
            if (!box) return false;
            box.setAttribute('data-ari-search', '1');
            return true; }";
        const string OPEN_BOX = @"() => {
            const b = [...document.querySelectorAll('button,a,[role=button],summary')].filter(e => e.getClientRects().length
                && /\bsearch\b/i.test([(e.innerText || '').slice(0, 40), e.getAttribute('aria-label'), e.title].join(' ')))[0];
            if (!b) return false;
            b.click();
            return true; }";
        bool found = await page.EvaluateFunctionAsync<bool>(FIND_BOX);
        if (!found && await page.EvaluateFunctionAsync<bool>(OPEN_BOX))
        {
            await Task.Delay(SETTLE_MS, ct);
            found = await page.EvaluateFunctionAsync<bool>(FIND_BOX);
        }
        if (!found)
            return false;
        const string BOX = "[data-ari-search]";
        await page.EvaluateFunctionAsync("s => { const e = document.querySelector(s); e.focus(); e.value = ''; }", BOX);
        await page.TypeAsync(BOX, query);
        // Some sites load a new page, others only change this one.
        Task<IResponse> moved = page.WaitForNavigationAsync(new NavigationOptions { Timeout = BOX_TIMEOUT_MS, WaitUntil = [WaitUntilNavigation.DOMContentLoaded] });
        await page.Keyboard.PressAsync("Enter");
        try { await moved; }
        catch (Exception) { }
        await Task.Delay(SETTLE_MS, ct);
        return true;
    }

    private static readonly Regex humanCheck = new(
        @"unusual traffic|not a (ro)?bot|you(?:'|’)?re (?:a )?human|you are human|verify(?:ing)? you|captcha|automated queries|temporarily suspended|complete the following challenge|anonymized error code",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static async Task<bool> AsksForHuman(IPage page, IResponse? response)
    {
        if (response is { Status: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests })
            return true;
        string start = await page.EvaluateExpressionAsync<string>("(document.title + ' ' + (document.body ? document.body.innerText : '')).slice(0, 1500)");
        return LooksLikeHumanCheck(start);
    }

    // Only a short page counts: an article about captchas isn't one.
    internal static bool LooksLikeHumanCheck(string pageStart) => pageStart.Length < 1_400 && humanCheck.IsMatch(pageStart);

    private static async Task<List<Hit>> Collect(IPage page, bool outsideOnly)
    {
        const string COLLECT = @"(outsideOnly) => {
            const here = location.hostname.split('.').slice(-2).join('.'), out = [], seen = new Set();
            const root = document.querySelector('.mw-search-results') || document.querySelector('main,[role=main],#b_results,#results,#content') || document.body;
            const tidy = s => (s || '').replace(/\s+/g, ' ').trim();
            const skip = 'nav,header,footer,aside,[role=navigation]';
            for (const pass of [root.querySelectorAll('h1 a,h2 a,h3 a,h4 a,a h2,a h3,a h4,[data-testid=result-title-a]'), root.querySelectorAll('a[href]')]) {
                for (const e of pass) {
                    const a = e.closest('a');
                    if (!a || !/^https?:/.test(a.href) || !a.getClientRects().length || a.closest(skip) || seen.has(a.href)) continue;
                    const title = tidy(e.innerText).slice(0, 140);
                    if (title.length < 4) continue;
                    let box = a;
                    while (box.parentElement && box.parentElement !== root && tidy(box.innerText).length < title.length + 60) box = box.parentElement;
                    const all = tidy(box.innerText), snippet = all.length < 1200 ? all.replace(title, '').trim().slice(0, 260) : '';
                    seen.add(a.href);
                    out.push({ Title: title, Url: a.href, Snippet: snippet, Same: a.hostname.endsWith(here) });
                    if (out.length >= 80) break;
                }
                if (out.length >= 5) break;
            }
            return JSON.stringify(out); }";
        string json = await page.EvaluateFunctionAsync<string>(COLLECT, outsideOnly);
        List<Hit> hits = new();
        foreach (JsonElement e in JsonDocument.Parse(json).RootElement.EnumerateArray())
        {
            string raw = e.GetProperty("Url").GetString() ?? "", url = RealAddress(raw);
            // An engine's own links are menus and adverts; its results point elsewhere, sometimes through a forwarding address.
            if (outsideOnly && url == raw && e.GetProperty("Same").GetBoolean())
                continue;
            if (housekeeping.IsMatch(url))
                continue;
            hits.Add(new Hit(e.GetProperty("Title").GetString() ?? "", url, e.GetProperty("Snippet").GetString() ?? ""));
        }
        return hits.DistinctBy(h => h.Url).ToList();
    }

    // Links about running the site, not about the subject.
    private static readonly Regex housekeeping = new(@"redlink=1|action=edit|title=Special|/wiki/(Wikipedia|Special|Help|Talk|Draft):", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Engines wrap results in a forwarding address; she needs the page itself, to judge and cite it.
    internal static string RealAddress(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u))
            return url;
        string Query(string key) => u.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == key) is { } pair
            ? Uri.UnescapeDataString(pair[1]) : "";
        if (u.Host.EndsWith("duckduckgo.com") && u.AbsolutePath.StartsWith("/l/") && Query("uddg") is { Length: > 0 } ddg)
            return ddg;
        if (u.Host.EndsWith("bing.com") && u.AbsolutePath.StartsWith("/ck/") && Query("u") is { Length: > 2 } packed)
        {
            string b64 = packed[2..].Replace('-', '+').Replace('_', '/');
            try
            {
                string real = Encoding.UTF8.GetString(Convert.FromBase64String(b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=')));
                if (real.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return real;
            }
            catch (FormatException) { }
        }
        return url;
    }

    private static readonly HashSet<string> filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "are", "about", "at", "best", "by", "can", "did", "do", "does", "for", "from", "how", "in", "is", "it", "latest", "new", "of", "on", "or",
        "release", "that", "the", "this", "to", "vs", "was", "were", "what", "when", "where", "which", "who", "why", "with",
    };

    // Engines pad thin answers with pages about one common word, so a longer query has to match on at least two.
    // The words of a search that a result must mention; filler words are left out.
    internal static string[] Terms(string query)
        => Regex.Matches(query, @"[\p{L}\p{N}][\p{L}\p{N}.+#'-]*").Select(m => m.Value.Trim('.', '\'', '-'))
            .Where(t => t.Length > 1 && !filler.Contains(t) && !t.Contains(':')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static List<Hit> Relevant(List<Hit> hits, string query)
    {
        string[] terms = Terms(query);
        if (terms.Length == 0)
            return hits.Take(MAX_RESULTS).ToList();
        int needed = terms.Length >= 3 ? 2 : 1;
        return hits.Select(h => (Hit: h, Matches: terms.Count(t => $"{h.Title} {h.Url} {h.Snippet}".Contains(t, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Matches >= needed).Select(x => x.Hit).Take(MAX_RESULTS).ToList();
    }

    private static string Format(string heading, List<Hit> hits, List<string> tried)
    {
        StringBuilder sb = new();
        sb.AppendLine(heading).AppendLine();
        for (int i = 0; i < hits.Count; i++)
        {
            sb.AppendLine($"[{i + 1}] {hits[i].Title}").AppendLine($"    URL: {hits[i].Url}");
            if (hits[i].Snippet.Length > 0)
                sb.AppendLine($"    {hits[i].Snippet}");
            if (hits[i].Passage.Length > 0)
                sb.AppendLine($"    From the page: {hits[i].Passage}");
        }
        if (tried.Count > 0)
            sb.AppendLine().AppendLine($"(tried first: {string.Join(", ", tried)})");
        sb.AppendLine().Append("The \"From the page\" lines are read from the results themselves. Answer from them when they hold the fact, quoting the version or date as the page gives it. Otherwise open the best result (fetch_page, or the browser's action open) and use find. Snippets can be old or wrong. If you compare options or recommend one, link the page each came from.");
        return sb.ToString();
    }

    // The parts of a page around some words, so a long page doesn't have to be read whole.
    internal static string Find(string text, string wanted)
    {
        const int AROUND = 260, MAX_FOUND = 8;
        List<(int Start, int End)> spans = new();
        int total = 0;
        for (int at = text.IndexOf(wanted, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(wanted, at + wanted.Length, StringComparison.OrdinalIgnoreCase))
        {
            total++;
            int start = Math.Max(0, at - AROUND), end = Math.Min(text.Length, at + wanted.Length + AROUND);
            if (spans.Count > 0 && start <= spans[^1].End)
                spans[^1] = (spans[^1].Start, end);
            else if (spans.Count < MAX_FOUND)
                spans.Add((start, end));
        }
        if (total == 0)
            return "";
        return $"{total} match{(total == 1 ? "" : "es")} for \"{wanted}\":\n\n" + string.Join("\n\n", spans.Select(s => $"[at {s.Start:N0}] …{Regex.Replace(text[s.Start..s.End], @"\s+", " ").Trim()}…"));
    }
}

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using ARI.Common;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;
using PuppeteerSharp.Input;
using PuppeteerSharp.BrowserData;

namespace ARI.LLM;

public sealed record BrowserFinger(int Id, double X, double Y);
public sealed record BrowserTouch(string Type, double T, BrowserFinger[] Points);

internal static class BrowserHost
{
    private static IBrowser? browser;
    private static readonly SemaphoreSlim gate = new(1, 1);
    private static readonly HttpClient Fetcher = new() { Timeout = TimeSpan.FromMinutes(5) };
    private static readonly ConcurrentDictionary<string, Session> sessions = new();

    private const int DEFAULT_WIDTH = 1280;
    internal const int DEFAULT_HEIGHT = 900;
    private const double MAX_SCALE = 2;
    // Sharp enough to read small text, still small enough to send a few times a second.
    private const int SCREEN_QUALITY = 80;
    private const int MIN_WIDTH = 320;
    private const int MAX_WIDTH = 1920;
    private const int MIN_HEIGHT = 240;
    private const int MAX_HEIGHT = 1400;

    // Each open tab costs memory; past this the oldest goes back to being just an address.
    private const int MAX_TABS = 10;
    private const int MAX_READ = 40;

    internal sealed class Session
    {
        // Pages she read without opening them here. The person can open one from the tab strip.
        internal readonly List<string> Read = new();
        // Web searches share one tab, so results pages don't pile up.
        internal IPage? SearchTab;
        // The tab the person picked to look at; null follows hers. Kept apart so their looking around never moves her work.
        internal IPage? Viewed;
        // So picking a page again finds its tab, even if the site sent it to another address.
        internal readonly ConditionalWeakTable<IPage, Visit> Asked = new();
        // Pages told that a finger is used, and when the current touch began, so its speed is kept however late it arrives.
        internal readonly HashSet<IPage> TouchReady = new();
        internal double TouchStart;
        internal (DateTime At, bool SheIsWorking) PersonInput;
        internal IPage? Shown => Viewed is { IsClosed: false } v && Tabs.Contains(v) ? v : Page;
        internal readonly List<IPage> Tabs = new();
        internal int Active;
        // What the person is asked to do (login, captcha); null when nothing is waiting.
        internal string? Prompt;
        internal TaskCompletionSource? Handover;
        internal readonly List<(string Url, string Name, IPage Page)> Downloads = new();
        // Pop-ups are accepted so a page never hangs on one.
        internal string? LastDialog;
        internal ViewPortOptions Viewport = new() { Width = DEFAULT_WIDTH, Height = DEFAULT_HEIGHT };
        internal IPage? Page => Active >= 0 && Active < Tabs.Count ? Tabs[Active] : null;
    }

    // By default Ari has her own Chromium, apart from the person's browser.
    internal static string? ExecutablePath()
    {
        string? fromEnv = Environment.GetEnvironmentVariable("ARI_CHROME");
        return !string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv) ? fromEnv : null;
    }

    // A last resort when ARI's own Chromium can't be fetched.
    private static string? InstalledChrome() => new[]
    {
        "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "/Applications/Chromium.app/Contents/MacOS/Chromium",
        "/usr/bin/google-chrome", "/usr/bin/google-chrome-stable", "/usr/bin/chromium", "/usr/bin/chromium-browser", "/snap/bin/chromium",
        @"C:\Program Files\Google\Chrome\Application\chrome.exe", @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
    }.FirstOrDefault(File.Exists);

    private static async Task<string> FindBrowser()
    {
        if (ExecutablePath() is { } chosen)
            return chosen;
        BrowserFetcher fetcher = new(new BrowserFetcherOptions { Path = Path.Combine(Paths.AppData, "Browser") });
        foreach (InstalledBrowser? have in fetcher.GetInstalledBrowsers())
            if (File.Exists(have.GetExecutablePath()))
                return have.GetExecutablePath();
        try
        {
            Shared.Logger.LogInformation("[Browser] Getting ARI's own Chromium (one time: about 150 MB to download, about 550 MB on disk)…");
            string exe = (await fetcher.DownloadAsync()).GetExecutablePath();
            Shared.Logger.LogInformation("[Browser] Chromium ready at {Path}.", exe);
            return exe;
        }
        catch (Exception e)
        {
            Shared.Logger.LogWarning(e, "[Browser] Couldn't download Chromium.");
            if (InstalledChrome() is { } fallback)
            {
                Shared.Logger.LogInformation("[Browser] Using the Chrome installed at {Path} instead.", fallback);
                return fallback;
            }
            throw new InvalidOperationException("The browser isn't set up yet: ARI couldn't download its own Chromium (check the internet connection and try again) and there's no Chrome on this machine to use instead.");
        }
    }

    private static async Task<IBrowser> Launch()
    {
        if (browser is { IsConnected: true })
            return browser;
        string exe = await FindBrowser();
        browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            Headless = true, ExecutablePath = exe,
            // So a site the person logs her into stays logged in across conversations.
            UserDataDir = Path.Combine(Paths.AppData, "Browser", "profile"),
            Args = new[] { "--no-sandbox", "--disable-dev-shm-usage", "--hide-scrollbars", "--window-size=1280,900" },
            DefaultViewport = new ViewPortOptions { Width = 1280, Height = 900 },
        });
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { browser?.CloseAsync().Wait(2000); } catch { } };
        return browser;
    }

    internal static async Task<List<string>> CollectDownloads(string conversation, string folder)
    {
        List<string> saved = new();
        if (SessionOf(conversation) is not { } s)
            return saved;
        for (int wait = 0; wait < 6; wait++)
        {
            lock (s.Downloads)
                if (s.Downloads.Count > 0)
                    break;
            await Task.Delay(400);
        }
        (string Url, string Name, IPage Page)[] items;
        lock (s.Downloads)
        {
            items = s.Downloads.ToArray();
            s.Downloads.Clear();
        }
        foreach ((string Url, string Name, IPage Page) d in items)
        {
            try
            {
                using HttpRequestMessage req = new(HttpMethod.Get, d.Url);
                CookieParam[] cookies = await d.Page.GetCookiesAsync(d.Url);
                if (cookies.Length > 0)
                    req.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}")));
                using HttpResponseMessage res = await Fetcher.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                if (!res.IsSuccessStatusCode)
                    continue;
                string name = string.IsNullOrWhiteSpace(d.Name) ? Path.GetFileName(new Uri(d.Url).LocalPath) : d.Name;
                name = Path.GetFileName(string.IsNullOrWhiteSpace(name) ? "download" : name);
                string target = Path.Combine(folder, name);
                for (int n = 2; File.Exists(target); n++)
                    target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
                await using (FileStream fs = File.Create(target)) await res.Content.CopyToAsync(fs);
                saved.Add(Path.GetFileName(target));
            }
            catch (Exception e) { Shared.Logger.LogWarning(e, "[Browser] Couldn't fetch the download {Url}", d.Url); }
        }
        return saved;
    }

    internal static async Task<IPage> PageFor(string conversation, bool create)
    {
        await gate.WaitAsync();
        try
        {
            Session session = sessions.GetOrAdd(conversation, _ => new Session());
            DropClosed(session);
            if (session.Page is { } existing)
                return existing;
            if (!create)
                throw new InvalidOperationException("No page is open. Use action \"open\" with a url first.");
            return await NewTab(session);
        }
        finally { gate.Release(); }
    }

    // Removing a tab before hers must not move her to another one.
    private static void DropClosed(Session session)
    {
        IPage? hers = session.Page;
        session.Tabs.RemoveAll(t => t.IsClosed);
        int at = hers is null ? -1 : session.Tabs.IndexOf(hers);
        session.Active = at >= 0 ? at : Math.Clamp(session.Active, 0, Math.Max(0, session.Tabs.Count - 1));
    }

    /// <summary>Lists an address among the pages she has looked at in this conversation.</summary>
    internal static void Remember(string conversation, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u) || u.Scheme is not ("http" or "https"))
            return;
        List<string> read = sessions.GetOrAdd(conversation, _ => new Session()).Read;
        lock (read)
        {
            read.Remove(url);
            read.Add(url);
            if (read.Count > MAX_READ)
                read.RemoveAt(0);
        }
    }

    internal static string[] ReadPages(Session session)
    {
        lock (session.Read)
            return session.Read.Except(session.Tabs.Select(t => t.Url)).ToArray();
    }

    internal static void Forget(string conversation, string url)
    {
        if (!sessions.TryGetValue(conversation, out Session? s))
            return;
        lock (s.Read)
            s.Read.RemoveAll(u => u == url);
    }

    // Every site gets a tab of its own, so the person can go back over what she looked at. A page she is building is
    // opened again and again while she checks it, so it keeps one tab.
    internal static async Task<IPage> TabFor(string conversation, Uri address)
    {
        await gate.WaitAsync();
        try
        {
            Session session = sessions.GetOrAdd(conversation, _ => new Session());
            DropClosed(session);
            bool Same(IPage t) => Uri.TryCreate(t.Url, UriKind.Absolute, out Uri? at)
                && (at.AbsoluteUri == address.AbsoluteUri || (address.IsLoopback && at.IsLoopback && at.Scheme == address.Scheme && at.Port == address.Port));
            int open = session.Tabs.FindIndex(t => t.Url == "about:blank" || Same(t));
            if (open < 0)
                return await NewTab(session);
            session.Active = open;
            return session.Tabs[open];
        }
        finally { gate.Release(); }
    }

    internal static async Task<IPage> SearchTab(string conversation)
    {
        await gate.WaitAsync();
        try
        {
            Session session = sessions.GetOrAdd(conversation, _ => new Session());
            DropClosed(session);
            int open = session.SearchTab is { } s ? session.Tabs.IndexOf(s) : -1;
            if (open < 0)
                return session.SearchTab = session.Page is { Url: "about:blank" } blank ? blank : await NewTab(session);
            session.Active = open;
            return session.Tabs[open];
        }
        finally { gate.Release(); }
    }

    // Leaves the old one as it is, with a human check on it for the person to answer.
    internal static Task<IPage> FreshSearchTab(string conversation)
    {
        if (SessionOf(conversation) is { } s)
            s.SearchTab = null;
        return SearchTab(conversation);
    }

    /// <summary>Shows the person another tab. Hers stays where it is while she is working, and moves along with them otherwise,
    /// so "this page" means the same to both.</summary>
    internal static async Task<bool> Show(string conversation, int index, string id, string url, bool sheIsWorking)
    {
        Uri? address = Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && u.Scheme is "http" or "https" ? u : null;
        // Her browser may be closed by now, or never opened if she only read pages; an address opens it.
        Session? s = SessionOf(conversation) ?? (address is null ? null : sessions.GetOrAdd(conversation, _ => new Session()));
        if (s is null)
            return false;
        await gate.WaitAsync();
        try
        {
            DropClosed(s);
            index = IndexOf(s, index, id);
            IPage? hers = s.Page, wanted = index >= 0 && index < s.Tabs.Count ? s.Tabs[index] : address is null ? null : s.Tabs.Find(t => IsAt(s, t, address));
            if (wanted is null)
            {
                if (address is null)
                    return false;
                wanted = await NewTab(s);
                if (hers is not null)
                    s.Active = s.Tabs.IndexOf(hers);
                s.Asked.AddOrUpdate(wanted, new Visit(address.AbsoluteUri));
                _ = Load(s, wanted, url);
            }
            if (!sheIsWorking)
                s.Active = s.Tabs.IndexOf(wanted);
            s.Viewed = wanted == s.Page ? null : wanted;
            return true;
        }
        finally { gate.Release(); }
    }

    // The address a tab was opened for, and where the site sent it.
    internal sealed record Visit(string Asked, string? Landed = null);

    private static bool IsAt(Session s, IPage tab, Uri address)
        => tab.Url == address.AbsoluteUri
        || (s.Asked.TryGetValue(tab, out Visit? v) && v.Asked == address.AbsoluteUri && (v.Landed is null || v.Landed == tab.Url));

    private static async Task Load(Session s, IPage tab, string url)
    {
        try
        {
            await tab.GoToAsync(url, WaitUntilNavigation.DOMContentLoaded);
            s.Asked.AddOrUpdate(tab, new Visit(new Uri(url).AbsoluteUri, tab.Url));
        }
        catch (Exception e)
        {
            // Forgotten, so picking it again tries again.
            s.Asked.Remove(tab);
            Shared.Logger.LogDebug(e, "[Browser] Couldn't open a page she read.");
        }
    }

    // Tabs move up as others close, so a list the person has had open for a while names them by id.
    private static int IndexOf(Session s, int index, string id) => id.Length == 0 ? index : s.Tabs.FindIndex(t => t.MainFrame.Id == id);

    internal static async Task<bool> CloseTabAt(string conversation, int index, string id)
    {
        if (SessionOf(conversation) is not { } s)
            return false;
        await gate.WaitAsync();
        try
        {
            DropClosed(s);
            index = IndexOf(s, index, id);
            if (index < 0 || index >= s.Tabs.Count)
                return false;
            if (s.Tabs.Count == 1)
            {
                await Close(conversation);
                return true;
            }
            try { await s.Tabs[index].CloseAsync(); } catch { }
            DropClosed(s);
            return true;
        }
        finally { gate.Release(); }
    }

    internal sealed record TabInfo(string Id, string Url, string Title, bool Shown, bool Hers);

    private static readonly TimeSpan TITLE_WAIT = TimeSpan.FromSeconds(1), PICTURE_WAIT = TimeSpan.FromSeconds(5);
    // Seen a few centimetres wide, so it can be rougher than the live picture.
    private const int PICTURE_QUALITY = 40;

    internal static async Task<TabInfo[]> OpenTabs(string conversation)
    {
        if (SessionOf(conversation) is not { } s)
            return [];
        return await Task.WhenAll(s.Tabs.Where(t => !t.IsClosed).ToArray().Select(async t =>
        {
            string title = "";
            // A page that is busy or still loading has no answer yet.
            try { title = await t.GetTitleAsync().WaitAsync(TITLE_WAIT); } catch { }
            return new TabInfo(t.MainFrame.Id, t.Url, title, t == s.Shown, t == s.Page);
        }));
    }

    /// <summary>A picture of any open tab, taken without bringing it to the front, so the one being watched stays there.</summary>
    internal static async Task<byte[]?> Picture(string conversation, string id)
    {
        if (SessionOf(conversation)?.Tabs.ToArray().FirstOrDefault(t => !t.IsClosed && t.MainFrame.Id == id) is not { } tab)
            return null;
        JsonElement? shot = await tab.Client.SendAsync("Page.captureScreenshot", new { format = "jpeg", quality = PICTURE_QUALITY }).WaitAsync(PICTURE_WAIT);
        return shot?.GetProperty("data").GetBytesFromBase64();
    }

    private static async Task<IPage> NewTab(Session session)
    {
        while (session.Tabs.Count >= MAX_TABS && session.Tabs.FirstOrDefault(t => t != session.Page && t != session.Viewed && t != session.SearchTab) is { } oldest)
        {
            lock (session.Read)
                session.Read.Add(oldest.Url);
            session.Tabs.Remove(oldest);
            try { await oldest.CloseAsync(); } catch { }
        }
        IPage page = await (await Launch()).NewPageAsync();
        await SetUp(session, page);
        session.Tabs.Add(page);
        session.Active = session.Tabs.Count - 1;
        return page;
    }

    private const int PERSON_OPENED_MS = 5000;

    // A link or button that opens a new tab. It is listed with the others, and shown if it was the person who pressed it.
    private static async Task Adopt(Session session, IPage opener, IPage page)
    {
        await gate.WaitAsync();
        try
        {
            // The same new tab can be reported twice, as two objects for one page.
            if (page.IsClosed || session.Tabs.Any(t => t.MainFrame.Id == page.MainFrame.Id))
                return;
            await SetUp(session, page);
            IPage? hers = session.Page;
            session.Tabs.Insert(session.Tabs.IndexOf(opener) + 1, page);
            session.Active = hers is null ? 0 : session.Tabs.IndexOf(hers);
            if ((DateTime.UtcNow - session.PersonInput.At).TotalMilliseconds > PERSON_OPENED_MS)
                return;
            if (!session.PersonInput.SheIsWorking)
                session.Active = session.Tabs.IndexOf(page);
            session.Viewed = page == session.Page ? null : page;
        }
        catch (Exception e) { Shared.Logger.LogWarning(e, "[Browser] Couldn't list a tab a page opened."); }
        finally { gate.Release(); }
    }

    private static async Task SetUp(Session session, IPage page)
    {
        page.DefaultTimeout = 30_000;
        page.DefaultNavigationTimeout = 30_000;
        // Chrome's own downloader stalls in a headless profile.
        try { await page.Client.SendAsync("Page.setDownloadBehavior", new { behavior = "deny" }); } catch { }
        page.Client.MessageReceived += (_, e) =>
        {
            if (e.MessageID != "Page.downloadWillBegin")
                return;
            string url = e.MessageData.GetProperty("url").GetString() ?? "", name = e.MessageData.TryGetProperty("suggestedFilename", out JsonElement n) ? n.GetString() ?? "" : "";
            lock (session.Downloads)
                session.Downloads.Add((url, name, page));
        };
        page.Dialog += async (_, e) =>
        {
            session.LastDialog = $"{e.Dialog.DialogType}: {e.Dialog.Message}";
            try { await e.Dialog.Accept(); }
            catch { }
        };
        page.Popup += (_, e) => _ = Adopt(session, page, e.PopupPage);
        await page.SetViewportAsync(session.Viewport);
    }

    internal static Session? SessionOf(string conversation) => sessions.TryGetValue(conversation, out Session? s) && s.Tabs.Any(t => !t.IsClosed) ? s : null;

    internal static async Task<IPage> OpenTab(string conversation)
    {
        await gate.WaitAsync();
        try { return await NewTab(sessions.GetOrAdd(conversation, _ => new Session())); }
        finally { gate.Release(); }
    }

    internal static async Task CloseTab(string conversation)
    {
        if (SessionOf(conversation) is not { } s || s.Page is not { } p)
            return;
        try { await p.CloseAsync(); } catch { }
        DropClosed(s);
    }

    // So the picture fills the pane without scaling.
    // The scale matches the viewer's screen, so text stays sharp on a high-density display.
    internal static async Task Resize(string conversation, int width, int height, double scale = 1)
    {
        if (SessionOf(conversation) is not { } session)
            return;
        session.Viewport = new ViewPortOptions
        {
            Width = Math.Clamp(width, MIN_WIDTH, MAX_WIDTH),
            Height = Math.Clamp(height, MIN_HEIGHT, MAX_HEIGHT),
            DeviceScaleFactor = Math.Clamp(scale, 1, MAX_SCALE),
        };
        foreach (IPage tab in session.Tabs.Where(t => !t.IsClosed))
            await tab.SetViewportAsync(session.Viewport);
        // A phone's keyboard makes the pane shorter, which could leave the box being typed in out of sight.
        if (session.Shown is { } page && await IsTyping(page))
            await page.EvaluateExpressionAsync("document.activeElement.scrollIntoView({ block: 'nearest' })");
    }

    // A box inside another site's frame (a login, a payment form) only shows as the frame from outside, so each frame is asked.
    private static async Task<bool> IsTyping(IPage page)
    {
        const string FOCUS = """
            (() => {
                let e = document.activeElement;
                while (e?.shadowRoot?.activeElement) e = e.shadowRoot.activeElement;
                if (!e) return "";
                if (e.tagName === "IFRAME") return "frame";
                const buttons = ["button", "submit", "reset", "checkbox", "radio", "range", "color", "file", "image"];
                return e.isContentEditable || e.tagName === "TEXTAREA" || (e.tagName === "INPUT" && !buttons.includes(e.type)) ? "text" : "";
            })()
            """;
        try
        {
            string focus = await page.EvaluateExpressionAsync<string>(FOCUS);
            if (focus != "frame")
                return focus == "text";
            foreach (IFrame frame in page.Frames.Where(f => f != page.MainFrame))
                if (await frame.EvaluateExpressionAsync<string>(FOCUS) == "text")
                    return true;
        }
        // The click opened another page, so there is nothing to type in yet.
        catch (PuppeteerException) { }
        return false;
    }

    // Chrome sends a frame whenever the page changes, so the pane moves at the page's own pace instead of a poll's.
    private const int TAB_CHECK_MS = 300;

    // onPage gets the address and the boxes in view whenever they change; null for a viewer that doesn't need them.
    internal static async Task Stream(string conversation, Func<byte[], Task> onFrame, Func<string, Task>? onPage, CancellationToken ct)
    {
        if (SessionOf(conversation)?.Shown is not { } page)
            return;
        // Chrome only draws the tab in front.
        await page.BringToFrontAsync();
        ICDPSession cdp = page.Client;
        // Only the newest frames matter; a slow connection skips the ones it can't keep up with.
        Channel<byte[]> frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest });
        void OnMessage(object? sender, MessageEventArgs e)
        {
            if (e.MessageID != "Page.screencastFrame")
                return;
            JsonElement frame = (JsonElement)e.MessageData;
            frames.Writer.TryWrite(Convert.FromBase64String(frame.GetProperty("data").GetString() ?? ""));
            _ = cdp.SendAsync("Page.screencastFrameAck", new { sessionId = frame.GetProperty("sessionId").GetInt32() });
        }
        cdp.MessageReceived += OnMessage;
        bool watching = false;
        try
        {
            await Watch(page, 1);
            watching = true;
            // Another tab is shown now, so the client reconnects to that one. A page that never changes sends no frames, so
            // this can't wait for the next frame to find out.
            string told = "";
            Task<string>? reading = null;
            while (SessionOf(conversation)?.Shown == page)
            {
                // Read beside the frames, so a slow page never holds the picture up.
                if (onPage is not null && reading is null)
                    reading = PageState(page);
                if (onPage is not null && reading is { IsCompleted: true })
                {
                    string now = await reading;
                    if (now.Length > 0 && now != told)
                        await onPage(told = now);
                    reading = Task.Delay(TAB_CHECK_MS, ct).ContinueWith(_ => PageState(page), ct).Unwrap();
                }
                using CancellationTokenSource look = CancellationTokenSource.CreateLinkedTokenSource(ct);
                look.CancelAfter(TAB_CHECK_MS);
                try { await onFrame(await frames.Reader.ReadAsync(look.Token)); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            cdp.MessageReceived -= OnMessage;
            if (watching)
                await Watch(page, -1);
        }
    }

    // Chrome sends one set of frames per page, shared by everyone watching it. A viewer that reconnects arrives before its old
    // connection has ended, and two devices can watch at once, so only the last to leave turns the frames off.
    private static readonly Dictionary<IPage, int> watchers = new();
    private static readonly SemaphoreSlim watchGate = new(1, 1);

    private static async Task Watch(IPage page, int change)
    {
        await watchGate.WaitAsync();
        try
        {
            int before = watchers.GetValueOrDefault(page), now = before + change;
            if (before == 0)
                await page.Client.SendAsync("Page.startScreencast", new { format = "jpeg", quality = SCREEN_QUALITY });
            if (now > 0)
            {
                watchers[page] = now;
                return;
            }
            watchers.Remove(page);
            try { await page.Client.SendAsync("Page.stopScreencast"); }
            // The page was closed, and its frames with it.
            catch (PuppeteerException) { }
        }
        finally { watchGate.Release(); }
    }

    // What can be typed in or chosen from, and where it is on screen, as shares of the picture. A phone only brings up its
    // keyboard or its picker during the tap itself, so it has to know what is under the finger before the tap is sent on.
    private const string FIELDS = """
        (() => {
            const kept = window[Symbol.for("ari.fields")] ??= { next: 1, ids: new WeakMap(), byId: new Map() };
            const buttons = ["button", "submit", "reset", "checkbox", "radio", "range", "file", "image", "hidden"];
            const pickers = ["date", "time", "month", "week", "datetime-local", "color"];
            const kinds = ["email", "number", "tel", "url", "search", "password"];
            const v = window === top && window.visualViewport || { offsetLeft: 0, offsetTop: 0, scale: 1 };
            const found = [];
            const look = root => {
                for (const e of root.querySelectorAll("*")) {
                    if (e.shadowRoot) look(e.shadowRoot);
                    const tag = e.tagName;
                    if (tag !== "INPUT" && tag !== "TEXTAREA" && tag !== "SELECT" && !(e.isContentEditable && !e.parentElement?.isContentEditable)) continue;
                    if (e.disabled || tag === "INPUT" && buttons.includes(e.type)) continue;
                    const kind = tag === "SELECT" ? "select" : tag === "INPUT" && pickers.includes(e.type) ? e.type
                        : kinds.includes(e.inputMode) ? e.inputMode : tag === "INPUT" && kinds.includes(e.type) ? e.type
                        : e.inputMode === "numeric" || e.inputMode === "decimal" ? "number" : tag === "INPUT" ? "text" : "lines";
                    const picks = kind === "select" || pickers.includes(kind);
                    for (const part of picks ? [e] : [e, ...(e.labels ?? [])]) {
                        const r = part.getBoundingClientRect();
                        const x = (r.left - v.offsetLeft) * v.scale, y = (r.top - v.offsetTop) * v.scale, w = r.width * v.scale, h = r.height * v.scale;
                        if (w < 4 || h < 4 || x + w < 0 || y + h < 0 || x > innerWidth || y > innerHeight) continue;
                        const over = part.getRootNode().elementFromPoint(Math.min(innerWidth - 1, Math.max(0, r.left + r.width / 2)), Math.min(innerHeight - 1, Math.max(0, r.top + r.height / 2)));
                        if (over && over !== part && !part.contains(over) && !part.parentElement?.contains(over)) continue;
                        if (!kept.ids.has(e)) { kept.ids.set(e, kept.next); kept.byId.set(kept.next++, new WeakRef(e)); }
                        found.push({ id: String(kept.ids.get(e)), x, y, w, h, kind, ...(picks ? { value: kind === "select" ? "" : e.value } : {}),
                            ...(kind === "select" ? { many: e.multiple, options: [...e.options].slice(0, 500).map(o => ({ t: o.label || o.text, on: o.selected, off: o.disabled || !!o.parentElement?.disabled })) } : {}) });
                    }
                    if (found.length >= 80) return;
                }
            };
            look(document);
            return JSON.stringify(found);
        })()
        """;

    private sealed record FieldOption(string T, bool On, bool Off);
    private sealed record Field(string Id, double X, double Y, double W, double H, string Kind, string? Value = null, bool Many = false, FieldOption[]? Options = null);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private static async Task<string> PageState(IPage page)
    {
        List<Field> fields = new();
        try
        {
            foreach (IFrame frame in page.Frames)
            {
                try
                {
                    double left = 0, top = 0;
                    bool seen = true;
                    for (IFrame f = frame; f.ParentFrame is not null && seen; f = f.ParentFrame)
                    {
                        await using IElementHandle holder = await f.FrameElementAsync();
                        double[] at = await holder.EvaluateFunctionAsync<double[]>("e => { const r = e.getBoundingClientRect(); return [r.left + e.clientLeft, r.top + e.clientTop, r.width, r.height]; }");
                        left += at[0];
                        top += at[1];
                        seen = at[2] > 4 && at[3] > 4;
                    }
                    if (!seen)
                        continue;
                    Field[] here = JsonSerializer.Deserialize<Field[]>(await frame.EvaluateExpressionAsync<string>(FIELDS), Web) ?? [];
                    double wide = page.Viewport.Width, high = page.Viewport.Height;
                    fields.AddRange(here.Select(f => f with { Id = $"{frame.Id}:{f.Id}", X = Math.Round((f.X + left) / wide, 4), Y = Math.Round((f.Y + top) / high, 4), W = Math.Round(f.W / wide, 4), H = Math.Round(f.H / high, 4) }));
                }
                // The frame went away or is still loading.
                catch (Exception e) when (e is PuppeteerException or JsonException) { }
            }
            return JsonSerializer.Serialize(new { url = page.Url, fields }, Web);
        }
        catch (Exception e)
        {
            Shared.Logger.LogDebug(e, "[Browser] Couldn't read the boxes on the page.");
            return "";
        }
    }

    /// <summary>Sets a dropdown or a date from the phone's own picker, which stands in for Chrome's: that one is never in the picture.</summary>
    internal static async Task Choose(string conversation, string field, string value, int[] options)
    {
        const string CHOOSE = """
            (id, value, options) => {
                const e = window[Symbol.for("ari.fields")]?.byId.get(id)?.deref();
                if (!e) return false;
                if (e.tagName === "SELECT") [...e.options].forEach((o, i) => { o.selected = options.includes(i); });
                else Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(e, value);
                e.dispatchEvent(new Event("input", { bubbles: true }));
                e.dispatchEvent(new Event("change", { bubbles: true }));
                return true;
            }
            """;
        int cut = field.LastIndexOf(':');
        IFrame? frame = cut < 0 ? null : SessionOf(conversation)?.Shown?.Frames.FirstOrDefault(f => f.Id == field[..cut]);
        if (frame is null || !int.TryParse(field[(cut + 1)..], out int id) || !await frame.EvaluateFunctionAsync<bool>(CHOOSE, id, value, options))
            throw new InvalidOperationException("That box isn't on the page any more.");
    }

    // Fingers go to the page as fingers, so Chrome itself decides what is a tap, a scroll, a fling or a pinch. T is the
    // phone's clock in milliseconds: moves arrive in bunches, and Chrome works out a fling's speed from the times.
    internal static async Task<bool> Fingers(string conversation, BrowserTouch[] touches, bool tap, bool sheIsWorking)
    {
        if (SessionOf(conversation) is not { Shown: { } page } session)
            throw new InvalidOperationException("No page is open.");
        session.PersonInput = (DateTime.UtcNow, sheIsWorking);
        if (session.TouchReady.Add(page))
            await page.Client.SendAsync("Emulation.setTouchEmulationEnabled", new { enabled = true, maxTouchPoints = 5 });
        foreach (BrowserTouch t in touches)
        {
            double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (t.Type == "touchStart" && t.Points.Length == 1)
                session.TouchStart = now - t.T;
            await page.Client.SendAsync("Input.dispatchTouchEvent", new
            {
                type = t.Type,
                touchPoints = t.Points.Select(p => new { id = p.Id, x = Math.Clamp(p.X, 0, 1) * session.Viewport.Width, y = Math.Clamp(p.Y, 0, 1) * session.Viewport.Height }).ToArray(),
                timestamp = Math.Min(now, session.TouchStart + t.T) / 1000,
            });
        }
        return tap && await TypingSoon(page);
    }

    private const int FOCUS_CHECKS = 4, FOCUS_CHECK_MS = 50;

    // The page only moves its cursor a moment after the finger lifts.
    private static async Task<bool> TypingSoon(IPage page)
    {
        for (int i = 0; i < FOCUS_CHECKS; i++)
        {
            await Task.Delay(FOCUS_CHECK_MS);
            if (await IsTyping(page))
                return true;
        }
        return false;
    }

    internal static async Task<(byte[] Jpeg, string Url, string Title)?> Snapshot(string conversation)
    {
        if (SessionOf(conversation)?.Shown is not { } page)
            return null;
        byte[] jpeg = await page.ScreenshotDataAsync(new ScreenshotOptions { Type = ScreenshotType.Jpeg, Quality = SCREEN_QUALITY });
        return (jpeg, page.Url, await page.GetTitleAsync());
    }

    // x and y are shares of the picture (0 to 1): the live frames and the screenshots differ in size, so pixels would miss.
    // Returns whether the page is now waiting for typing, so a phone knows when to bring up its keyboard, and the text
    // selected in it, so the person can copy it on their own machine.
    internal static async Task<(bool Typing, string Selected)> Input(string conversation, string kind, double x, double y, string text, double deltaY, int count, bool sheIsWorking)
    {
        if (SessionOf(conversation) is not { Shown: { } page } session)
            throw new InvalidOperationException("No page is open.");
        session.PersonInput = (DateTime.UtcNow, sheIsWorking);
        x = Math.Clamp(x, 0, 1) * session.Viewport.Width;
        y = Math.Clamp(y, 0, 1) * session.Viewport.Height;
        switch (kind)
        {
            case "click": await page.Mouse.ClickAsync((decimal)x, (decimal)y);
            break;
            // A mouse is passed on press by press, so dragging selects text and moves sliders as it does in any browser.
            case "down": await page.Mouse.MoveAsync((decimal)x, (decimal)y);
            await page.Mouse.DownAsync(new ClickOptions { Count = Math.Clamp(count, 1, 3) });
            break;
            case "move": await page.Mouse.MoveAsync((decimal)x, (decimal)y);
            break;
            case "up": await page.Mouse.MoveAsync((decimal)x, (decimal)y);
            await page.Mouse.UpAsync(new ClickOptions { Count = Math.Clamp(count, 1, 3) });
            break;
            case "selectAll": await SelectAll(page);
            break;
            case "type": await page.Keyboard.TypeAsync(text);
            break;
            case "key": await page.Keyboard.PressAsync(text);
            break;
            case "scroll": await page.Mouse.MoveAsync((decimal)x, (decimal)y);
            await page.Mouse.WheelAsync(0, (decimal)deltaY);
            break;
            case "navigate": await page.GoToAsync(AddressFor(text), WaitUntilNavigation.DOMContentLoaded);
            break;
            case "back": await page.GoBackAsync(new NavigationOptions { WaitUntil = [WaitUntilNavigation.DOMContentLoaded] });
            break;
            case "reload": await page.ReloadAsync(new ReloadOptions { WaitUntil = [WaitUntilNavigation.DOMContentLoaded] });
            break;
            default: throw new ArgumentException($"unknown input {kind}");
        }
        // Enter often sends the form, and the keyboard goes away with it.
        bool typing = kind == "click" ? await IsTyping(page) : kind == "key" && text is "Enter" or "Tab" && await TypingSoon(page);
        return (typing, kind is "up" or "selectAll" ? await SelectedText(page) : "");
    }

    // As in any address bar: a full address, a bare one, or words to search for. Bing, because it answers without a human check.
    internal static string AddressFor(string typed)
    {
        typed = typed.Trim();
        if (Uri.TryCreate(typed, UriKind.Absolute, out Uri? full) && full.Scheme is "http" or "https")
            return typed;
        bool local = Regex.IsMatch(typed, @"^(localhost|127\.0\.0\.1)(:\d+)?(/|$)", RegexOptions.IgnoreCase);
        if (local || Regex.IsMatch(typed, @"^[\p{L}\p{N}-]+(\.[\p{L}\p{N}-]+)*\.\p{L}{2,}(:\d+)?([/?#]\S*)?$"))
            return (local ? "http://" : "https://") + typed;
        return "https://www.bing.com/search?q=" + Uri.EscapeDataString(typed);
    }

    private static async Task SelectAll(IPage page)
    {
        const string ALL = "(() => { const e = document.activeElement; if (e && e.select) e.select(); else document.execCommand('selectAll'); })()";
        await page.EvaluateExpressionAsync(ALL);
    }

    private const int MAX_COPY = 100_000;

    private static async Task<string> SelectedText(IPage page)
    {
        // A password is never handed back.
        const string SELECTED = """
            (() => {
                const e = document.activeElement;
                if (e && (e.tagName === "TEXTAREA" || (e.tagName === "INPUT" && e.type !== "password")) && e.selectionEnd > e.selectionStart)
                    return e.value.slice(e.selectionStart, e.selectionEnd);
                return String(getSelection() ?? "");
            })()
            """;
        foreach (IFrame frame in page.Frames)
        {
            try
            {
                if (await frame.EvaluateExpressionAsync<string>(SELECTED) is { Length: > 0 } text)
                    return text.Length > MAX_COPY ? text[..MAX_COPY] : text;
            }
            // The click opened another page.
            catch (PuppeteerException) { }
        }
        return "";
    }

    internal static async Task<bool> WaitForPerson(string conversation, string prompt, CancellationToken ct)
    {
        if (SessionOf(conversation) is not { } s)
            throw new InvalidOperationException("No page is open. Use action \"open\" with a url first.");
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Prompt = prompt;
        s.Viewed = null;
        s.Handover = tcs;
        try
        {
            await tcs.Task.WaitAsync(TimeSpan.FromMinutes(15), ct);
            return true;
        }
        catch (TimeoutException) { return false; }
        finally
        {
            s.Prompt = null;
            s.Handover = null;
        }
    }

    internal static bool FinishHandover(string conversation)
    {
        if (!sessions.TryGetValue(conversation, out Session? s) || s.Handover is not { } h)
            return false;
        h.TrySetResult();
        return true;
    }

    // A throwaway page never disturbs the page a conversation is on.
    internal static async Task<byte[]> PdfFromHtml(string html)
    {
        IPage page;
        await gate.WaitAsync();
        try { page = await (await Launch()).NewPageAsync(); } finally { gate.Release(); }
        try
        {
            await page.SetContentAsync(html);
            return await page.PdfDataAsync(new PdfOptions { Format = PuppeteerSharp.Media.PaperFormat.A4, PrintBackground = true,
                MarginOptions = new PuppeteerSharp.Media.MarginOptions { Top = "18mm", Bottom = "18mm", Left = "18mm", Right = "18mm" } });
        }
        finally { try { await page.CloseAsync(); } catch { } }
    }

    internal static async Task<List<string>> CheckHtml(string html)
    {
        List<string> errors = new();
        IPage page;
        await gate.WaitAsync();
        try { page = await (await Launch()).NewPageAsync(); } finally { gate.Release(); }
        try
        {
            page.PageError += (_, e) => errors.Add(e.Message.Split('\n')[0]);
            page.Console += (_, e) => { if (e.Message.Type == ConsoleType.Error && !e.Message.Text.Contains("Failed to load resource")) errors.Add(e.Message.Text.Split('\n')[0]); };
            page.RequestFailed += (_, e) => errors.Add($"couldn't load {e.Request.Url}");
            await page.SetContentAsync(html, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.Load }, Timeout = 15_000 });
            await Task.Delay(1500);
            if (await page.EvaluateExpressionAsync<int>("document.body ? document.body.innerText.trim().length + document.querySelectorAll('canvas,svg,img,table,input,button').length : 0") == 0)
                errors.Add("the page shows nothing");
        }
        catch (Exception e) { errors.Add(e.Message.Split('\n')[0]); }
        finally { try { await page.CloseAsync(); } catch { } }
        return errors.Distinct().Take(6).ToList();
    }

    // So an animation can be captured at exact moments.
    private const string VIRTUAL_CLOCK = """
        () => {
          let now = 0, ids = 0; const start = Date.now(), rafs = new Map(), timers = [], born = new WeakMap();
          performance.now = () => now; Date.now = () => start + now;
          window.requestAnimationFrame = cb => { rafs.set(++ids, cb); return ids; };
          window.cancelAnimationFrame = id => rafs.delete(id);
          const add = (cb, ms, every, args) => { const id = ++ids; timers.push({ id, at: now + (+ms || 0), every, cb: () => typeof cb === 'function' && cb(...args) }); return id; };
          window.setTimeout  = (cb, ms, ...a) => add(cb, ms, 0, a);
          window.setInterval = (cb, ms, ...a) => add(cb, ms, Math.max(1, +ms || 1), a);
          window.clearTimeout = window.clearInterval = id => { const i = timers.findIndex(t => t.id === id); if (i >= 0) timers.splice(i, 1); };
          const settle = () => { for (const a of document.getAnimations()) { if (!born.has(a)) born.set(a, now); try { a.pause(); a.currentTime = Math.max(0, now - born.get(a)); } catch {} } };
          window.__ariSeek = target => {
            settle();
            while (now < target) {
              now = Math.min(target, now + 16);
              timers.sort((a, b) => a.at - b.at);
              while (timers.length && timers[0].at <= now) { const t = timers.shift(); try { t.cb(); } catch {} if (t.every) { t.at += t.every; timers.push(t); } }
              const due = [...rafs.values()]; rafs.clear(); for (const cb of due) try { cb(now); } catch {}
              settle();
            }
          };
        }
        """;

    internal static async Task<(byte[] Sheet, List<string> Errors)> RenderFrames(string html, IReadOnlyList<int> times, int width, int height)
    {
        List<string> errors = new();
        IPage page;
        await gate.WaitAsync();
        try { page = await (await Launch()).NewPageAsync(); } finally { gate.Release(); }
        try
        {
            page.PageError += (_, e) => errors.Add(e.Message.Split('\n')[0]);
            await page.SetViewportAsync(new ViewPortOptions { Width = width, Height = height });
            // The clock must survive, so the document is written into rather than reloaded.
            string clock = $"<script>({VIRTUAL_CLOCK})()</script>";
            Match head = Regex.Match(html, @"<head[^>]*>|<html[^>]*>", RegexOptions.IgnoreCase);
            html = head.Success ? html.Insert(head.Index + head.Length, clock) : clock + html;
            await page.SetContentAsync(html, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.Load }, Timeout = 15_000 });
            List<string> shots = new();
            foreach (int t in times)
            {
                await page.EvaluateFunctionAsync("t => window.__ariSeek(t)", t);
                shots.Add(await page.ScreenshotBase64Async(new ScreenshotOptions { Type = ScreenshotType.Png }));
            }

            return (await Sheet(page, shots, times.Select((t, i) => $"#{i + 1} · {t} ms").ToList(), width), errors.Distinct().Take(6).ToList());
        }
        finally { try { await page.CloseAsync(); } catch { } }
    }

    private static async Task<byte[]> Sheet(IPage page, List<string> shots, List<string> labels, int width)
    {
        int columns = shots.Count <= 4 ? shots.Count : shots.Count <= 9 ? 3 : 4;
        int cell = Math.Min(width, 1600 / columns);
        StringBuilder sheet = new($"<body style=\"margin:0;padding:12px;background:#101618;font:12px system-ui;color:#cadde2;display:grid;grid-template-columns:repeat({columns},{cell}px);gap:12px\">");
        for (int i = 0; i < shots.Count; i++)
            sheet.Append($"<figure style=\"margin:0\"><img src=\"data:image/png;base64,{shots[i]}\" style=\"width:{cell}px;display:block;border:1px solid #33464d\"><figcaption style=\"padding-top:4px\">{System.Net.WebUtility.HtmlEncode(labels[i])}</figcaption></figure>");
        await page.SetViewportAsync(new ViewPortOptions { Width = columns * (cell + 12) + 12, Height = 200 });
        await page.SetContentAsync(sheet + "</body>");
        return await page.ScreenshotDataAsync(new ScreenshotOptions { Type = ScreenshotType.Png, FullPage = true });
    }

    private const string MODEL_VIEWER = """
        <!doctype html><html><body style="margin:0;background:#2a3439">
        <script type="importmap">{"imports":{"three":"https://cdn.jsdelivr.net/npm/three@0.160.0/build/three.module.js","three/addons/":"https://cdn.jsdelivr.net/npm/three@0.160.0/examples/jsm/"}}</script>
        <script type="module">
        import * as THREE from 'three';
        import { GLTFLoader } from 'three/addons/loaders/GLTFLoader.js';
        import { OBJLoader } from 'three/addons/loaders/OBJLoader.js';
        import { STLLoader } from 'three/addons/loaders/STLLoader.js';
        import { FBXLoader } from 'three/addons/loaders/FBXLoader.js';
        const renderer = new THREE.WebGLRenderer({ antialias: true, preserveDrawingBuffer: true });
        renderer.setSize(innerWidth, innerHeight); document.body.appendChild(renderer.domElement);
        const scene = new THREE.Scene(); scene.background = new THREE.Color(0x2a3439);
        scene.add(new THREE.HemisphereLight(0xffffff, 0x445566, 1.6));
        const sun = new THREE.DirectionalLight(0xffffff, 1.8); sun.position.set(3, 5, 4); scene.add(sun);
        const camera = new THREE.PerspectiveCamera(40, innerWidth / innerHeight, 0.01, 10000);
        let model, centre = new THREE.Vector3(), radius = 1, materials = [];
        window.__load = async (b64, kind) => {
          const bytes = Uint8Array.from(atob(b64), c => c.charCodeAt(0)).buffer;
          if (kind === 'glb' || kind === 'gltf')
              model = (await new Promise((ok, no) => new GLTFLoader().parse(bytes, '', ok, no))).scene;
          else if (kind === 'obj')
              model = new OBJLoader().parse(new TextDecoder().decode(bytes));
          else if (kind === 'fbx')
              model = new FBXLoader().parse(bytes, '');
          else if (kind === 'stl') model = new THREE.Mesh(new STLLoader().parse(bytes), new THREE.MeshStandardMaterial({ color: 0xcadde2 }));
          scene.add(model);
          let triangles = 0, meshes = 0;
          model.traverse(o => { if (o.isMesh) { meshes++; const g = o.geometry; triangles += (g.index ? g.index.count : g.attributes.position.count) / 3;
            (Array.isArray(o.material) ? o.material : [o.material]).forEach(m => materials.push(m)); if (o.material && o.material.isMeshBasicMaterial === false && !o.material.map && kind === 'obj') o.material = new THREE.MeshStandardMaterial({ color: 0xcadde2 }); } });
          const box = new THREE.Box3().setFromObject(model); const size = box.getSize(new THREE.Vector3());
          const sphere = box.getBoundingSphere(new THREE.Sphere()); centre = sphere.center; radius = sphere.radius || 1;
          return { meshes, triangles: Math.round(triangles), size: [size.x, size.y, size.z].map(v => +v.toFixed(3)) };
        };
        window.__view = (yaw, pitch, wire) => {
          materials.forEach(m => { if (m) m.wireframe = !!wire; });
          const d = radius / Math.sin(THREE.MathUtils.degToRad(camera.fov / 2)) * 1.1, y = THREE.MathUtils.degToRad(yaw), p = THREE.MathUtils.degToRad(pitch);
          camera.position.set(centre.x + d * Math.cos(p) * Math.sin(y), centre.y + d * Math.sin(p), centre.z + d * Math.cos(p) * Math.cos(y));
          camera.lookAt(centre); renderer.render(scene, camera);
        };
        window.__ready = true;
        </script></body></html>
        """;

    internal static async Task<(byte[]? Sheet, string Facts, List<string> Errors)> RenderModel(byte[] model, string kind, IReadOnlyList<(int Yaw, int Pitch, string Label)> views, bool wireframe, int size)
    {
        List<string> errors = new();
        IPage page;
        await gate.WaitAsync();
        try { page = await (await Launch()).NewPageAsync(); } finally { gate.Release(); }
        try
        {
            page.PageError += (_, e) => errors.Add(e.Message.Split('\n')[0]);
            await page.SetViewportAsync(new ViewPortOptions { Width = size, Height = size });
            await page.SetContentAsync(MODEL_VIEWER, new NavigationOptions { WaitUntil = new[] { WaitUntilNavigation.Networkidle0 }, Timeout = 30_000 });
            await page.WaitForFunctionAsync("() => window.__ready === true", new WaitForFunctionOptions { Timeout = 20_000 });
            JsonElement facts = await page.EvaluateFunctionAsync<JsonElement>("(b, k) => window.__load(b, k)", Convert.ToBase64String(model), kind);
            List<string> shots = new();
            foreach ((int yaw, int pitch, _) in views)
            {
                await page.EvaluateFunctionAsync("(y, p, w) => window.__view(y, p, w)", yaw, pitch, wireframe);
                shots.Add(await page.ScreenshotBase64Async(new ScreenshotOptions { Type = ScreenshotType.Png }));
            }
            return (await Sheet(page, shots, views.Select(v => v.Label).ToList(), size), facts.GetRawText(), errors.Distinct().Take(6).ToList());
        }
        catch (Exception e)
        {
            errors.Add(e.Message.Split('\n')[0]);
            return (null, "", errors.Distinct().Take(6).ToList());
        }
        finally { try { await page.CloseAsync(); } catch { } }
    }

    internal static async Task Close(string conversation)
    {
        if (!sessions.TryRemove(conversation, out Session? s))
            return;
        s.Handover?.TrySetResult();
        foreach (IPage p in s.Tabs) try { await p.CloseAsync(); } catch { }
    }
}

internal sealed class BrowserTool : Tool
{
    private readonly Thread thread;
    internal BrowserTool(Thread thread) => this.thread = thread;

    private const int TEXT_CHARS = 12_000;

    private static async Task<string> PageText(IPage page) => (await page.EvaluateExpressionAsync<string>("document.body ? document.body.innerText : ''")).Trim();

    internal override string Name => "browser";
    internal override object Schema => new
    {
        type = "function",
        function = new
        {
            name        = "browser",
            description = "Use a real web browser: search the web, look things up inside a site, open a page, SEE it with a screenshot, read its text, click things, type into forms, scroll. " +
                          "Use it to find information, to look at how a website actually appears, to use pages that need JavaScript, or to check a site you built. " +
                          "To find something out: search (text = what to look for) gives results with addresses; add url to search inside one site (wikipedia.org, github.com, a shop, a forum). Then open the best result (each site opens in its own tab), " +
                          "find (text = a word or phrase) to jump to the fact, or text to read the page. If one route finds nothing, try another site or follow links. If search_web is there it is quicker for a plain web search; " +
                          "use this when it is missing, blocked or finds too little, or when one site is the right place to look. " +
                          "Actions: search (text, and url for one site), find (text), open (url), screenshot, text (start = where to carry on in a long page), click (selector or the visible text of the thing), type (selector, text), press (key), scroll (direction), " +
                          "eval (a JavaScript expression), back, links, elements, select, upload (a file from your working folder), wait, tabs, new_tab, switch (tab number), close. elements lists everything clickable or typeable on the page as numbered refs; then click or type with selector ref:3.  A screenshot comes back as an image you can look at. For plain reading, fetch_page is quicker. " +
                          "The person can watch the page live in their chat window and use it themselves. When a page needs them (logging in, a code, a human check), open it, then call this same browser tool with action \"handover\" and text saying what to do (it is an action of browser, not a separate tool). It waits until they press Done, and you carry on logged in. Never ask for a password in chat, and never type a name, password or code for the person yourself: hand over instead.",
            parameters  = new
            {
                type       = "object",
                properties = new
                {
                    action    = new { type = "string", description = "search, find, open, screenshot, text, click, type, press, scroll, eval, back, links, elements, select, upload (a file from your working folder), wait, tabs, new_tab, switch, handover or close.", @enum = new[] { "search", "find", "open", "screenshot", "text", "click", "type", "press", "scroll", "eval", "back", "links", "elements", "select", "upload", "wait", "tabs", "new_tab", "switch", "handover", "close" } },
                    url       = new { type = "string", description = "For open: the address. For search: leave out to search the web, or give a site (wikipedia.org) to search inside it. Use http://localhost:PORT for something running on this machine, or file:///full/path/page.html for an HTML file you made." },
                    selector  = new { type = "string", description = "For click and type: a CSS selector, or text:Some visible words to click an element by its text, or ref:N for item N from the elements action." },
                    text      = new { type = "string", description = "For search: what to look for, short and literal. For the latest of something, leave the year out: a guessed one brings back old pages. For find: the word or phrase to look for on the open page. For type: what to type. For press: a key like Enter or Tab. For eval: the JavaScript expression. For handover: what the person should do. For upload: the file name in your working folder (selector = the file input). For wait: a CSS selector to wait for, or milliseconds. For switch: the tab number." },
                    direction = new { type = "string", description = "For scroll: down, up, top or bottom." },
                    start     = new { type = "integer", description = "For text: the character to carry on from, when the last part said there was more." },
                    width     = new { type = "integer", description = "For open and screenshot: how wide the window should be in pixels, to see a page the way a phone (390) or a desktop (1280) shows it. It stays that way until you change it." },
                    full_page = new { type = "string", description = "For screenshot: true to capture the whole page, not just what's on screen." },
                },
                required = new[] { "action" }
            }
        }
    };

    internal override Func<string, string>? DisplayAfter => args =>
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(args) ? "{}" : args);
            JsonElement r = doc.RootElement;
            string A(string k) => r.TryGetProperty(k, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            string action = A("action").ToLowerInvariant();
            string target = A("text").Length > 0 ? A("text") : A("selector");
            if (target.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
                target = "an item";
            if (target.Length > 40)
                target = target[..40] + "…";
            string label = action switch
            {
                "close" => "",
                "search" => $"searched {(A("url").Length > 0 ? A("url").Replace("https://", "").TrimEnd('/') : "the web")} for {target}",
                "find" => $"looked for {target} on the page",
                "open" or "new_tab" => Uri.TryCreate(A("url"), UriKind.Absolute, out Uri? u) ? (u.IsFile ? $"opened {Path.GetFileName(u.LocalPath)}" : $"opened {u.Host}{(u.AbsolutePath.Length > 1 ? u.AbsolutePath : "")}") : "opened a page",
                "screenshot" => "looked at the page",
                "text" or "links" or "elements" => "read the page",
                "click" => target.Length > 0 ? $"clicked {target}" : "clicked",
                "type" or "select" or "upload" => "filled in a form",
                "press" => $"pressed {A("key")}".TrimEnd(),
                "scroll" => "scrolled",
                "eval" => "ran a script on the page",
                "wait" => "waited for the page",
                "back" => "went back",
                "tabs" or "switch" => "switched tabs",
                "handover" or "ask_user" => "asked you to take over",
                _ => action,
            };
            return label.Length == 0 ? "" : $"\n<!--ari-browser: {ToolCallParser.EscapeLabel(label)}-->";
        }
        catch { return ""; }
    };

    internal override async Task<ToolResult> Execute(string argsJson)
    {
        if (!thread.IsAdminChat)
            return "Only the owner, chatting in the app, can use the browser.";
        JsonElement root = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement;
        string Arg(string k) => root.TryGetProperty(k, out JsonElement v) && v.ValueKind != JsonValueKind.Null ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText()) : "";
        string action = Arg("action").ToLowerInvariant();
        string Sel() => Arg("selector") is var sl && sl.StartsWith("ref:", StringComparison.OrdinalIgnoreCase) ? $"[data-ari-ref=\"{sl[4..].Trim()}\"]" : Arg("selector");

        try
        {
            if (action == "close")
            {
                await BrowserHost.Close(thread.Key);
                return "Browser closed.";
            }
            if (action == "new_tab")
            {
                IPage tab = await BrowserHost.OpenTab(thread.Key);
                if (Arg("url") is { Length: > 0 } nu)
                {
                    if (!Uri.TryCreate(nu, UriKind.Absolute, out Uri? tu) || tu.Scheme is not ("http" or "https" or "file"))
                        return "[Error: give a full address starting with http://, https:// or file://.]";
                    await tab.GoToAsync(nu, WaitUntilNavigation.Load);
                }
                return $"Opened a new tab ({BrowserHost.SessionOf(thread.Key)!.Tabs.Count} open).";
            }
            if (action is "open" or "screenshot" && int.TryParse(Arg("width"), out int windowWidth))
            {
                await BrowserHost.PageFor(thread.Key, create: true);
                await BrowserHost.Resize(thread.Key, windowWidth, BrowserHost.DEFAULT_HEIGHT);
            }
            if (action is "tabs" or "switch")
            {
                BrowserHost.Session? ss = BrowserHost.SessionOf(thread.Key);
                if (ss is null)
                    return "No page is open.";
                if (action == "switch")
                {
                    if (!int.TryParse(Arg("text"), out int n) || n < 1 || n > ss.Tabs.Count)
                        return $"[Error: give a tab number from 1 to {ss.Tabs.Count}.]";
                    ss.Active = n - 1;
                }
                return string.Join("\n", ss.Tabs.Select((t, i) => $"{(i == ss.Active ? "*" : " ")} {i + 1}. {t.Url}"));
            }
            IPage page = action switch
            {
                "open" when Uri.TryCreate(Arg("url"), UriKind.Absolute, out Uri? to) && (to.Scheme is "http" or "https" || (to.IsFile && File.Exists(to.LocalPath))) => await BrowserHost.TabFor(thread.Key, to),
                "search" => await BrowserHost.SearchTab(thread.Key),
                _ => await BrowserHost.PageFor(thread.Key, create: action == "open"),
            };
            string folder = thread.FilesystemRoot is { Length: > 0 } fr ? fr : Paths.ScratchpadDir(thread.Key);
            async Task<string> After(string said)
            {
                if (action is "click" or "press")
                {
                    List<string> got = await BrowserHost.CollectDownloads(thread.Key, Directory.CreateDirectory(folder).FullName);
                    if (got.Count > 0)
                        said += $" Downloaded into your working folder: {string.Join(", ", got)}.";
                }
                if (BrowserHost.SessionOf(thread.Key) is { LastDialog: { } d } ss)
                {
                    said += $" A pop-up appeared and was accepted ({d}).";
                    ss.LastDialog = null;
                }
                return said;
            }
            switch (action)
            {
                case "open":
                {
                    string url = Arg("url");
                    if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u) || u.Scheme is not ("http" or "https" or "file"))
                        return "[Error: give a full address starting with http://, https:// or file://.]";
                    if (u.Scheme == "file" && !File.Exists(u.LocalPath))
                        return $"[Error: there is no file at {u.LocalPath}.]";
                    IResponse? resp = await page.GoToAsync(url, WaitUntilNavigation.Load);
                    return $"Opened {page.Url} — \"{await page.GetTitleAsync()}\" (HTTP {(int?)resp?.Status}). Take a screenshot to see it, or use text to read it.";
                }
                case "search":
                    if (thread.SearchesSpent)
                        return "[You've searched enough for this reply. Read what you have found, then answer.]";
                    return await BrowserSearch.Run(page, Arg("text"), Arg("url"), thread.Ct, () => BrowserHost.FreshSearchTab(thread.Key));
                case "find":
                {
                    string wanted = Arg("text").Trim();
                    if (wanted.Length == 0)
                        return "[Error: say which word or phrase to find in text.]";
                    string found = BrowserSearch.Find(await PageText(page), wanted);
                    return found.Length > 0 ? $"{page.Url}\n{found}\n\nTo read more around one, use text with start set to its number."
                                            : $"\"{wanted}\" isn't on {page.Url}. Try a shorter word, read it with text, or look at another page.";
                }
                case "screenshot":
                {
                    byte[] png = await page.ScreenshotDataAsync(new ScreenshotOptions { Type = ScreenshotType.Png, FullPage = Arg("full_page").Equals("true", StringComparison.OrdinalIgnoreCase) });
                    if (png.Length > 18 * 1024 * 1024)
                        return "[Error: that screenshot is too large. Try without full_page.]";
                    return ToolResult.AsImage(png, "image/png", $"Screenshot of {page.Url} (\"{await page.GetTitleAsync()}\").");
                }
                case "text":
                {
                    string text = await PageText(page);
                    int from = int.TryParse(Arg("start"), out int st) ? Math.Clamp(st, 0, text.Length) : 0;
                    int to = Math.Min(text.Length, from + TEXT_CHARS);
                    string head = $"{page.Url} — \"{await page.GetTitleAsync()}\"\n\n";
                    if (text.Length == 0)
                        return head + "(the page has no visible text)";
                    if (from >= text.Length)
                        return head + "(that is past the end of the page)";
                    return head + text[from..to] + (to < text.Length ? $"\n… [{text.Length - to:N0} more characters: text with start {to} carries on, or find looks for a word]" : "");
                }
                case "links":
                {
                    string json = await page.EvaluateExpressionAsync<string>("JSON.stringify([...document.querySelectorAll('a[href]')].slice(0,60).map(a => (a.innerText||'').trim().slice(0,60) + ' → ' + a.href))");
                    return string.Join("\n", JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>()) is { Length: > 0 } s ? s : "(no links)";
                }
                case "click":
                {
                    string sel = Sel();
                    if (sel.StartsWith("text:", StringComparison.OrdinalIgnoreCase))
                    {
                        string words = sel[5..].Trim();
                        bool hit = await page.EvaluateFunctionAsync<bool>(@"(words) => {
                            const els = [...document.querySelectorAll('a,button,input[type=button],input[type=submit],[role=button],[onclick],label,li,span,div')];
                            const m = els.filter(e => (e.innerText || e.value || '').trim().toLowerCase().includes(words.toLowerCase()) && e.offsetParent !== null)
                                         .sort((a, b) => (a.innerText||'').length - (b.innerText||'').length)[0];
                            if (!m)
                                return false; m.click(); return true; }", words);
                        if (!hit)
                            return $"[Error: nothing on the page shows the text \"{words}\".]";
                    }
                    else
                        await page.ClickAsync(sel);
                    await Task.Delay(600);
                    return await After($"Clicked. Now at {page.Url} — \"{await page.GetTitleAsync()}\".");
                }
                case "type":
                    await page.TypeAsync(Sel(), Arg("text"));
                    return "Typed.";
                case "upload":
                {
                    string file = Path.GetFullPath(Path.IsPathRooted(Arg("text")) ? Arg("text") : Path.Combine(folder, Arg("text")));
                    if (!file.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar) || !File.Exists(file))
                        return $"[Error: there is no file {Arg("text")} in your working folder.]";
                    IElementHandle? input = await page.QuerySelectorAsync(Sel());
                    if (input is null)
                        return "[Error: no file input matches that selector. Use elements to find it.]";
                    await input.UploadFileAsync(file);
                    return $"Attached {Path.GetFileName(file)}.";
                }
                case "select":
                {
                    string[] chosen = await page.SelectAsync(Sel(), Arg("text"));
                    return chosen.Length > 0 ? $"Selected {Arg("text")}." : $"[Error: no option with the value \"{Arg("text")}\" there. Use eval to list the options.]";
                }
                case "elements":
                {
                    string json = await page.EvaluateExpressionAsync<string>(@"(() => {
                        document.querySelectorAll('[data-ari-ref]').forEach(e => e.removeAttribute('data-ari-ref'));
                        const sel = 'a[href],button,input,select,textarea,summary,[role=button],[role=link],[role=tab],[role=menuitem],[role=checkbox],[onclick],[contenteditable=true]';
                        const out = [];
                        let n = 0;
                        for (const e of document.querySelectorAll(sel)) {
                            const r = e.getBoundingClientRect();
                            const st = getComputedStyle(e);
                            if (r.width < 2 || r.height < 2 || st.visibility === 'hidden' || st.display === 'none' || e.disabled)
                                continue;
                            n++;
                            e.setAttribute('data-ari-ref', n);
                            const tag = e.tagName.toLowerCase(), type = e.getAttribute('type') || '';
                            const label = (e.innerText || e.value || e.getAttribute('aria-label') || e.placeholder || e.title || e.name || e.alt || '').trim().replace(/\s+/g, ' ').slice(0, 70);
                            const kind = tag === 'a' ? 'link' : tag === 'input' ? (type || 'text') + ' field' : tag === 'textarea' ? 'text area' : tag === 'select' ? 'dropdown' : tag;
                            out.push(n + ' [' + kind + '] ' + label + (tag === 'a' && e.href ? ' → ' + e.href.slice(0, 80) : '') + (e.checked ? ' (checked)' : '') + (tag === 'input' && type !== 'password' && e.value && type !== 'submit' && type !== 'button' ? ' = ' + e.value.slice(0, 40) : ''));
                            if (n >= 80)
                                break;
                        }
                        return JSON.stringify(out); })()");
                    string[] items = JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>();
                    return items.Length == 0 ? "(nothing clickable or typeable on this page)" : $"{page.Url}\n" + string.Join("\n", items) + "\nUse selector ref:N with click, type or select.";
                }
                case "press":
                    await page.Keyboard.PressAsync(Arg("text"));
                    await Task.Delay(400);
                    return await After($"Pressed {Arg("text")}. Now at {page.Url}.");
                case "scroll":
                {
                    string d = Arg("direction").ToLowerInvariant();
                    await page.EvaluateExpressionAsync(d switch { "up" => "window.scrollBy(0, -window.innerHeight*0.8)", "top" => "window.scrollTo(0,0)", "bottom" => "window.scrollTo(0, document.body.scrollHeight)", _ => "window.scrollBy(0, window.innerHeight*0.8)" });
                    return $"Scrolled {(d.Length == 0 ? "down" : d)}.";
                }
                case "eval":
                {
                    JsonElement r = await page.EvaluateExpressionAsync<JsonElement>(Arg("text"));
                    string s = r.ValueKind == JsonValueKind.Undefined ? "undefined" : r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : r.GetRawText();
                    return s.Length > 8000 ? s[..8000] + "…" : s;
                }
                case "wait":
                {
                    string w = Arg("text");
                    if (int.TryParse(w, out int ms))
                        await Task.Delay(Math.Clamp(ms, 0, 30_000));
                    else
                        await page.WaitForSelectorAsync(w, new WaitForSelectorOptions { Timeout = 15_000 });
                    return $"Waited. Now at {page.Url} — \"{await page.GetTitleAsync()}\".";
                }
                case "handover": case "ask_user":
                {
                    string ask = Arg("text").Trim();
                    if (ask.Length == 0)
                        return "[Error: say what the person should do in text.]";
                    bool done = await BrowserHost.WaitForPerson(thread.Key, ask, thread.Ct);
                    if (done)
                        await BrowserSearch.Passed(page);
                    return done ? $"The person has finished. The page is now at {page.Url} — \"{await page.GetTitleAsync()}\". Take a screenshot or read the text to continue."
                                : "[The person didn't respond in 15 minutes. Tell them you're ready when they are, and stop.]";
                }
                case "back":
                    await page.GoBackAsync();
                    return $"Went back to {page.Url}.";
                default:
                    return $"[Error: unknown action \"{action}\".]";
            }
        }
        catch (InvalidOperationException e) { return $"[Error: {e.Message}]"; }
        catch (Exception e)
        {
            Shared.Logger.LogWarning(e, "[Browser] {Action} failed", action);
            // An address that doesn't exist leaves an error page behind, which is no use as a tab.
            // An aborted load is a download, and that page is still good.
            if (action == "open" && e.Message.Contains("net::ERR_") && !e.Message.Contains("ERR_ABORTED"))
                await BrowserHost.CloseTab(thread.Key);
            return $"[Error: the browser couldn't do that: {e.Message.Split('\n')[0]}]";
        }
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

// Engram only learned a file's name or a bare link, so what someone sent never reached the brain.
// The text is read once, after the message arrives, and kept on the prompt for Engram and the chat log.
public static class BrainFeed
{
    // Per document or page: enough for the facts in it without crowding Engram's window.
    internal const int MAX_SOURCE_CHARS = 8000;
    private const int MAX_LINKS = 3;
    private const long MAX_UPLOAD_BYTES = 30 * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, List<string>> pendingUploads = new();
    private static readonly Regex link = new(@"https?://[^\s<>()\[\]""'`]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> textExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".markdown", ".csv", ".tsv", ".json", ".log", ".html", ".htm", ".xml", ".yaml", ".yml", ".rtf" };

    private static readonly HttpClient http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect      = true,
        MaxAutomaticRedirections = 5,
        ConnectCallback        = ConnectPublicOnly,
    }) { Timeout = TimeSpan.FromSeconds(20) };

    // Files saved to the workspace for the next message on this thread.
    public static void QueueUploads(string threadKey, IEnumerable<string> absolutePaths)
    {
        List<string> list = pendingUploads.GetOrAdd(threadKey, _ => new());
        lock (list)
            list.AddRange(absolutePaths);
    }

    internal static void Gather(Thread thread, string threadKey, Prompt prompt)
    {
        List<string> uploads = new();
        if (pendingUploads.TryRemove(threadKey, out List<string>? queued))
            lock (queued)
                uploads.AddRange(queued);

        List<string> urls = link.Matches(prompt.Text)
            .Select(m => m.Value.TrimEnd('.', ',', ';', ':', '!', '?'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MAX_LINKS)
            .ToList();

        if (uploads.Count == 0 && urls.Count == 0)
            return;

        _ = Task.Run(async () =>
        {
            foreach (string path in uploads)
                if (ReadUpload(path) is { Length: > 0 } text)
                    prompt.AddSource(new SourceText(Path.GetFileName(path), "file", Cap(text)));

            foreach (string url in urls)
                if (await ReadLink(url) is { Length: > 0 } text)
                    prompt.AddSource(new SourceText(url, "link", Cap(text)));

            if (prompt.Sources.Count > 0)
            {
                Shared.Logger.LogInformation("[BrainFeed] ({Key}) read {N} source(s): {Names}", threadKey, prompt.Sources.Count,
                    string.Join(", ", prompt.Sources.Select(s => $"{s.Name} ({s.Text.Length} chars)")));
                // The log was written when the reply finished, possibly before these arrived.
                ChatHistoryLogger.Write(thread);
            }
        });
    }

    private static string Cap(string text)
    {
        text = Regex.Replace(text.Trim(), @"\n{3,}", "\n\n");
        return text.Length > MAX_SOURCE_CHARS ? text[..MAX_SOURCE_CHARS] + "\n[… the rest was cut]" : text;
    }

    // A document's text, read once and shared: Ari is handed it with the message that brought it, and Engram files it later.
    private static readonly ConcurrentDictionary<string, string> documentText = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The text of an uploaded PDF, Word, Excel or PowerPoint file, capped; null for other files or one that can't be read.</summary>
    public static string? DocumentText(string path)
    {
        string ext = Path.GetExtension(path).TrimStart('.');
        if (!DocumentReader.Extensions.Contains(ext))
            return null;
        if (documentText.TryGetValue(path, out string? cached))
            return cached;
        FileInfo info = new(path);
        if (!info.Exists || info.Length == 0 || info.Length > MAX_UPLOAD_BYTES)
            return null;
        Doc doc = DocumentReader.Open(File.ReadAllBytes(path), ext.ToLowerInvariant());
        StringBuilder sb = new();
        foreach (DocPart part in doc.Parts)
        {
            if (part.Text.Trim().Length == 0)
                continue;
            sb.AppendLine($"── {part.Label} ──").AppendLine(part.Text.Trim());
            if (sb.Length > MAX_SOURCE_CHARS)
                break;
        }
        string text = Cap(sb.ToString());
        if (documentText.Count > 200)
            documentText.Clear();
        documentText[path] = text;
        return text;
    }

    private static string? ReadUpload(string path)
    {
        try
        {
            FileInfo info = new(path);
            if (!info.Exists || info.Length == 0 || info.Length > MAX_UPLOAD_BYTES)
                return null;
            if (DocumentReader.Extensions.Contains(info.Extension.TrimStart('.')))
                return DocumentText(path);
            return textExtensions.Contains(info.Extension) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex)
        {
            Shared.Logger.LogWarning("[BrainFeed] couldn't read {File}: {Error}", Path.GetFileName(path), ex.Message);
            return null;
        }
    }

    private static async Task<string?> ReadLink(string url)
    {
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, url);
            req.Headers.Add("Accept", "text/html,application/xhtml+xml,text/plain;q=0.9,*/*;q=0.5");
            req.Headers.Add("User-Agent", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            using HttpResponseMessage resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode)
                return null;
            string mime = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (!mime.Contains("html") && !mime.StartsWith("text/"))
                return null;
            string body = await resp.Content.ReadAsStringAsync();
            if (!mime.Contains("html"))
                return body;
            // A page that needs JavaScript reads as a shell; filing that would only add noise.
            string article = PageReader.Extract(body, url);
            return article.Length >= PageReader.MIN_MEANINGFUL_CHARS ? article : null;
        }
        catch (Exception ex)
        {
            Shared.Logger.LogInformation("[BrainFeed] couldn't read {Url}: {Error}", url, ex.Message);
            return null;
        }
    }

    // A link in a message is someone else's choice, so it may only reach the public internet, never this machine or its network.
    private static async ValueTask<Stream> ConnectPublicOnly(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
        IPAddress address = addresses.FirstOrDefault(IsPublic)
            ?? throw new HttpRequestException($"{ctx.DnsEndPoint.Host} is not a public address.");
        Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, ctx.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
                  || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                  || (b[0] == 192 && b[1] == 168)
                  || (b[0] == 169 && b[1] == 254)
                  || (b[0] == 100 && b[1] >= 64 && b[1] <= 127));
        }
        byte first = ip.GetAddressBytes()[0];
        return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (first & 0xFE) == 0xFC);
    }
}

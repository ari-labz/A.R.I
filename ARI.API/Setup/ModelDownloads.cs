using System.Collections.Concurrent;
using System.Net.Http.Headers;
using ARI.LLM;
using Microsoft.Extensions.Logging;

namespace ARI.API.Setup;

// Downloads a registered model's files from the control panel: every part of a split GGUF, then its vision file.
// Before this a model only downloaded when a server started with it, so there was no way to fetch one in advance.
public static class ModelDownloads
{
    public sealed class Progress
    {
        public string Phase { get; set; } = "downloading";   // downloading | done | error | cancelled
        public string File { get; set; } = "";
        public long Done { get; set; }
        public long Total { get; set; }
        public string? Error { get; set; }
        internal CancellationTokenSource Cts { get; } = new();
    }

    private static readonly ConcurrentDictionary<string, Progress> running = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient http = MakeClient();

    private static HttpClient MakeClient()
    {
        HttpClient c = new() { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ARI", "1.0"));
        return c;
    }

    public static Progress? Get(string model) => running.TryGetValue(model, out Progress? p) ? p : null;

    public static bool Cancel(string model)
    {
        if (!running.TryGetValue(model, out Progress? p) || p.Phase != "downloading")
            return false;
        p.Cts.Cancel();
        return true;
    }

    // False when this model is already downloading.
    public static bool Start(Model model, string modelsPath, ILogger log, Action onDone)
    {
        if (running.TryGetValue(model.Name, out Progress? existing) && existing.Phase == "downloading")
            return false;
        Progress p = new();
        running[model.Name] = p;

        List<(string Url, string Dest)> files = new();
        List<string> urls = Model.SplitParts(model.DownloadLink), paths = Model.SplitParts(model.Path);
        if (urls.Count != paths.Count) { urls = [model.DownloadLink]; paths = [model.Path]; }
        for (int i = 0; i < urls.Count; i++)
            files.Add((urls[i], Path.Combine(modelsPath, paths[i])));
        if (!string.IsNullOrWhiteSpace(model.MmprojDownloadLink) && !string.IsNullOrWhiteSpace(model.MmprojPath))
            files.Add((model.MmprojDownloadLink, Path.Combine(modelsPath, model.MmprojPath)));

        _ = Task.Run(async () =>
        {
            string temp = "";
            try
            {
                // Sizes first, so progress is out of the whole model from the start.
                foreach ((string url, string dest) in files)
                    if (!File.Exists(dest))
                    {
                        using HttpRequestMessage head = new(HttpMethod.Head, url);
                        using HttpResponseMessage h = await http.SendAsync(head, p.Cts.Token);
                        p.Total += h.Content.Headers.ContentLength ?? 0;
                    }
                foreach ((string url, string dest) in files)
                {
                    if (File.Exists(dest))
                        continue;
                    p.File = Path.GetFileName(dest);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    temp = dest + ".part";
                    // A part file left by a restart or a dropped connection is carried on from where it stopped.
                    long have = File.Exists(temp) ? new FileInfo(temp).Length : 0;
                    using HttpRequestMessage get = new(HttpMethod.Get, url);
                    if (have > 0)
                        get.Headers.Range = new RangeHeaderValue(have, null);
                    using HttpResponseMessage r = await http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, p.Cts.Token);
                    r.EnsureSuccessStatusCode();
                    bool resumed = have > 0 && r.StatusCode == System.Net.HttpStatusCode.PartialContent;
                    if (resumed)
                    {
                        p.Done += have;
                        log.LogInformation("[Models] Resuming {File} from {GB:F1} GB.", p.File, have / 1e9);
                    }
                    await using (Stream src = await r.Content.ReadAsStreamAsync(p.Cts.Token))
                    await using (FileStream dst = resumed ? new FileStream(temp, FileMode.Append, FileAccess.Write) : File.Create(temp))
                    {
                        byte[] buf = new byte[1 << 20];
                        int n;
                        while ((n = await src.ReadAsync(buf, p.Cts.Token)) > 0)
                        {
                            await dst.WriteAsync(buf.AsMemory(0, n), p.Cts.Token);
                            p.Done += n;
                        }
                    }
                    File.Move(temp, dest, overwrite: true);
                    temp = "";
                    log.LogInformation("[Models] Downloaded {File} for {Model}.", Path.GetFileName(dest), model.Name);
                }
                onDone();
                p.Phase = "done";
            }
            catch (OperationCanceledException)
            {
                p.Phase = "cancelled";
                if (temp.Length > 0)
                    try { File.Delete(temp); } catch { }
                temp = "";
            }
            catch (Exception ex)
            {
                log.LogWarning("[Models] Download of {Model} failed: {Err}", model.Name, ex.Message);
                p.Phase = "error";
                p.Error = ex.Message + " Press Download now again to carry on from where it stopped.";
            }
        });
        return true;
    }
}

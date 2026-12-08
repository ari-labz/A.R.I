using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using ARI.LLM;

namespace ARI.API.Setup;

public record ModelFile(string Path, string Name, long SizeBytes, string Quant, string DownloadUrl);
public record RepoListing(string Repo, List<ModelFile> Files, GgufReader.KvArchParams? Arch, string? Error);

// Reads only the first few MB of a GGUF header, so sizing a model never downloads it.
public static class ModelInspector
{
    private static readonly HttpClient http = MakeClient();

    private static HttpClient MakeClient()
    {
        HttpClient c = new() { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ARI", "1.0"));
        return c;
    }

    private static readonly Regex shard = new(@"-\d{5}-of-\d{5}\.gguf$", RegexOptions.IgnoreCase);
    private static readonly Regex quantRx = new(@"(IQ\d_[A-Z]+(?:_[A-Z]+)?|Q\d_K_[SML]|Q\d_[01]|Q\d_K|BF16|F16|F32|MXFP4)", RegexOptions.IgnoreCase);

    public static bool TryParse(string input, out string repo, out string? file)
    {
        repo = "";
        file = null;
        string s = input.Trim();
        if (s.Length == 0)
            return false;
        s = Regex.Replace(s, @"^https?://(www\.)?huggingface\.co/", "", RegexOptions.IgnoreCase);
        s = s.Split('?', '#')[0].Trim('/');
        string[] parts = s.Split('/');
        if (parts.Length < 2 || parts[0].Contains('.') && parts[0].Contains(' '))
            return false;
        repo = parts[0] + "/" + parts[1];
        if (parts.Length >= 5 && (parts[2] is "resolve" or "blob") && parts[^1].EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            file = string.Join('/', parts.Skip(4));
        return Regex.IsMatch(repo, @"^[\w.\-]+/[\w.\-]+$");
    }

    public static async Task<RepoListing> ListAsync(string repo, string? onlyFile, CancellationToken ct)
    {
        List<ModelFile> files = new();
        try
        {
            using HttpResponseMessage r = await http.GetAsync($"https://huggingface.co/api/models/{repo}/tree/main?recursive=true", ct);
            if (r.StatusCode is System.Net.HttpStatusCode.NotFound)
                return new(repo, files, null, "Repository not found on Hugging Face.");
            if (r.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return new(repo, files, null, "This repository is private or gated — ARI can only download public models for now.");
            r.EnsureSuccessStatusCode();

            using JsonDocument doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            Dictionary<string, long> sizes = new(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement e in doc.RootElement.EnumerateArray())
                sizes[e.GetProperty("path").GetString() ?? ""] = e.TryGetProperty("lfs", out JsonElement l2) && l2.TryGetProperty("size", out JsonElement s2) ? s2.GetInt64()
                    : e.TryGetProperty("size", out JsonElement s3) ? s3.GetInt64() : 0;
            foreach (JsonElement e in doc.RootElement.EnumerateArray())
            {
                string path = e.GetProperty("path").GetString() ?? "";
                if (!path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (path.Contains("mmproj", StringComparison.OrdinalIgnoreCase))
                    continue;
                // A split model is listed once, by its first part (llama.cpp loads it from there); its size counts every part.
                if (shard.IsMatch(path) && !Regex.IsMatch(path, @"-00001-of-\d{5}\.gguf$", RegexOptions.IgnoreCase))
                    continue;
                // Speculative-decoding heads aren't models on their own.
                if (Regex.IsMatch(Path.GetFileName(path), @"^mtp-", RegexOptions.IgnoreCase))
                    continue;
                if (onlyFile is not null && !path.Equals(onlyFile, StringComparison.OrdinalIgnoreCase))
                    continue;
                long size = e.TryGetProperty("lfs", out JsonElement lfs) && lfs.TryGetProperty("size", out JsonElement ls) ? ls.GetInt64()
                          : e.TryGetProperty("size", out JsonElement sz) ? sz.GetInt64() : 0;
                if (shard.IsMatch(path))
                    size = Model.SplitParts(path).Sum(p => sizes.GetValueOrDefault(p));
                string name = shard.Replace(Path.GetFileName(path), "").Replace(".gguf", "", StringComparison.OrdinalIgnoreCase);
                Match q = quantRx.Match(name);
                files.Add(new(path, name, size, q.Success ? q.Value.ToUpperInvariant() : "", $"https://huggingface.co/{repo}/resolve/main/{path}"));
            }
        }
        catch (Exception ex)
        {
            return new(repo, files, null, $"Could not reach Hugging Face: {ex.Message}");
        }

        if (files.Count == 0)
            return new(repo, files, null, "No GGUF models found in that repository.");

        files = files.OrderBy(f => f.SizeBytes).ToList();
        GgufReader.KvArchParams? arch = await ReadArchAsync(files[files.Count / 2].DownloadUrl, ct);
        return new(repo, files, arch, null);
    }

    private static async Task<GgufReader.KvArchParams?> ReadArchAsync(string url, CancellationToken ct)
    {
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, 16L * 1024 * 1024 - 1);
            using HttpResponseMessage r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!r.IsSuccessStatusCode)
                return null;
            using MemoryStream ms = new();
            using Stream s = await r.Content.ReadAsStreamAsync(ct);
            await s.CopyToAsync(ms, ct);
            ms.Position = 0;
            return GgufReader.TryRead(ms);
        }
        catch { return null; }
    }

    // Compute buffers and the CUDA context.
    public const long OVERHEAD = 1L << 30;

    // 8-bit K and V is the setup wizard default.
    public static double KvBytesPerToken(GgufReader.KvArchParams? arch, long weightsBytes)
    {
        const double BYTES_PER_ELEM = 1.0;
        if (arch is not null)
            return (double)arch.NLayers * arch.NKvHeads * arch.HeadDim * 2 * BYTES_PER_ELEM;
        // The same rough fallback as the control panel.
        double billions = weightsBytes * 8.0 / (4.5 * 1e9);
        return (billions / 7.0) * 500 * 1024 * 1024 / 1024 * 0.5;
    }

    public static readonly int[] ContextSteps = [4096, 8192, 16384, 32768, 65536, 131072];

    // 0 if even the weights don't fit.
    public static int MaxContext(long usable, long weights, double kvPerToken)
    {
        long free = usable - weights - OVERHEAD;
        if (free <= 0)
            return 0;
        int best = 0;
        foreach (int c in ContextSteps)
            if (kvPerToken * c <= free)
                best = c;
        return best;
    }
}

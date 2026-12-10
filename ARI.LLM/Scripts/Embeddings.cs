using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using ARI.BrainVault;
using ARI.Common;
using Microsoft.Extensions.Logging;

namespace ARI.LLM;

// A small embedding model on its own llama-server, so meaning search never queues behind a chat reply.
// ARI downloads and runs it itself (about 640 MB); without it recall falls back to keywords alone.
internal static class Embeddings
{
    private const string MODEL_FILE = "Embedding/Qwen3-Embedding-0.6B-Q8_0.gguf";
    private const string MODEL_URL  = "https://huggingface.co/Qwen/Qwen3-Embedding-0.6B-GGUF/resolve/main/Qwen3-Embedding-0.6B-Q8_0.gguf";
    private const int    PORT       = 8089;
    // New notes are embedded this often, and on demand before a search finds none.
    private static readonly TimeSpan refreshEvery = TimeSpan.FromMinutes(2);

    private static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private static Process? process;
    private static StreamWriter? log;
    private static CancellationTokenSource? cts;

    internal static void Start(string modelsPath)
    {
        if (cts is not null)
            return;
        cts = new CancellationTokenSource();
        CancellationToken ct = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                string model = Path.Combine(modelsPath, MODEL_FILE);
                if (!File.Exists(model))
                    await DownloadAsync(model, ct);

                while (!ct.IsCancellationRequested)
                {
                    if (process is null || process.HasExited)
                    {
                        NoteVectors.Embed = null;
                        await LaunchAsync(model, ct);
                        NoteVectors.Embed = EmbedAsync;
                    }
                    int added = await NoteVectors.RefreshAsync(ct);
                    if (added > 0)
                        Shared.Logger.LogInformation("[Embeddings] {N} note(s) embedded for meaning search ({Total} in all).", added, NoteVectors.Count);
                    await Task.Delay(refreshEvery, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                NoteVectors.Embed = null;
                Shared.Logger.LogWarning("[Embeddings] meaning search is off: {Error}", ex.Message);
            }
        });
    }

    internal static void Stop()
    {
        cts?.Cancel();
        NoteVectors.Embed = null;
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
        process = null;
        lock (typeof(Embeddings))
        {
            log?.Dispose();
            log = null;
        }
    }

    private static async Task<float[][]?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage resp = await http.PostAsJsonAsync($"http://127.0.0.1:{PORT}/v1/embeddings", new { input = texts, model = "embedding" }, ct);
            if (!resp.IsSuccessStatusCode)
                return null;
            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            float[][] result = new float[texts.Count][];
            foreach (JsonElement item in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                int index = item.GetProperty("index").GetInt32();
                if (index < 0 || index >= result.Length)
                    return null;
                result[index] = item.GetProperty("embedding").EnumerateArray().Select(e => e.GetSingle()).ToArray();
            }
            return result.Any(r => r is null) ? null : result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static async Task LaunchAsync(string model, CancellationToken ct)
    {
        KillPortOwner();
        // Pooling "last" is what Qwen3-Embedding was trained with; the batch must hold a whole input.
        string args = $"-m \"{model}\" --embedding --pooling last -c 8192 -b 8192 -ub 8192 -np 1 -ngl 99 --host 127.0.0.1 --port {PORT}";
        process = Process.Start(new ProcessStartInfo(Shared.LlamaServer, args)
        {
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
        }) ?? throw new Exception("couldn't start llama-server for embeddings");

        Directory.CreateDirectory(Paths.Logs);
        lock (typeof(Embeddings))
        {
            log?.Dispose();
            log = new StreamWriter(Path.Combine(Paths.Logs, "llama-Embedding.log"), append: false) { AutoFlush = true };
        }
        process.OutputDataReceived += (_, e) => Write(e.Data);
        process.ErrorDataReceived  += (_, e) => Write(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        DateTime until = DateTime.UtcNow.AddMinutes(2);
        while (DateTime.UtcNow < until)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new Exception("the embedding server exited while starting; see Logs/llama-Embedding.log");
            try
            {
                using HttpResponseMessage r = await http.GetAsync($"http://127.0.0.1:{PORT}/health", ct);
                if (r.IsSuccessStatusCode)
                {
                    Shared.Logger.LogInformation("[Embeddings] meaning search is on (PID {Pid}, port {Port}).", process.Id, PORT);
                    return;
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(500, ct);
        }
        throw new Exception("the embedding server didn't come online within 2 minutes");
    }

    private static void Write(string? line)
    {
        if (line is null)
            return;
        lock (typeof(Embeddings))
            log?.WriteLine(line);
    }

    private static async Task DownloadAsync(string dest, CancellationToken ct)
    {
        Shared.Logger.LogInformation("[Embeddings] downloading the embedding model (about 640 MB)...");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        string temp = dest + ".tmp";
        using HttpClient hc = new() { Timeout = Timeout.InfiniteTimeSpan };
        hc.DefaultRequestHeaders.Add("User-Agent", "ARI/1.0");
        using HttpResponseMessage resp = await hc.GetAsync(MODEL_URL, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        try
        {
            await using (Stream src = await resp.Content.ReadAsStreamAsync(ct))
            await using (Stream dst = File.Create(temp))
                await src.CopyToAsync(dst, ct);
            File.Move(temp, dest, overwrite: true);
        }
        catch
        {
            if (File.Exists(temp))
                File.Delete(temp);
            throw;
        }
        Shared.Logger.LogInformation("[Embeddings] embedding model downloaded.");
    }

    // A server left over from a crash would hold the port.
    private static void KillPortOwner()
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            Process.Start(new ProcessStartInfo("bash", $"-c \"lsof -ti:{PORT} | xargs kill -9 2>/dev/null; true\"")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            })?.WaitForExit(3000);
        }
        catch { }
    }
}

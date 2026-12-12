using System.Net.WebSockets;
using ARI.Common;
using ARI.LLM;
using Microsoft.Extensions.Logging;

namespace ARI.Listener;

public sealed class ListenerModule : IListenerModule, IDisposable
{
    private readonly LLMModule llm;
    private readonly ILogger? logger;
    private readonly WhisperWorker worker;

    public ListenerModule(LLMModule llm, ListenerConfig config, ILogger? logger = null)
    {
        this.llm    = llm;
        this.logger = logger;
        worker      = new WhisperWorker(config, logger);
        LLMModule.QuickVoiceRecall = config.QuickRecall;
    }

    public bool IsReady => worker.Running;
    public string? WhisperUrl => worker.Running ? worker.WebSocketUrl : null;

    public bool Start() => worker.Start();

    public Task HandleConnectionAsync(WebSocket socket, ListenerSessionContext ctx, CancellationToken ct)
    {
        logger?.LogInformation("[Listener] stream opened — source={Source} thread={Thread} user={User}", ctx.Source, ctx.ThreadKey, ctx.UserId ?? "?");
        return new ListenerSession(socket, worker, llm, ctx, logger).RunAsync(ct);
    }

    public void Dispose() => worker.Dispose();
}

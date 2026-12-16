using ARI.API.Auth;
using ARI.API.Controllers;
using ARI.API.Data;
using ARI.Common;
using ARI.Listener;
using ARI.LLM;
using ARI.VoiceSynthesis;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace ARI.API;

public class APIModule : IAsyncDisposable
{
    private readonly ILoggerFactory loggerFactory;
    private readonly APIConfig config;
    private readonly VoiceSynthesisConfig voiceSynthesisConfig;
    private readonly PersistentData persistentData;
    private readonly SystemInfo systemInfo;
    private WebApplication? app;

    public APIModule(
        ILoggerFactory       loggerFactory,
        APIConfig            config,
        VoiceSynthesisConfig voiceSynthesisConfig,
        string               modelsPath,
        PersistentData       persistentData)
    {
        this.loggerFactory        = loggerFactory;
        this.config               = config;
        this.voiceSynthesisConfig = voiceSynthesisConfig;
        this.persistentData       = persistentData;
        this.systemInfo           = new SystemInfo(modelsPath);
    }

    public async Task Start(CancellationToken cancellationToken)
    {
        // Voice uploads and processing output don't survive a restart.
        VoiceController.ClearStaging();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = Paths.BuildPath,
            WebRootPath     = Paths.WwwRoot,
        });

        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ForwardingLoggerProvider(loggerFactory));

        LLMModule.ConventionsProvider = ConventionsStore.Get;
        LLMModule.ConventionsSaver    = ConventionsStore.Set;
        builder.WebHost.UseUrls($"http://0.0.0.0:{config.Port}");
        builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(2));
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = 512L * 1024 * 1024;
        });

        string keysDir = Paths.Keys;
        builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keysDir))
            .SetApplicationName("ARI");

        // Registered statically so controllers reach it the same way they reach Llm.
        string pushDir = Paths.Push;
        // The VAPID subject is only a contact field, so a generic mailto is fine.
        WebPushModule webPush = new(loggerFactory.CreateLogger<WebPushModule>(), pushDir, "mailto:owner@localhost");
        Modules.Register(webPush: webPush);

        builder.Services.AddSingleton<UserStore>();
        builder.Services.AddSingleton<AuthService>();
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(voiceSynthesisConfig);
        builder.Services.AddSingleton(persistentData);
        builder.Services.AddSingleton(systemInfo);
        builder.Services.AddSingleton<ProjectStore>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<ProjectServiceAdapter>();

        string stagingRoot = Path.Combine(Path.GetTempPath(), "ari-voice-staging");
        if (Directory.Exists(stagingRoot))
            try { Directory.Delete(stagingRoot, recursive: true); } catch { /* best-effort */ }

        builder.Services.AddControllers(options =>
            {
                options.Filters.Add<ResponseShapeFilter>();
                options.Filters.Add<SafeNames.Filter>();
            })
            .AddApplicationPart(typeof(ThreadsController).Assembly)
            // The framework's own messages name internal parameters ("The req field is required"), so callers get one plain message.
            .ConfigureApiBehaviorOptions(o => o.InvalidModelStateResponseFactory = _ =>
                new Microsoft.AspNetCore.Mvc.BadRequestObjectResult(new { error = "The request was not in the expected format." }));

        // Every route sits behind ARI's own auth; a reverse proxy in front is still good defence.

        app = builder.Build();

        // Through this interface, never a direct reference: ARI.LLM must not depend on ARI.API.
        Modules.Register(projects: app.Services.GetRequiredService<ProjectServiceAdapter>());

        // Older RemoteFs projects get a server-managed folder.
        app.Services.GetRequiredService<ProjectStore>().MigrateToServerFs();

        app.UseExceptionHandler(errorApp => errorApp.Run(async ctx =>
        {
            Exception? ex  = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
            ILogger log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("ARI.API");
            log.LogError(ex, "Unhandled exception on {Method} {Path}", ctx.Request.Method, ctx.Request.Path);

            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                // A value of the wrong type in a JSON body is the caller's mistake (400); anything else is ours (500).
                bool badInput = ex is FormatException or System.Text.Json.JsonException
                    || (ex is InvalidOperationException && ex.Source == "System.Text.Json") || ex is ArgumentException { ParamName: not null } && ex.Source == "System.Private.CoreLib";
                ctx.Response.StatusCode = badInput ? 400 : 500;
                await ctx.Response.WriteAsJsonAsync(new { error = badInput ? "A value in the request was not the right kind." : "Something went wrong." });
                return;
            }

            ctx.Response.StatusCode  = 500;
            ctx.Response.ContentType = "text/html";
            await ctx.Response.WriteAsync(
                "<!DOCTYPE html><html><head><meta charset='utf-8'/>" +
                "<meta http-equiv='refresh' content='3'/>" +
                "<style>body{font-family:sans-serif;background:#f3f4f6;display:flex;align-items:center;justify-content:center;height:100vh;margin:0}" +
                "div{text-align:center;color:#6b7280}h2{color:#374151;margin-bottom:8px}</style></head><body>" +
                "<div><h2>Something went wrong</h2><p>Reloading in 3 seconds…</p></div>" +
                "</body></html>");
        }));

        // Asset names are content-hashed so they cache forever; the documents pointing at them must never cache, or a rebuild stays invisible.
        Action<StaticFileResponseContext> cacheHeaders = ctx =>
        {
            string file = ctx.File.Name;
            // Changed from the control panel, so they revalidate instead of caching for a year. e2ee.js keeps one name across
            // versions, so a cached old copy would run against a newer page.
            if (file is "index.html" or "sw.js" or "e2ee.js" or "controlpanel.html" or "brain.html" or "logo-black.png" or "logo-white.png" or "BlackCode.png"
                or "theme.js" or "colours.css" or "colours.json")
            {
                ctx.Context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
                ctx.Context.Response.Headers["Pragma"]        = "no-cache";
                ctx.Context.Response.Headers["Expires"]       = "0";
            }
            else
            {
                ctx.Context.Response.Headers["Cache-Control"] = "public, max-age=31536000, immutable";
            }
        };

        // Browser hardening on every response, static files and API alike. No HSTS: that belongs to the HTTPS proxy.
        // The content security policy lets pages run only A·R·I's own script files and the few inline scripts written
        // into its pages (allowed by their exact hash, worked out once at startup), so injected script can't run and
        // reach this device's key. Ari's visuals get their own looser policy in a sandboxed frame page instead.
        // A policy already set (uploaded SVGs) is left alone.
        string inlineHashes = InlineScriptHashes(Paths.WwwRoot);
        app.Use(async (ctx, next) =>
        {
            ctx.Response.OnStarting(() =>
            {
                IHeaderDictionary headers = ctx.Response.Headers;
                string path = ctx.Request.Path.Value ?? "";
                bool visualFrame = path.Equals("/visual-frame.html", StringComparison.OrdinalIgnoreCase);
                headers["X-Content-Type-Options"] = "nosniff";
                headers["Referrer-Policy"]        = "no-referrer";
                // The visuals frame is sandboxed with no origin, which X-Frame-Options SAMEORIGIN would refuse; its policy's
                // frame-ancestors, naming the app's own address, does that job instead.
                if (!visualFrame)
                    headers["X-Frame-Options"] = "DENY";
                if (!headers.ContainsKey("Content-Security-Policy"))
                    headers["Content-Security-Policy"] = visualFrame
                        // In a sandboxed frame 'self' matches nothing, so the app's own address is named instead.
                        ? VISUAL_FRAME_POLICY + $"http://{ctx.Request.Host.Value} https://{ctx.Request.Host.Value}"
                        : PagePolicy(ctx, inlineHashes,
                        // The control panel loads its chart and markdown libraries and a code theme from CDNs, so it picks up their updates.
                        path.Equals("/controlpanel.html", StringComparison.OrdinalIgnoreCase));
                return Task.CompletedTask;
            });
            await next();
        });

        // Before the static files, so an uploaded logo replaces the built-in one.
        app.Use(BrandingStore.Middleware);

        // Before auth, so the browser can fetch the app shell without a token; the app handles signing in itself.
        app.UseDefaultFiles(new DefaultFilesOptions
        {
            FileProvider = new PhysicalFileProvider(Paths.WwwRoot),
            RequestPath  = "",
        });

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider      = new PhysicalFileProvider(Paths.WwwRoot),
            RequestPath       = "",
            OnPrepareResponse = cacheHeaders,
        });

        // Must come before UseRouting. A short keepalive because the desktop socket dropped mid-turn during long silent stretches.
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
        app.Use(async (ctx, next) =>
        {
            E2ee.Keys? socketKeys = null;
            string?    socketNonce = null;
            if (ctx.Request.Path == "/api/v1/client" || ctx.Request.Path == "/api/v1/listener/stream")
            {
                // A page on another site or port must not open these sockets with the visitor's cookie.
                if (ctx.Request.Headers.Origin.ToString() is { Length: > 0 } origin
                    && (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? originUri) || !originUri.Authority.Equals(ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Cross-site connections are not allowed." });
                    return;
                }
                // Accepted before AuthMiddleware runs, so the same JWT and session check is made here.
                UserStore   store = ctx.RequestServices.GetRequiredService<UserStore>();
                AuthService auth  = ctx.RequestServices.GetRequiredService<AuthService>();
                System.Security.Claims.ClaimsPrincipal? principal = AuthMiddleware.Authenticate(ctx, store, auth);
                if (principal is null)
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Sign in first." });
                    return;
                }
                ctx.User = principal;
                if (!E2eeMiddleware.SocketAllowed(ctx, out socketKeys, out socketNonce))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { error = "This device must prove its key to open this connection. Reload the app.", e2eeRequired = true });
                    return;
                }
            }

            if (ctx.Request.Path == "/api/v1/client")
            {
                if (!ctx.WebSockets.IsWebSocketRequest)
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                LLMModule? llmSvc = (LLMModule?)Modules.Llm;
                if (llmSvc is null)
                {
                    ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }

                // Binding tools to a thread is using it, so only its owner or an admin may.
                if (ctx.Request.Query["threadKey"].ToString() is { Length: > 0 } wanted && !ThreadAccess.CanUse(ctx.User, llmSvc, wanted))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                WebSocket ws  = E2eeMiddleware.Wrap(await ctx.WebSockets.AcceptWebSocketAsync(), socketKeys, socketNonce);
                ILogger log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("ARI.Client");
                await ClientWebSocket.HandleAsync(ws, ctx, llmSvc, log);
                return;
            }

            if (ctx.Request.Path == "/api/v1/listener/stream")
            {
                if (!ctx.WebSockets.IsWebSocketRequest)
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                // The replies are written into a thread, so the caller must be allowed to use it; the speaker is whoever signed in, never a name the client sends.
                string threadKey = ctx.Request.Query["threadKey"].ToString();
                LLMModule? llmForAudio = (LLMModule?)Modules.Llm;
                if (string.IsNullOrWhiteSpace(threadKey))
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                if (llmForAudio is not null && !ThreadAccess.CanUse(ctx.User, llmForAudio, threadKey))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                if (Modules.Listener is not ListenerModule listener)
                {
                    ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }

                string source    = ctx.Request.Query["source"].ToString() is { Length: > 0 } s ? s : "web";
                string? userId   = ctx.User.FindFirst("displayName")?.Value ?? ctx.User.Identity?.Name;
                ListenerSessionContext context      = new ListenerSessionContext(source, threadKey, userId, IsOwner: ctx.User.IsAdmin());

                WebSocket ws = E2eeMiddleware.Wrap(await ctx.WebSockets.AcceptWebSocketAsync(), socketKeys, socketNonce);
                await listener.HandleConnectionAsync(ws, context, ctx.RequestAborted);
                return;
            }
            await next();
        });

        app.UseMiddleware<AuthMiddleware>();
        app.UseMiddleware<E2eeMiddleware>();
        app.UseRouting();

        app.MapControllers();
        // The fallback runs its own static-file middleware and ignores the cache options above, which is why a rebuilt UI kept loading the old bundle.
        app.MapFallback("/api/{**rest}", async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { error = "Not found." });
        });
        app.MapFallbackToFile("{*path:regex(^(?!api/).*$)}", "index.html", new StaticFileOptions
        {
            FileProvider      = new PhysicalFileProvider(Paths.WwwRoot),
            OnPrepareResponse = cacheHeaders,
        });

        // Built now rather than on the first request, so a fresh install's setup token is in the boot log.
        UserStore accounts = app.Services.GetRequiredService<UserStore>();
        Modules.People = () => accounts.GetAll().Select(u => new Person(u.Id.ToString(), u.DisplayName.Length > 0 ? u.DisplayName : u.Username, u.Username)).ToList();

        await app.StartAsync(cancellationToken);

        loggerFactory.CreateLogger("ARI.API").LogInformation("ARI.API is ready. Listening on http://0.0.0.0:{Port}", config.Port);
    }

    private const string VISUAL_FRAME_POLICY =
        "default-src 'none'; script-src 'unsafe-inline' https://cdnjs.cloudflare.com https://cdn.jsdelivr.net; " +
        "style-src 'unsafe-inline' https://fonts.googleapis.com https://cdnjs.cloudflare.com https://cdn.jsdelivr.net; " +
        "img-src data: blob:; font-src data: https://fonts.gstatic.com https://cdnjs.cloudflare.com https://cdn.jsdelivr.net; " +
        "connect-src 'none'; form-action 'none'; base-uri 'none'; frame-ancestors ";

    private static string PagePolicy(HttpContext ctx, string inlineHashes, bool controlPanel)
    {
        string host = ctx.Request.Host.Value ?? "";
        return $"default-src 'self'; script-src 'self'{inlineHashes}{(controlPanel ? " https://cdn.jsdelivr.net" : "")}; " +
               $"style-src 'self' 'unsafe-inline' https://fonts.googleapis.com{(controlPanel ? " https://cdnjs.cloudflare.com" : "")}; font-src 'self' data: https://fonts.gstatic.com; " +
               "img-src 'self' data: blob:; media-src 'self' data: blob:; " +
               $"connect-src 'self' ws://{host} wss://{host}; worker-src 'self'; manifest-src 'self'; frame-src 'self'; " +
               "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
    }

    // " 'sha256-…'" for every inline <script> in the built pages, so exactly those may run and nothing injected later can.
    private static string InlineScriptHashes(string wwwRoot)
    {
        System.Text.StringBuilder sb = new();
        if (!Directory.Exists(wwwRoot))
            return "";
        foreach (string file in Directory.GetFiles(wwwRoot, "*.html"))
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         File.ReadAllText(file), @"<script(?![^>]*\bsrc=)[^>]*>(.*?)</script>", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                string hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(m.Groups[1].Value)));
                if (!sb.ToString().Contains(hash))
                    sb.Append(" 'sha256-").Append(hash).Append('\'');
            }
        return sb.ToString();
    }

    public async Task Stop(CancellationToken cancellationToken)
    {
        if (app is not null)
            await app.StopAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (app is not null)
            await app.DisposeAsync();
    }
}

internal class ForwardingLoggerProvider(ILoggerFactory inner) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => inner.CreateLogger(categoryName);
    public void Dispose() { }
}

using ARI.Common;
using ARI.Core;
using ARI.Core.Scripts;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Templates;

// Before anything else: this copy was started only to run one of her commands in the Linux sandbox.
if (ARI.LLM.LinuxSandbox.IsRequest(args))
{
    Environment.ExitCode = ARI.LLM.LinuxSandbox.Exec(args);
    return;
}

// One file per run and never pruned: a single ARI.log was wiped by the next launch before anyone could read why it crashed.
string logPath = Path.Combine(Paths.SystemLogs, $"ARI_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
Shared.LogPath = logPath;

// The level token lets the server console window colour whole lines by level.
ExpressionTemplate logTemplate = new(
    "[{@t:HH:mm:ss}] {#if @l = 'Warning'}[WARN] {#else if @l = 'Error'}[ERROR] {#else if @l = 'Fatal'}[FATAL] {#end}[{ShortSourceContext}] {@m}\n{@x}");

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .Filter.ByExcluding(logEvent =>
        logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? source) &&
        source.ToString().StartsWith("\"Microsoft"))
    .Enrich.With<ShortSourceContextEnricher>()
    .WriteTo.Console(logTemplate)
    .WriteTo.File(logTemplate, logPath)
    .CreateLogger();

IHost host = Host.CreateDefaultBuilder(args)
    .UseSerilog()
    .ConfigureServices((context, services) =>
    {
        services.AddHostedService<ARI.Core.ARI>();
    })
    .Build();

AppDomain.CurrentDomain.UnhandledException += (sender, eventArgs) =>
{
    Log.Fatal("Unhandled exception: {Exception}", eventArgs.ExceptionObject);
    EmergencyShutdown();
};

await host.RunAsync();
return;

void EmergencyShutdown()
{
    try
    {
        Log.Information("Emergency shutdown complete.");
    }
    finally
    {
        Log.CloseAndFlush();
    }
}

class ShortSourceContextEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        string name = logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? sourceContext)
            ? sourceContext.ToString().Trim('"')
            : "";
        if (name.StartsWith("ARI."))
            name = name["ARI.".Length..];
        logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty("ShortSourceContext", name));
    }
}

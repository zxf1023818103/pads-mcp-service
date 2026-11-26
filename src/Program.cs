using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace PadsMcp;

public static class Program
{
    public static async Task Main(string[] args)
    {
        int port = 18765;
        bool mcpHostMode = false;
        bool consoleMode = false;
        bool stdioMode = false;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--mcp-host", StringComparison.OrdinalIgnoreCase)) mcpHostMode = true;
            else if (args[i].Equals("--console", StringComparison.OrdinalIgnoreCase)) consoleMode = true;
            else if (args[i].Equals("--stdio", StringComparison.OrdinalIgnoreCase)) stdioMode = true;
            else if (args[i].Equals("--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                int.TryParse(args[++i], out port);
        }

        // Mode A: Optional Stdio MCP transport (--stdio)
        if (stdioMode)
        {
            await RunStdioMcpAsync(args);
            return;
        }

        // Mode B: Interactive User-Session ASP.NET Core MCP Server (--mcp-host, --console, or interactive launch)
        // Runs directly inside WinSta0\Default so the unique STA COM thread shares the user's ROT & desktop.
        bool isSession0Service = !mcpHostMode && !consoleMode && !Environment.UserInteractive;
        if (!isSession0Service)
        {
            await RunHttpMcpHostAsync(args, port, consoleMode ? "console" : "interactive-host");
            return;
        }

        // Mode C: Session 0 Windows Service Supervisor (LocalSystem)
        // Uses WTSQueryUserToken + CreateEnvironmentBlock + CreateProcessAsUserW("winsta0\default")
        // to spawn and supervise Mode B persistently in the active user session.
        var svcBuilder = Host.CreateApplicationBuilder(args);
        svcBuilder.Services.AddWindowsService(o => o.ServiceName = "PadsMcpService");
        svcBuilder.Services.AddHostedService(_ => new SessionSupervisorWorker(port));
        var svcHost = svcBuilder.Build();
        await svcHost.RunAsync();
    }

    private static async Task RunHttpMcpHostAsync(string[] args, int port, string modeLabel)
    {
        var startedUtc = DateTime.UtcNow;
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        // Single dedicated COM STA worker thread (CoInitializeEx + FIFO queue + Task Futures)
        builder.Services.AddSingleton<ComStaDispatcher>();

        // Official ModelContextProtocol C# SDK (Streamable HTTP transport)
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "pads-mcp",
                    Version = "2.0.1"
                };
            })
            .WithHttpTransport(options =>
            {
                options.Stateless = true;
            })
            .WithTools<PadsMcpTools>();

        var app = builder.Build();

        // Warm up the dedicated STA COM thread immediately on startup
        var sta = app.Services.GetRequiredService<ComStaDispatcher>();

        app.MapGet("/health", () =>
        {
            var pp = Process.GetProcessesByName("powerpcb");
            var vd = Process.GetProcessesByName("viewdraw");
            int ppCount = pp.Length, vdCount = vd.Length;
            foreach (var p in pp) p.Dispose();
            foreach (var p in vd) p.Dispose();

            return Results.Json(new
            {
                status = "ok",
                service = "PadsMcpService",
                version = "2.0.1",
                sdk = "ModelContextProtocol.AspNetCore 2.4.0",
                mode = modeLabel,
                processSessionId = Process.GetCurrentProcess().SessionId,
                activeUserSessionId = NativeSessionBridge.FindActiveUserSessionId(),
                staThreadId = sta.StaThreadId,
                coInitStatus = sta.CoInitStatus,
                staPendingQueue = sta.PendingQueueDepth,
                staCompletedJobs = sta.CompletedJobs,
                powerpcbProcesses = ppCount,
                viewdrawProcesses = vdCount,
                uptimeSeconds = (int)(DateTime.UtcNow - startedUtc).TotalSeconds
            });
        });

        // Map official MCP Streamable HTTP endpoint at /mcp
        app.MapMcp("/mcp");

        Console.WriteLine($"PadsMcpService v2.0.1 ({modeLabel}, Session={Process.GetCurrentProcess().SessionId}, STA Thread={sta.StaThreadId}, {sta.CoInitStatus}) listening on http://127.0.0.1:{port}/mcp");
        await app.RunAsync();
    }

    private static async Task RunStdioMcpAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddSingleton<ComStaDispatcher>();
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "pads-mcp", Version = "2.0.1" };
            })
            .WithStdioServerTransport()
            .WithTools<PadsMcpTools>();

        await builder.Build().RunAsync();
    }
}

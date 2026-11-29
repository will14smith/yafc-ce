using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;

namespace Yafc.Mcp;

/// <summary>
/// Hosts a Streamable HTTP MCP server inside the running YAFC process.
/// </summary>
public sealed class McpHost : IAsyncDisposable {
    /// <summary>Supplies the page currently shown in the UI; set by the host application.</summary>
    public static Func<Yafc.Model.ProjectPage?>? ActivePageProvider { get => McpSupport.ActivePageProvider; set => McpSupport.ActivePageProvider = value; }
    private readonly WebApplication app;

    private McpHost(WebApplication app) => this.app = app;

    public static async Task<McpHost> StartAsync(int port, string? token) {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();
        // Omit nulls to keep responses small, and allow NaN/Infinity (some cost values) instead of failing serialization.
        JsonSerializerOptions jsonOptions = new(JsonSerializerDefaults.Web) {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        _ = builder.Services.AddMcpServer().WithHttpTransport().WithToolsFromAssembly(typeof(McpHost).Assembly, jsonOptions)
            .WithRequestFilters(f => f.AddCallToolFilter(next => async (context, ct) => {
                lastFailure = null;
                CallToolResult result = await next(context, ct);
                // The SDK hides unexpected exception messages from clients; surface the captured one.
                if (result.IsError == true && lastFailure != null) {
                    result.Content = [new TextContentBlock { Text = "Internal error: " + lastFailure }];
                }
                return result;
            }));
        AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;

        WebApplication app = builder.Build();

        // Local HTTP ports are reachable from any web page, so reject foreign Host/Origin values
        // (DNS rebinding) and optionally require a bearer token.
        app.Use(async (context, next) => {
            if (!IsLoopback(context.Request.Host.Host)
                || (context.Request.Headers.Origin.Count > 0 && !IsLoopbackOrigin(context.Request.Headers.Origin[0]))) {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (token != null && context.Request.Headers.Authorization != $"Bearer {token}") {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next();
        });

        _ = app.MapMcp("/mcp");
        await app.StartAsync();
        Logger.Information("MCP server listening on http://127.0.0.1:{Port}/mcp", port);
        return new McpHost(app);
    }

    private static volatile string? lastFailure;

    private static void OnFirstChanceException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e) {
        if (e.Exception is McpException or OperationCanceledException) {
            return;
        }

        // Only exceptions thrown while an MCP tool is on the stack are interesting.
        string stack = new System.Diagnostics.StackTrace(1, true).ToString();
        if (!stack.Contains("Yafc.Mcp.", StringComparison.Ordinal)) {
            return;
        }

        string text = $"{e.Exception.GetType().Name}: {e.Exception.Message}\n{string.Join('\n', stack.Split('\n').Take(8))}";
        lastFailure = text;
        Logger.Error("MCP tool exception: {Details}", text);
        try {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YAFC");
            _ = Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "mcp-errors.log"), $"{DateTime.Now:O}\n{e.Exception}\n\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static readonly Serilog.ILogger Logger = Yafc.Core.Logging.GetLogger<McpHost>();

    private static bool IsLoopback(string host) => host is "127.0.0.1" or "localhost" or "[::1]";

    private static bool IsLoopbackOrigin(string? origin)
        => Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) && IsLoopback(uri.Host);

    public async ValueTask DisposeAsync() {
        AppDomain.CurrentDomain.FirstChanceException -= OnFirstChanceException;
        await app.StopAsync();
        await app.DisposeAsync();
    }
}

using System;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Serilog;
using Yafc.Core;
using Yafc.Mcp;

namespace Yafc;

/// <summary>
/// Starts, stops and restarts the in-process MCP server to match <see cref="Preferences"/>.
/// The YAFC_MCP_PORT and YAFC_MCP_TOKEN environment variables override the saved preferences.
/// </summary>
internal static class McpController {
    private static readonly ILogger logger = Logging.GetLogger(typeof(McpController));
    private static McpHost? host;
    private static int runningPort;

    public static int port => int.TryParse(Environment.GetEnvironmentVariable("YAFC_MCP_PORT"), out int envPort) ? envPort : Preferences.Instance.mcpPort;

    public static string url => $"http://127.0.0.1:{port}/mcp";

    public static string? token => Environment.GetEnvironmentVariable("YAFC_MCP_TOKEN") is { Length: > 0 } envToken ? envToken : Preferences.Instance.mcpToken;

    /// <summary>The JSON snippet to paste into an MCP client's configuration.</summary>
    public static string clientConfig => $$"""
        {
          "mcpServers": {
            "yafc": {
              "type": "http",
              "url": "{{url}}",
              "headers": { "Authorization": "Bearer {{token}}" }
            }
          }
        }
        """;

    /// <summary>Brings the running server in line with the current preferences.</summary>
    public static void Apply() {
        McpHost.ActivePageProvider = () => MainScreen.Instance?.activePage;
        Preferences prefs = Preferences.Instance;
        bool wanted = prefs.mcpEnabled || Environment.GetEnvironmentVariable("YAFC_MCP_PORT") != null;

        if (wanted && string.IsNullOrEmpty(token)) {
            prefs.mcpToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            prefs.Save();
        }

        if (host != null && (!wanted || runningPort != port)) {
            Stop();
        }

        if (wanted && host == null) {
            Start();
        }
    }

    private static void Start() {
        int newPort = port;
        string? newToken = token;
        try {
            // Task.Run keeps the UI thread's synchronization context out of Kestrel's startup.
            host = Task.Run(() => McpHost.StartAsync(newPort, newToken)).GetAwaiter().GetResult();
            runningPort = newPort;
        }
        catch (Exception ex) {
            logger.Error(ex, "Failed to start the MCP server on port {Port}", newPort);
        }
    }

    public static void Stop() {
        McpHost? old = host;
        host = null;
        if (old != null) {
            Task.Run(() => old.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }
    }
}

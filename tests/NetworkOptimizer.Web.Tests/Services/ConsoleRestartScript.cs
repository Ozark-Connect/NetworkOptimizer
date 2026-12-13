using System.Net;

namespace NetworkOptimizer.Web.Tests.Services;

/// <summary>What a console shows while it restarts or upgrades.</summary>
public enum ConsoleState
{
    /// <summary>Answering normally.</summary>
    Up,
    /// <summary>Direct console, Network application stopping: the API answers 503; UniFi OS still signs in.</summary>
    ApiServiceUnavailable,
    /// <summary>Direct console, Network application down: the API answers 502; UniFi OS still signs in.</summary>
    ApiBadGateway,
    /// <summary>The Network application is starting: API calls get the console's web page.</summary>
    ApiWebPage,
    /// <summary>A reverse proxy in front of a down console: every path answers 502, sign-in included.</summary>
    ProxyDown,
}

/// <summary>
/// Scripts <see cref="FakeUniFiConsole"/> through the shapes seen while a console restarts: a direct
/// UniFi OS console (the gateway itself) and a UniFi OS Server behind a reverse proxy.
/// </summary>
internal sealed class ConsoleRestartScript
{
    public const string SettingsPath = "/proxy/network/api/s/default/rest/setting";
    public const string SysInfoPath = "/proxy/network/api/s/default/stat/sysinfo";
    public const string BackupPath = "/api/cloud/backup";

    public ConsoleState State { get; set; } = ConsoleState.Up;

    public FakeResponse? Respond(FakeRequest request)
    {
        if (State == ConsoleState.ProxyDown)
            return new FakeResponse(HttpStatusCode.BadGateway, "Bad Gateway", "text/plain");

        if (request.Method == "GET" && request.Path == "/")
            return FakeUniFiConsole.WebPage();

        if (request.Path.StartsWith("/proxy/network/", StringComparison.Ordinal))
        {
            return State switch
            {
                ConsoleState.ApiServiceUnavailable => new FakeResponse(HttpStatusCode.ServiceUnavailable, "Service Unavailable", "text/plain"),
                ConsoleState.ApiBadGateway => new FakeResponse(HttpStatusCode.BadGateway, "Bad Gateway", "text/plain"),
                ConsoleState.ApiWebPage => FakeUniFiConsole.WebPage(),
                _ => request.HasSession
                    ? FakeUniFiConsole.Ok()
                    : new FakeResponse(HttpStatusCode.Unauthorized, """{"meta":{"rc":"error","msg":"api.err.LoginRequired"}}"""),
            };
        }

        if (request.Method == "POST" && request.Path == BackupPath)
        {
            return request.HasSession
                ? new FakeResponse(HttpStatusCode.Forbidden, """{"message":"No permission","code":"ACTION_FORBIDDEN"}""")
                : new FakeResponse(HttpStatusCode.Unauthorized, """{"message":"Unauthorized"}""");
        }

        return null;
    }

    /// <summary>A console scripted by a new <see cref="ConsoleRestartScript"/>, with the given sign-in limit.</summary>
    public static (FakeUniFiConsole Console, ConsoleRestartScript Script) Start(int? loginLimit = null)
    {
        var script = new ConsoleRestartScript();
        var console = new FakeUniFiConsole(HttpStatusCode.OK)
        {
            Respond = script.Respond,
            LoginLimit = loginLimit,
        };
        return (console, script);
    }
}

using Unilens.Daemon;

namespace Unilens.Proxy;

/// <summary>
/// What <see cref="StdioProxy"/> serves: the daemon of one Unity project, or the in-process <see cref="FallbackServer"/>,
/// whose <c>workspace_status</c> says why no project is served.
/// </summary>
internal sealed class ProxyTarget
{
    private volatile string _status;

    private ProxyTarget(DaemonClient? client, string status, string? instructions)
    {
        Client = client;
        _status = status;
        Instructions = instructions;
    }

    /// <summary>The daemon client, or <c>null</c> for the fallback.</summary>
    public DaemonClient? Client { get; }

    /// <summary>The instance id of the project, or <c>null</c> for the fallback.</summary>
    public string? ProjectId => Client?.Identity.Id;

    /// <summary>The project root, or <c>null</c> for the fallback.</summary>
    public string? ProjectRoot => Client?.Identity.ProjectRoot;

    /// <summary>
    /// What the fallback's <c>workspace_status</c> answers. It changes while the fallback runs: when the session moves to
    /// another folder without a project, or when the daemon of the session's project cannot be started.
    /// </summary>
    public string Status
    {
        get => _status;
        set => _status = value;
    }

    /// <summary>The fallback's server instructions, or <c>null</c> for none.</summary>
    public string? Instructions { get; }

    public static ProxyTarget ForDaemon(DaemonClient client) => new(client, string.Empty, instructions: null);

    public static ProxyTarget ForFallback(string status, string? instructions) => new(client: null, status, instructions);
}

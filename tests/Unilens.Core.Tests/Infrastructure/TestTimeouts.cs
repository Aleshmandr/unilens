namespace Unilens.Tests.Infrastructure;

/// <summary>
/// Timeouts in milliseconds for the tests that can hang: on pipes, sockets, processes or the file watcher. A test that
/// runs past its timeout fails alone and the run goes on, instead of stopping at the run's own timeout without naming
/// the test that hung. Each is several times what a slow runner needs.
/// </summary>
internal static class TestTimeouts
{
    /// <summary>A server, the proxy or the daemon client over pipes or sockets: seconds, with waits of 10 seconds each.</summary>
    public const int Connection = 60_000;

    /// <summary>A fixture project that loads (within two minutes) and a file watcher that sees a change.</summary>
    public const int Watcher = 300_000;
}

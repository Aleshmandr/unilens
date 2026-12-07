using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Unilens.Instances;
using Unilens.Modules;
using Unilens.Projects;
using Unilens.Workspace;

namespace Unilens.Daemon;

/// <summary>
/// The per-project daemon: holds the lock, listens on the socket, owns the <see cref="ProjectSession"/> and runs one
/// MCP server per connection. See docs/architecture.md, "unilens daemon".
/// </summary>
internal sealed class DaemonServer
{
    private readonly DaemonIdentity _identity;
    private readonly InstancePaths _paths;
    private readonly CancellationTokenSource _stopping = new();
    private int _activeConnections;
    private long _lastActivityTicks = Stopwatch.GetTimestamp();

    public DaemonServer(DaemonIdentity identity, InstancePaths paths)
    {
        _identity = identity;
        _paths = paths;
    }

    /// <summary>How long a stopping daemon waits for the requests in flight to be answered.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a stopping daemon waits for a write that has started (it is never cut off by a stop request).</summary>
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How often the daemon checks that its socket still exists.</summary>
    private static readonly TimeSpan SocketCheckInterval = TimeSpan.FromSeconds(5);

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_paths.InstancesDirectory);
        Directory.CreateDirectory(_paths.LogsDirectory);
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
        DetachFromTerminal();

        FileStream? lockFile = TryAcquireLock(_paths.LockFile(_identity.Id), out string? lockProblem);
        if (lockFile is null)
        {
            if (lockProblem is null)
            {
                return 0;
            }

            // Not another daemon: something keeps this one from the lock file, and only the log can say what.
            using FileLoggerProvider failureLog = new(_paths.LogFile(_identity.Id));
            failureLog.CreateLogger(typeof(DaemonServer).FullName!).LogError("{Problem}", lockProblem);
            return 1;
        }

        using FileLoggerProvider logProvider = new(_paths.LogFile(_identity.Id));
        using ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder
            .AddProvider(logProvider)
            .SetMinimumLevel(ReadLogLevel())
            .AddFilter("ModelContextProtocol", LogLevel.Warning)
            .AddFilter("Microsoft", LogLevel.Warning));
        ILogger logger = loggerFactory.CreateLogger<DaemonServer>();
        try
        {
            return await RunLockedAsync(loggerFactory, logger, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Standard error goes nowhere in a daemon: the log is the only place a startup failure can be read.
            logger.LogCritical(exception, "The daemon failed");
            return 1;
        }
        finally
        {
            lockFile.Dispose();
        }
    }

    private async Task<int> RunLockedAsync(ILoggerFactory loggerFactory, ILogger logger, CancellationToken cancellationToken)
    {
        logger.LogInformation("Unilens {Version} daemon starting for {Root} (pid {Pid})", BuildInfo.Version, _identity.ProjectRoot, Environment.ProcessId);
        if (_paths.StateRootWarning is { } stateRootWarning)
        {
            logger.LogWarning("{Warning}", stateRootWarning);
        }

        if (!_paths.CheckSocketPathLength(out string? socketPathProblem))
        {
            logger.LogError("{Problem}", socketPathProblem);
            return 1;
        }

        if (!_paths.TryCreateSocketDirectory(out string? socketDirectoryProblem))
        {
            logger.LogError("{Problem}", socketDirectoryProblem);
            return 1;
        }

        UnilensConfiguration configuration = UnilensConfiguration.Load(_identity.ProjectRoot);
        foreach (string warning in configuration.Warnings)
        {
            logger.LogWarning("{Warning}", warning);
        }

        using ProjectSession session = new(new ProjectSessionOptions { RootPath = _identity.ProjectRoot, Configuration = configuration }, loggerFactory);
        ServiceCollection services = new();
        services.AddSingleton(loggerFactory);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddUnilens(session, typeof(ProjectSession).Assembly, typeof(DaemonServer).Assembly);
        await using ServiceProvider provider = services.BuildServiceProvider();
        IReadOnlyList<McpServerTool> tools = ToolCatalog.Create(typeof(DaemonServer).Assembly);
        logger.LogInformation("Tools: {Tools}", string.Join(", ", tools.Select(t => t.ProtocolTool.Name)));

        string socketPath = _paths.SocketPath(_identity.Id);
        if (await IsAnsweringAsync(socketPath).ConfigureAwait(false))
        {
            // Only the holder of the lock binds this path, so whatever listens there is not a daemon of this project.
            logger.LogError("Another process listens on {Socket}; not replacing it", socketPath);
            return 1;
        }

        using Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            File.Delete(socketPath);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(64);
        }
        catch (Exception exception) when (exception is SocketException or IOException or ArgumentOutOfRangeException)
        {
            logger.LogError(exception, "Cannot listen on {Socket}", socketPath);
            return 1;
        }

        string instanceFile = _paths.InstanceFile(_identity.Id);
        InstanceInfo instance = new(Environment.ProcessId, _identity.ProjectRoot, BuildInfo.Version, socketPath, DateTimeOffset.UtcNow);
        instance.Write(instanceFile);

        // Accepting stops first; connections are closed only after the requests in flight are answered.
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        using CancellationTokenSource closingConnections = new();
        CancellationToken stopToken = linked.Token;
        InFlightRequests requests = new();
        session.StartLoading();
        List<Task> background = [.. provider.GetServices<IUnilensBackgroundTask>().Select(task => RunBackgroundAsync(task, logger, closingConnections.Token))];
        Task idle = WatchIdleAsync(configuration.Daemon.IdleTimeout, logger, stopToken);
        Task socketWatch = WatchSocketAsync(socketPath, logger, stopToken);

        List<Task> connections = [];
        try
        {
            while (!stopToken.IsCancellationRequested)
            {
                Socket client = await listener.AcceptAsync(stopToken).ConfigureAwait(false);
                connections.RemoveAll(t => t.IsCompleted);
                connections.Add(HandleConnectionAsync(client, session, provider, tools, requests, loggerFactory, logger, closingConnections.Token));
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }

        logger.LogInformation("Daemon stopping");
        _stopping.Cancel();
        StopListening(listener, instance, instanceFile, logger);
        if (!await requests.DrainAsync(DrainTimeout).ConfigureAwait(false))
        {
            logger.LogWarning("Requests still running after {Seconds} s; closing their connections", DrainTimeout.TotalSeconds);
        }

        await closingConnections.CancelAsync().ConfigureAwait(false);
        await WaitQuietly(connections.Concat(background).Append(idle).Append(socketWatch), TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        if (!await session.WaitForWritesAsync(WriteTimeout).ConfigureAwait(false))
        {
            logger.LogWarning("A write was still running after {Seconds} s", WriteTimeout.TotalSeconds);
        }

        if (InstanceInfo.Read(instanceFile)?.ProcessId == Environment.ProcessId)
        {
            TryDelete(instanceFile);
        }

        TryDelete(socketPath);
        logger.LogInformation("Daemon stopped");
        return 0;
    }

    /// <summary>
    /// Stops accepting connections. Closing the listener removes the socket file at once, while the daemon still holds the
    /// lock for up to a minute to finish its requests and writes; a client that then finds no socket file would take the
    /// daemon for one that lost its socket and end it. So the instance file says <c>stopping</c> first; when it cannot, it
    /// is deleted, and clients leave a daemon without one alone.
    /// </summary>
    internal static void StopListening(Socket listener, InstanceInfo instance, string instanceFile, ILogger logger)
    {
        try
        {
            (instance with { Stopping = true, StoppingSince = DateTimeOffset.UtcNow }).Write(instanceFile);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot mark the instance file {File} as stopping, so it is deleted: {Message}", instanceFile, exception.Message);
            TryDelete(instanceFile);
        }

        listener.Close();
    }

    /// <summary>
    /// Takes the project's lock. <c>null</c> without a problem when another daemon holds it; <c>null</c> with a problem when
    /// the lock file cannot be opened for another reason (on Windows, a file that is being deleted or is read-only).
    /// </summary>
    internal static FileStream? TryAcquireLock(string lockFile, out string? problem)
    {
        problem = null;
        try
        {
            return new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (UnauthorizedAccessException exception)
        {
            problem = $"Cannot open the lock file {lockFile}: {exception.Message}";
            return null;
        }
        catch (IOException)
        {
            // Another daemon holds the lock for this project.
            return null;
        }
    }

    private async Task HandleConnectionAsync(
        Socket client,
        ProjectSession session,
        IServiceProvider provider,
        IReadOnlyList<McpServerTool> tools,
        InFlightRequests requests,
        ILoggerFactory loggerFactory,
        ILogger logger,
        CancellationToken closeToken)
    {
        Interlocked.Increment(ref _activeConnections);
        Touch();
        int? connection = null;
        try
        {
            await using NetworkStream stream = new(client, ownsSocket: true);
            byte[]? firstLine = await LineReader.ReadLineAsync(stream, 16 << 20, closeToken).ConfigureAwait(false);
            if (firstLine is null)
            {
                return;
            }

            if (ControlProtocol.GetCommand(firstLine) is { } command)
            {
                await HandleControlAsync(command, stream, session, logger, closeToken).ConfigureAwait(false);
                return;
            }

            byte[] prefix = new byte[firstLine.Length + 1];
            firstLine.CopyTo(prefix, 0);
            prefix[^1] = (byte)'\n';
            PrefixedStream input = new(prefix, stream);
            McpServerPrimitiveCollection<McpServerTool> toolCollection = [];
            foreach (McpServerTool tool in tools)
            {
                toolCollection.Add(tool);
            }

            McpServerOptions options = new()
            {
                ServerInfo = new Implementation { Name = "unilens", Version = BuildInfo.Version },
                // Per connection: the daemon outlives sessions, and Unity may write the project files in the meantime.
                ServerInstructions = ProjectInstructions.For(_identity.ProjectRoot),
                ToolCollection = toolCollection,
            };
            ToolArguments.Register(options);
            connection = requests.Track(options);
            StreamServerTransport transport = new(input, stream, "unilens", loggerFactory);
            await using McpServer server = McpServer.Create(transport, options, loggerFactory, provider);
            await server.RunAsync(closeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The daemon is stopping.
        }
        catch (Exception exception) when (exception is IOException or SocketException or InvalidDataException)
        {
            logger.LogDebug("Connection closed: {Message}", exception.Message);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Connection failed");
        }
        finally
        {
            if (connection is { } number)
            {
                requests.Close(number);
            }

            Interlocked.Decrement(ref _activeConnections);
            Touch();
        }
    }

    private async Task HandleControlAsync(string command, NetworkStream stream, ProjectSession session, ILogger logger, CancellationToken stopToken)
    {
        Dictionary<string, object?> reply = new()
        {
            ["ok"] = true,
            ["pid"] = Environment.ProcessId,
            ["version"] = BuildInfo.Version,
            ["projectRoot"] = _identity.ProjectRoot,
            ["state"] = session.State.ToString(),
        };
        if (command == ControlProtocol.Stop)
        {
            logger.LogInformation("Stop requested");
        }
        else if (command != ControlProtocol.Ping)
        {
            reply["ok"] = false;
            reply["error"] = $"unknown command '{command}'";
        }

        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply) + "\n");
        await stream.WriteAsync(bytes, stopToken).ConfigureAwait(false);
        await stream.FlushAsync(stopToken).ConfigureAwait(false);
        if (command == ControlProtocol.Stop)
        {
            _stopping.Cancel();
        }
    }

    private async Task WatchIdleAsync(TimeSpan idleTimeout, ILogger logger, CancellationToken stopToken)
    {
        TimeSpan interval = TimeSpan.FromSeconds(Math.Clamp(idleTimeout.TotalSeconds / 4, 1, 30));
        try
        {
            while (!stopToken.IsCancellationRequested)
            {
                await Task.Delay(interval, stopToken).ConfigureAwait(false);
                TimeSpan idleFor = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastActivityTicks));
                if (Volatile.Read(ref _activeConnections) == 0 && idleFor >= idleTimeout)
                {
                    logger.LogInformation("No connection for {Minutes:0.#} minutes; stopping", idleFor.TotalMinutes);
                    _stopping.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>
    /// Stops the daemon when its socket disappears (a temporary folder cleaned while it runs): no client can reach it any
    /// more, and while it holds the lock no new daemon can start.
    /// </summary>
    private async Task WatchSocketAsync(string socketPath, ILogger logger, CancellationToken stopToken)
    {
        try
        {
            while (!stopToken.IsCancellationRequested)
            {
                await Task.Delay(SocketCheckInterval, stopToken).ConfigureAwait(false);
                if (!File.Exists(socketPath))
                {
                    logger.LogWarning("The socket {Socket} was removed; stopping so that the next client starts a new daemon", socketPath);
                    _stopping.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>Whether a process accepts connections on the socket path.</summary>
    private static async Task<bool> IsAnsweringAsync(string socketPath)
    {
        if (!File.Exists(socketPath))
        {
            return false;
        }

        using Socket probe = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(1));
        try
        {
            await probe.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task RunBackgroundAsync(IUnilensBackgroundTask task, ILogger logger, CancellationToken stopToken)
    {
        try
        {
            await Task.Run(() => task.RunAsync(stopToken), stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Background task {Task} failed", task.GetType().Name);
        }
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivityTicks, Stopwatch.GetTimestamp());

    private static async Task WaitQuietly(IEnumerable<Task> tasks, TimeSpan timeout)
    {
        try
        {
            await Task.WhenAll(tasks).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Shutdown waits a moment for connections; their failures are already logged.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A stale file is cleaned up by the next daemon.
        }
    }

    private static LogLevel ReadLogLevel() =>
        Enum.TryParse(Environment.GetEnvironmentVariable("UNILENS_LOG_LEVEL"), ignoreCase: true, out LogLevel level) ? level : LogLevel.Information;

    /// <summary>
    /// Starts a new session so that signals to the starting terminal or process group do not reach the daemon. On Windows
    /// there is nothing to do: the starter creates the daemon without a console and in a process group of its own
    /// (<see cref="DaemonStarter"/>), so no console control event reaches it, and a daemon run by hand in a terminal stays
    /// attached to it, as one does on macOS and Linux when it leads its process group.
    /// </summary>
    private static void DetachFromTerminal()
    {
        if (!OperatingSystem.IsWindows())
        {
            _ = SetSid();
        }
    }

    // A plain P/Invoke: LibraryImport would need unsafe code for this one call.
    [DllImport("libc", EntryPoint = "setsid")]
    private static extern int SetSid();
}

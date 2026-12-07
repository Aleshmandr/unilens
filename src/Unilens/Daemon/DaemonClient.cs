using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Unilens.Instances;

namespace Unilens.Daemon;

/// <summary>Finds, starts, connects to and stops the daemon of one Unity project.</summary>
internal sealed class DaemonClient
{
    /// <summary>The command that runs the daemon.</summary>
    public const string DaemonCommand = "daemon";

    /// <summary>The hidden command of the starter that clients run on Windows instead of the daemon (see <see cref="DaemonStarter"/>).</summary>
    public const string StarterCommand = "__start-daemon";

    /// <summary>How long a client waits for a daemon it started to open its socket.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How often a client starts a daemon while waiting for one: again when the first found a stopping daemon.</summary>
    private const int MaxStarts = 3;

    private const int SigTerm = 15;

    /// <summary>How much later than its instance file says a daemon's process may have started (clocks and rounding).</summary>
    private static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(2);

    public DaemonClient(DaemonIdentity identity, InstancePaths paths)
    {
        Identity = identity;
        Paths = paths;
    }

    public DaemonIdentity Identity { get; }

    public InstancePaths Paths { get; }

    /// <summary>The executable that runs the daemon (this process's, unless a test names another).</summary>
    internal string? ExecutablePath { get; init; } = Environment.ProcessPath;

    /// <summary>
    /// On Windows, whether the path of a process's executable shows a Unilens daemon, before an unreachable one is ended
    /// (tests stand in other programs).
    /// </summary>
    internal Func<string, bool> IsDaemonExecutable { get; init; } = IsUnilensExecutable;

    /// <summary>
    /// On Windows, how long a daemon that lost its socket is given to notice it (it checks every 5 s) and stop by itself,
    /// finishing what it still serves, before it is ended (tests shorten it).
    /// </summary>
    internal TimeSpan OrphanGrace { get; init; } = TimeSpan.FromSeconds(7);

    /// <summary>The instance file of the project's daemon, or <c>null</c>.</summary>
    public InstanceInfo? ReadInstance() => InstanceInfo.Read(Paths.InstanceFile(Identity.Id));

    /// <summary>Whether a daemon runs for the project: it holds the project's lock.</summary>
    public bool IsDaemonRunning() => Paths.IsLockHeld(Identity.Id);

    /// <summary>Connects to the running daemon; <c>null</c> when none answers.</summary>
    public async Task<NetworkStream?> TryConnectAsync(CancellationToken cancellationToken)
    {
        string socketPath = ReadInstance()?.SocketPath ?? Paths.SocketPath(Identity.Id);
        if (!File.Exists(socketPath))
        {
            return null;
        }

        // A socket in a folder another user can write to may belong to that user, who would then see every request.
        if (PathComparer.Instance.Equals(Path.GetDirectoryName(socketPath), Paths.SocketDirectory) && !Paths.CheckSocketDirectory(out _))
        {
            return null;
        }

        Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (SocketException)
        {
            socket.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Connects to a daemon of this version, starting one when none runs. An older daemon is asked to stop first; a newer
    /// one is used as is. Returns <c>null</c> when no daemon could be reached within <see cref="StartTimeout"/>, or when
    /// the daemon it started failed (its log says why).
    /// </summary>
    public async Task<NetworkStream?> ConnectOrStartAsync(CancellationToken cancellationToken)
    {
        InstanceInfo? instance = ReadInstance();
        if (instance is not null && BuildInfo.Compare(instance.Version, BuildInfo.Version) < 0)
        {
            await StopAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }

        NetworkStream? stream = await TryConnectAsync(cancellationToken).ConfigureAwait(false);
        if (stream is not null)
        {
            return stream;
        }

        // A daemon that holds the lock but lost its socket (a cleaned temporary folder) would keep every new daemon out.
        if (ReadInstance() is { } orphan)
        {
            await TerminateIfOrphanedAsync(orphan, cancellationToken).ConfigureAwait(false);
        }

        StartedDaemon? daemon = await StartDaemonAsync(cancellationToken).ConfigureAwait(false);
        if (daemon is null)
        {
            return null;
        }

        try
        {
            int starts = 1;
            Stopwatch stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < StartTimeout)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                stream = await TryConnectAsync(cancellationToken).ConfigureAwait(false);
                if (stream is not null)
                {
                    return stream;
                }

                if (daemon.ExitCode is not { } exitCode)
                {
                    continue;
                }

                if (exitCode != 0)
                {
                    return null;
                }

                // It found the lock taken. Wait for that daemon's socket, or start again once a stopping daemon let go.
                if (!IsDaemonRunning() && starts < MaxStarts)
                {
                    daemon.Dispose();
                    daemon = await StartDaemonAsync(cancellationToken).ConfigureAwait(false);
                    starts++;
                    if (daemon is null)
                    {
                        return null;
                    }
                }
            }

            return null;
        }
        finally
        {
            daemon?.Dispose();
        }
    }

    /// <summary>Sends a control command and returns the JSON reply; <c>null</c> when no daemon answers.</summary>
    public async Task<JsonElement?> SendControlAsync(string command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await using NetworkStream? stream = await TryConnectAsync(timeoutSource.Token).ConfigureAwait(false);
            if (stream is null)
            {
                return null;
            }

            await stream.WriteAsync(ControlProtocol.Request(command), timeoutSource.Token).ConfigureAwait(false);
            byte[]? line = await LineReader.ReadLineAsync(stream, 1 << 20, timeoutSource.Token).ConfigureAwait(false);
            if (line is null)
            {
                return null;
            }

            using JsonDocument document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Asks the daemon to stop and waits until it has let go of the project's lock. A daemon that cannot be reached and is
    /// not stopping already is sent SIGTERM (ended on Windows); a stale instance file (no daemon holds the lock) is deleted. True when no daemon
    /// runs afterwards.
    /// </summary>
    public async Task<bool> StopAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        InstanceInfo? instance = ReadInstance();
        if (!IsDaemonRunning())
        {
            // Nothing holds the lock, so the pid in the file (if any) is not a daemon: it may belong to any process now.
            DeleteStaleInstanceFile();
            return true;
        }

        JsonElement? reply = await SendControlAsync(ControlProtocol.Stop, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        if (reply is null && instance is not null)
        {
            await TerminateIfOrphanedAsync(instance, cancellationToken).ConfigureAwait(false);
        }

        Stopwatch stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            // A client may start the next daemon as soon as this one stops listening, so its exit is what counts.
            if (!IsDaemonRunning() || (instance is not null && !IsProcessOf(instance)))
            {
                DeleteStaleInstanceFile();
                return true;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>Deletes the instance file when no daemon holds the lock (a daemon that was killed left it behind).</summary>
    public void DeleteStaleInstanceFile()
    {
        try
        {
            if (!IsDaemonRunning())
            {
                File.Delete(Paths.InstanceFile(Identity.Id));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next daemon overwrites it.
        }
    }

    /// <summary>
    /// Sends SIGTERM to the daemon of an instance file when it holds the lock but its socket is gone, so no client can
    /// reach it; on Windows, which has no signals, ends that process alone once it has had <see cref="OrphanGrace"/> to
    /// stop by itself. Never a daemon that is stopping, which may be finishing a write, nor a pid that now belongs to
    /// another program.
    /// </summary>
    private async Task TerminateIfOrphanedAsync(InstanceInfo instance, CancellationToken cancellationToken)
    {
        if (!IsProcessOf(instance) || !IsOrphaned(instance))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            // Ending a process is no signal it can handle: a daemon that lost its socket still serves the sessions it has
            // and may be in a write. It stops by itself once it notices, which ends the wait.
            Stopwatch waited = Stopwatch.StartNew();
            while (waited.Elapsed < OrphanGrace)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
                if (!IsOrphaned(instance))
                {
                    return;
                }
            }

            // Checked again on the handle that ends it, with the executable too: a pid is reused soon on Windows.
            await WindowsProcesses.TerminateIfDaemonAsync(
                instance.ProcessId,
                instance.StartTime + StartTimeTolerance,
                IsDaemonExecutable,
                TimeSpan.FromSeconds(5),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        _ = Kill(instance.ProcessId, SigTerm);
    }

    /// <summary>
    /// Whether the daemon of <paramref name="instance"/> holds the lock without a socket file and is not stopping. A
    /// stopping daemon has no socket file either: closing its listener removed it. It marks its instance file before that,
    /// so the file read now, after the socket was seen gone, tells. A file that is gone or names another start belongs to
    /// a daemon that has just finished, or to the next one.
    /// </summary>
    private bool IsOrphaned(InstanceInfo instance) =>
        !File.Exists(instance.SocketPath)
        && IsDaemonRunning()
        && ReadInstance() is { IsStopping: false } current
        && current.ProcessId == instance.ProcessId
        && current.StartTime == instance.StartTime;

    /// <summary>
    /// Whether the pid of an instance file still names the daemon that wrote it: a process that started before the file
    /// was written, not a later one that reused the pid.
    /// </summary>
    private static bool IsProcessOf(InstanceInfo instance)
    {
        try
        {
            using Process process = Process.GetProcessById(instance.ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime() <= instance.StartTime.UtcDateTime + StartTimeTolerance;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether an executable runs Unilens: <c>unilens</c> (an installed build, a plugin's build), or the executable of this
    /// process (the <c>dotnet</c> host of a development run).
    /// </summary>
    private static bool IsUnilensExecutable(string path) =>
        Path.GetFileNameWithoutExtension(path).Equals("unilens", StringComparison.OrdinalIgnoreCase)
        || (Environment.ProcessPath is { } own && PathComparer.Instance.Equals(path, own));

    /// <summary>
    /// Starts the daemon detached from this process: on macOS and Linux <c>unilens daemon --project &lt;root&gt;</c>
    /// itself, which leaves this process's session; on Windows through <see cref="DaemonStarter"/>. <c>null</c> when it
    /// cannot be started.
    /// </summary>
    private async Task<StartedDaemon?> StartDaemonAsync(CancellationToken cancellationToken)
    {
        ProcessStartInfo? startInfo = CreateDaemonStartInfo();
        if (startInfo is null)
        {
            return null;
        }

        try
        {
            // The working directory must exist before the daemon starts; the daemon creates the rest of the state root.
            Directory.CreateDirectory(Paths.StateRoot);
            if (OperatingSystem.IsWindows())
            {
                (int? exitCode, SafeProcessHandle? daemon, bool exited) = await DaemonStarter.StartAsync(startInfo, cancellationToken).ConfigureAwait(false);

                // A daemon that ended just after the starter's window left no code to read. Taken as 0, as when it found
                // another daemon: the wait then goes on while the lock is held and starts a daemon again once it is free,
                // which a failed start (1) only costs one more start. The lock alone cannot tell them apart: the other
                // daemon may let go of it at any moment.
                return new StartedDaemon(exitCode ?? (exited ? 0 : null), daemon);
            }

            Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            // The daemon never uses its standard streams; closing our ends detaches it from this process.
            process.StandardInput.Close();
            process.StandardOutput.Close();
            process.StandardError.Close();
            return new StartedDaemon(process);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// What <see cref="StartDaemonAsync"/> starts: the daemon, or on Windows its starter (<c>__start-daemon</c>);
    /// <c>null</c> when the executable's path is unknown. See <see cref="CreateStartInfo"/>.
    /// </summary>
    internal ProcessStartInfo? CreateDaemonStartInfo() =>
        CreateStartInfo(OperatingSystem.IsWindows() ? StarterCommand : DaemonCommand, Identity.ProjectRoot, Paths, ExecutablePath);

    /// <summary>
    /// <c>&lt;executable&gt; &lt;command&gt; --project &lt;root&gt;</c>; <c>null</c> when the executable's path is unknown. It
    /// runs in the state root, with that root as an absolute <c>UNILENS_HOME</c>: a relative one would otherwise resolve
    /// against the daemon's working directory instead of the client's, and on Windows a process's working directory
    /// cannot be renamed or deleted, as a project folder (a worktree) may need to be.
    /// </summary>
    internal static ProcessStartInfo? CreateStartInfo(string command, string projectRoot, InstancePaths paths, string? executablePath)
    {
        if (executablePath is null)
        {
            return null;
        }

        ProcessStartInfo startInfo = new(executablePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = paths.StateRoot,
        };
        startInfo.Environment[InstancePaths.HomeVariable] = paths.StateRoot;

        // Under "dotnet unilens.dll" the process is the host; pass the application assembly first.
        if (Path.GetFileNameWithoutExtension(executablePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(typeof(BuildInfo).Assembly.Location);
        }

        startInfo.ArgumentList.Add(command);
        startInfo.ArgumentList.Add("--project");
        startInfo.ArgumentList.Add(projectRoot);
        return startInfo;
    }

    /// <summary>Reads a UTF-8 line reply as text, for diagnostics.</summary>
    public static string Describe(JsonElement? reply) => reply is { } value ? Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(value)) : "(no reply)";

    // A plain P/Invoke: LibraryImport would need unsafe code for this one call.
    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Kill(int processId, int signal);

    /// <summary>
    /// A daemon this client started, followed until it exits. On Windows it is known through its starter: the daemon's
    /// exit code when it ended within the starter's window or before the starter's child was looked for, or else a handle
    /// of the daemon (without one, when the lookup failed, the client waits for the socket until its time runs out).
    /// </summary>
    private sealed class StartedDaemon : IDisposable
    {
        private readonly Process? _process;
        private readonly SafeProcessHandle? _handle;
        private int? _exitCode;

        public StartedDaemon(Process process) => _process = process;

        public StartedDaemon(int? exitCode, SafeProcessHandle? handle)
        {
            _exitCode = exitCode;
            _handle = handle;
        }

        /// <summary>The daemon's exit code once it has exited; <c>null</c> while it runs, or when it cannot be followed.</summary>
        public int? ExitCode
        {
            get
            {
                if (_exitCode is null && _process is { HasExited: true })
                {
                    _exitCode = _process.ExitCode;
                }
                else if (_exitCode is null && _handle is not null && OperatingSystem.IsWindows())
                {
                    _exitCode = WindowsProcesses.TryGetExitCode(_handle);
                }

                return _exitCode;
            }
        }

        public void Dispose()
        {
            _process?.Dispose();
            _handle?.Dispose();
        }
    }
}

using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Unilens.Instances;

namespace Unilens.Daemon;

/// <summary>Finds, starts, connects to and stops the daemon of one Unity project.</summary>
internal sealed class DaemonClient
{
    /// <summary>How long a client waits for a daemon it started to open its socket.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How often a client starts a daemon while waiting for one: again when the first found a stopping daemon.</summary>
    private const int MaxStarts = 3;

    private const int SigTerm = 15;

    public DaemonClient(DaemonIdentity identity, InstancePaths paths)
    {
        Identity = identity;
        Paths = paths;
    }

    public DaemonIdentity Identity { get; }

    public InstancePaths Paths { get; }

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
            TerminateIfOrphaned(orphan);
        }

        Process? daemon = StartDaemon();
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

                if (!daemon.HasExited)
                {
                    continue;
                }

                if (daemon.ExitCode != 0)
                {
                    return null;
                }

                // It found the lock taken. Wait for that daemon's socket, or start again once a stopping daemon let go.
                if (!IsDaemonRunning() && starts < MaxStarts)
                {
                    daemon.Dispose();
                    daemon = StartDaemon();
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
    /// Asks the daemon to stop and waits until it has let go of the project's lock. A daemon that cannot be reached is
    /// sent SIGTERM; a stale instance file (no daemon holds the lock) is deleted. True when no daemon runs afterwards.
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
            TerminateIfOrphaned(instance);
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
    /// reach it. A daemon that is stopping keeps its socket file until it lets go of the lock, so it is never signalled
    /// while it finishes its requests; nor is a pid that now belongs to another program.
    /// </summary>
    private void TerminateIfOrphaned(InstanceInfo instance)
    {
        if (OperatingSystem.IsWindows() || File.Exists(instance.SocketPath) || !IsDaemonRunning() || !IsProcessOf(instance))
        {
            return;
        }

        _ = Kill(instance.ProcessId, SigTerm);
    }

    /// <summary>
    /// Whether the pid of an instance file still names the daemon that wrote it: a process that started before the file
    /// was written, not a later one that reused the pid.
    /// </summary>
    private static bool IsProcessOf(InstanceInfo instance)
    {
        try
        {
            using Process process = Process.GetProcessById(instance.ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime() <= instance.StartTime.UtcDateTime + TimeSpan.FromSeconds(2);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Starts <c>unilens daemon --project &lt;root&gt;</c> detached from this process's standard streams.</summary>
    public Process? StartDaemon()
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
            Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            // The daemon never uses its standard streams; closing our ends detaches it from this process.
            process.StandardInput.Close();
            process.StandardOutput.Close();
            process.StandardError.Close();
            return process;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// How <see cref="StartDaemon"/> starts the daemon; <c>null</c> when this process's path is unknown. The daemon runs
    /// in the state root, with that root as an absolute <c>UNILENS_HOME</c>: a relative one would otherwise resolve
    /// against the daemon's working directory instead of the client's, and on Windows a process's working directory
    /// cannot be renamed or deleted, as a project folder (a worktree) may need to be.
    /// </summary>
    internal ProcessStartInfo? CreateDaemonStartInfo()
    {
        string? processPath = Environment.ProcessPath;
        if (processPath is null)
        {
            return null;
        }

        ProcessStartInfo startInfo = new(processPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Paths.StateRoot,
        };
        startInfo.Environment[InstancePaths.HomeVariable] = Paths.StateRoot;

        // Under "dotnet unilens.dll" the process is the host; pass the application assembly first.
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(typeof(BuildInfo).Assembly.Location);
        }

        startInfo.ArgumentList.Add("daemon");
        startInfo.ArgumentList.Add("--project");
        startInfo.ArgumentList.Add(Identity.ProjectRoot);
        return startInfo;
    }

    /// <summary>Reads a UTF-8 line reply as text, for diagnostics.</summary>
    public static string Describe(JsonElement? reply) => reply is { } value ? Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(value)) : "(no reply)";

    // A plain P/Invoke: LibraryImport would need unsafe code for this one call.
    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Kill(int processId, int signal);
}

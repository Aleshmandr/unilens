using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Unilens.Instances;

/// <summary>
/// The identity of a daemon: the normalized project root and the instance id derived from it (the first 16 hex
/// characters of the SHA-256 of the root's UTF-8 bytes).
/// </summary>
public sealed record DaemonIdentity(string ProjectRoot, string Id)
{
    /// <summary>
    /// Normalizes <paramref name="projectRoot"/> (full path, symbolic links resolved, no trailing separator, real case on
    /// case-insensitive file systems) and derives the id, so every spelling of one folder gets one daemon.
    /// </summary>
    public static DaemonIdentity Create(string projectRoot)
    {
        string root = PathUtilities.GetRealCase(PathUtilities.ResolveLinks(projectRoot));
        return new DaemonIdentity(root, ComputeId(root));
    }

    /// <summary>The id of an already normalized root.</summary>
    public static string ComputeId(string normalizedRoot)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedRoot));
        return Convert.ToHexStringLower(hash)[..16];
    }
}

/// <summary>
/// Where daemons keep their files. The state root is <c>~/.unilens</c> unless <c>UNILENS_HOME</c> is set. Sockets live
/// in a folder of their own, because macOS limits socket paths to 104 bytes: <c>$XDG_RUNTIME_DIR/unilens</c> when that
/// is set, otherwise <c>&lt;temp&gt;/unilens-&lt;uid&gt;</c>, private to the user. A socket's name carries a key of the
/// state root, so daemons of different state roots never share a socket.
/// </summary>
public sealed class InstancePaths
{
    /// <summary>The environment variable that overrides the state root.</summary>
    public const string HomeVariable = "UNILENS_HOME";

    private const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public InstancePaths(string stateRoot, string socketDirectory)
    {
        StateRoot = stateRoot;
        SocketDirectory = socketDirectory;
        HomeKey = DaemonIdentity.ComputeId(stateRoot)[..8];
    }

    /// <summary>Paths from the environment: <c>UNILENS_HOME</c> or <c>~/.unilens</c>, and the user's socket folder.</summary>
    public static InstancePaths Default => new(
        ResolveStateRoot(Environment.GetEnvironmentVariable(HomeVariable), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
        DefaultSocketDirectory());

    /// <summary>
    /// The state root for a value of <c>UNILENS_HOME</c> and the user's home folder, always a full path: a client hands it
    /// to the daemon it starts as <c>UNILENS_HOME</c>, and both must hash the same spelling into the home key.
    /// </summary>
    internal static string ResolveStateRoot(string? home, string userProfile) =>
        Path.GetFullPath(!string.IsNullOrWhiteSpace(home) ? home : Path.Combine(userProfile, ".unilens"));

    /// <summary>The state root.</summary>
    public string StateRoot { get; }

    /// <summary>The folder of sockets.</summary>
    public string SocketDirectory { get; }

    /// <summary>The first 8 hex characters of the SHA-256 of the state root, part of every socket name.</summary>
    public string HomeKey { get; }

    /// <summary><c>&lt;state&gt;/instances</c>.</summary>
    public string InstancesDirectory => Path.Combine(StateRoot, "instances");

    /// <summary><c>&lt;state&gt;/logs</c>.</summary>
    public string LogsDirectory => Path.Combine(StateRoot, "logs");

    /// <summary><c>instances/&lt;id&gt;.json</c>: pid, root, version, socket, start time.</summary>
    public string InstanceFile(string id) => Path.Combine(InstancesDirectory, id + ".json");

    /// <summary><c>instances/&lt;id&gt;.lock</c>: held exclusively while the daemon runs.</summary>
    public string LockFile(string id) => Path.Combine(InstancesDirectory, id + ".lock");

    /// <summary><c>logs/&lt;id&gt;.log</c>.</summary>
    public string LogFile(string id) => Path.Combine(LogsDirectory, id + ".log");

    /// <summary><c>&lt;sockets&gt;/&lt;id&gt;-&lt;home key&gt;.sock</c>.</summary>
    public string SocketPath(string id) => Path.Combine(SocketDirectory, $"{id}-{HomeKey}.sock");

    /// <summary>
    /// Whether a daemon holds the lock of <paramref name="id"/>: the lock, not the pid in the instance file, tells whether
    /// a daemon runs, because a pid is reused after a crash or a reboot.
    /// </summary>
    public bool IsLockHeld(string id)
    {
        try
        {
            using FileStream probe = new(LockFile(id), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Creates the socket folder private to the user (mode 0700) when it is missing, and checks that it is safe to listen
    /// in: see <see cref="CheckSocketDirectory"/>.
    /// </summary>
    public bool TryCreateSocketDirectory([NotNullWhen(false)] out string? problem)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(SocketDirectory);
            }
            else
            {
                Directory.CreateDirectory(SocketDirectory, PrivateDirectoryMode);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            problem = $"Cannot create the socket folder {SocketDirectory}: {exception.Message}";
            return false;
        }

        return CheckSocketDirectory(out problem);
    }

    /// <summary>
    /// Whether the socket folder belongs to this user alone: a real folder (not a symbolic link) that only its owner can
    /// enter. A folder of this user that others can enter is made private; a folder of another user is refused, because
    /// that user could replace the sockets in it.
    /// </summary>
    public bool CheckSocketDirectory([NotNullWhen(false)] out string? problem)
    {
        problem = null;
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        DirectoryInfo directory = new(SocketDirectory);
        try
        {
            if (directory.LinkTarget is not null)
            {
                problem = $"The socket folder {SocketDirectory} is a symbolic link; remove it.";
                return false;
            }

            if (!directory.Exists)
            {
                problem = $"The socket folder {SocketDirectory} does not exist.";
                return false;
            }

            // Only the owner may change the mode, so this both makes the folder private and proves that it is ours.
            File.SetUnixFileMode(SocketDirectory, PrivateDirectoryMode);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            problem = $"The socket folder {SocketDirectory} belongs to another user; remove it or set TMPDIR.";
            return false;
        }
        catch (IOException exception)
        {
            problem = $"Cannot check the socket folder {SocketDirectory}: {exception.Message}";
            return false;
        }
    }

    private static string DefaultSocketDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Path.GetTempPath(), "unilens");
        }

        // A per-user runtime folder is private already and is not cleaned by age.
        string? runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtime) && Path.IsPathFullyQualified(runtime) && Directory.Exists(runtime))
        {
            return Path.Combine(runtime, "unilens");
        }

        return Path.Combine(Path.GetTempPath(), $"unilens-{GetEffectiveUserId()}");
    }

    // A plain P/Invoke: LibraryImport would need unsafe code for this one call.
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();
}

/// <summary>The content of <c>instances/&lt;id&gt;.json</c>.</summary>
public sealed record InstanceInfo(
    [property: JsonPropertyName("pid")] int ProcessId,
    [property: JsonPropertyName("projectRoot")] string ProjectRoot,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("socket")] string SocketPath,
    [property: JsonPropertyName("startTime")] DateTimeOffset StartTime)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Reads an instance file; <c>null</c> when it is missing or unreadable.</summary>
    public static InstanceInfo? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<InstanceInfo>(File.ReadAllText(path), Options) : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Writes the instance file atomically (write to a temporary file, then rename).</summary>
    public void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, Options));
        File.Move(temporary, path, overwrite: true);
    }
}

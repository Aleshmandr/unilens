using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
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
/// in a folder of their own. On macOS and Linux it lies outside the state root, because macOS limits socket paths to 104
/// bytes: <c>$XDG_RUNTIME_DIR/unilens</c> when that is set, otherwise <c>&lt;temp&gt;/unilens-&lt;uid&gt;</c>, private to
/// the user. On Windows it is <c>&lt;state root&gt;\sockets</c>: the temporary folder lies under AppData, where sockets
/// fail inside the Claude desktop app's container. A socket's name carries a key of the state root, so daemons of
/// different state roots never share a socket.
/// </summary>
public sealed class InstancePaths
{
    /// <summary>The environment variable that overrides the state root.</summary>
    public const string HomeVariable = "UNILENS_HOME";

    private const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>An instance id of the length every id has, for the checks that hold for every socket of a folder.</summary>
    private static readonly string SampleId = new('0', 16);

    public InstancePaths(string stateRoot, string socketDirectory)
    {
        StateRoot = stateRoot;
        SocketDirectory = socketDirectory;
        HomeKey = DaemonIdentity.ComputeId(stateRoot)[..8];
    }

    /// <summary>Paths from the environment: <c>UNILENS_HOME</c> or <c>~/.unilens</c>, and the user's socket folder.</summary>
    public static InstancePaths Default
    {
        get
        {
            string stateRoot = ResolveStateRoot(Environment.GetEnvironmentVariable(HomeVariable), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            return new InstancePaths(stateRoot, DefaultSocketDirectory(stateRoot));
        }
    }

    /// <summary>
    /// The state root for a value of <c>UNILENS_HOME</c> and the user's home folder, always a full path: a client hands it
    /// to the daemon it starts as <c>UNILENS_HOME</c>, and both must hash the same spelling into the home key.
    /// </summary>
    internal static string ResolveStateRoot(string? home, string userProfile)
    {
        string root = Path.GetFullPath(!string.IsNullOrWhiteSpace(home) ? home : Path.Combine(userProfile, ".unilens"));

        // On Windows one folder has many spellings (the drive letter's case, 8.3 names, the case of its names); two
        // clients that spell UNILENS_HOME differently share its instance files and must also compute one socket name.
        return OperatingSystem.IsWindows() ? PathUtilities.GetRealCase(root) : root;
    }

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
    /// Creates the socket folder private to the user (mode 0700; on Windows owned by the user) when it is missing, and
    /// checks that it is safe to listen in: see <see cref="CheckSocketDirectory"/>.
    /// </summary>
    public bool TryCreateSocketDirectory([NotNullWhen(false)] out string? problem)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                bool existed = Directory.Exists(SocketDirectory);
                Directory.CreateDirectory(SocketDirectory);
                if (!existed)
                {
                    ClaimOwnership(SocketDirectory);
                }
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
    /// that user could replace the sockets in it. On Windows: a real folder (no symbolic link or junction) whose owner is
    /// this user.
    /// </summary>
    public bool CheckSocketDirectory([NotNullWhen(false)] out string? problem)
    {
        problem = null;
        if (OperatingSystem.IsWindows())
        {
            return CheckWindowsSocketDirectory(out problem);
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

    /// <summary>
    /// Whether a socket in <see cref="SocketDirectory"/> fits the system's limit on socket paths (107 bytes of UTF-8 on
    /// Windows and Linux, 103 on macOS). Every socket name has the same length, so the answer holds for every project.
    /// </summary>
    public bool CheckSocketPathLength([NotNullWhen(false)] out string? problem)
    {
        string path = SocketPath(SampleId);
        try
        {
            // The runtime knows the limit of this system: its endpoint refuses a longer path.
            _ = new UnixDomainSocketEndPoint(path);
            problem = null;
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            string remedy = OperatingSystem.IsWindows()
                ? $"set {HomeVariable} to a shorter folder (the sockets are in its subfolder sockets)"
                : "set TMPDIR or XDG_RUNTIME_DIR to a shorter folder";
            problem = $"The socket paths in {SocketDirectory} are {Encoding.UTF8.GetByteCount(path)} bytes of UTF-8, longer than " +
                $"this system allows (107 bytes on Windows and Linux, 103 on macOS); {remedy}.";
            return false;
        }
    }

    /// <summary>
    /// On Windows, why the state root is a poor place: under AppData, the Claude desktop app's container breaks sockets and
    /// hides the files written there from programs outside the app. <c>null</c> elsewhere, and on other systems.
    /// </summary>
    public string? StateRootWarning => DescribeAppDataStateRoot(StateRoot);

    /// <summary>
    /// A reason, known without a daemon's log, why no daemon of this state root can serve: a socket path too long for the
    /// system, a socket folder that is not safe, or (on Windows) a state root under AppData. <c>null</c> when none is known.
    /// </summary>
    public string? FindProblem()
    {
        if (!CheckSocketPathLength(out string? problem))
        {
            return problem;
        }

        if (Directory.Exists(SocketDirectory) && !CheckSocketDirectory(out problem))
        {
            return problem;
        }

        return StateRootWarning;
    }

    /// <summary>The default socket folder for <paramref name="stateRoot"/>: see <see cref="InstancePaths"/>.</summary>
    internal static string DefaultSocketDirectory(string stateRoot)
    {
        if (OperatingSystem.IsWindows())
        {
            // Not the temporary folder under AppData: sockets there fail inside the desktop app's container, and a client
            // inside the container and one outside must reach the same socket.
            return Path.Combine(stateRoot, "sockets");
        }

        // A per-user runtime folder is private already and is not cleaned by age.
        string? runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtime) && Path.IsPathFullyQualified(runtime) && Directory.Exists(runtime))
        {
            return Path.Combine(runtime, "unilens");
        }

        return Path.Combine(Path.GetTempPath(), $"unilens-{GetEffectiveUserId()}");
    }

    /// <summary>The warning of <see cref="StateRootWarning"/> for <paramref name="stateRoot"/>.</summary>
    internal static string? DescribeAppDataStateRoot(string stateRoot)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        string[] appData =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        ];
        bool underAppData = appData.Any(folder => folder.Length > 0 && PathUtilities.IsUnder(stateRoot, folder)) || HasAppDataSegments(stateRoot);
        return underAppData
            ? $"The state folder {stateRoot} lies under AppData: in the Claude desktop app, sockets there fail and the files " +
                $"written there are hidden from programs outside the app. Set {HomeVariable} to a folder outside AppData."
            : null;
    }

    /// <summary>
    /// Whether a path runs through <c>AppData\Local</c> or <c>AppData\Roaming</c>, also when the profile folder is spelled
    /// in the 8.3 form (<c>C:\Users\ALEXAN~1\AppData\Local</c>, as the desktop app's <c>TEMP</c> is).
    /// </summary>
    private static bool HasAppDataSegments(string path)
    {
        string[] segments = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int index = 0; index + 1 < segments.Length; index++)
        {
            if (segments[index].Equals("AppData", StringComparison.OrdinalIgnoreCase)
                && (segments[index + 1].Equals("Local", StringComparison.OrdinalIgnoreCase) || segments[index + 1].Equals("Roaming", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private bool CheckWindowsSocketDirectory([NotNullWhen(false)] out string? problem)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(SocketDirectory);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                problem = $"The socket folder {SocketDirectory} is a symbolic link or a junction; remove it.";
                return false;
            }

            if ((attributes & FileAttributes.Directory) == 0)
            {
                problem = $"The socket folder {SocketDirectory} is a file; remove it.";
                return false;
            }

            IdentityReference? owner = new DirectoryInfo(SocketDirectory).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            using WindowsIdentity current = WindowsIdentity.GetCurrent();
            // The token's default owner counts as this user: an elevated process creates folders owned by Administrators.
            if (owner is not null && (owner.Equals(current.User) || owner.Equals(current.Owner)))
            {
                problem = null;
                return true;
            }

            problem = $"The socket folder {SocketDirectory} belongs to {DescribeAccount(owner)}, not to {current.Name}, and its " +
                $"owner could replace the sockets in it; remove it, or set {HomeVariable} to a folder of your own.";
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            problem = $"The socket folder {SocketDirectory} does not exist.";
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            problem = $"Cannot check the owner of the socket folder {SocketDirectory}: {exception.Message}";
            return false;
        }
    }

    /// <summary>
    /// Makes this user the owner of a folder it has just created. An elevated process creates folders owned by
    /// Administrators, which a process of the same user that is not elevated would refuse.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void ClaimOwnership(string folder)
    {
        try
        {
            using WindowsIdentity current = WindowsIdentity.GetCurrent();
            DirectoryInfo directory = new(folder);
            DirectorySecurity security = directory.GetAccessControl(AccessControlSections.Owner);
            if (current.User is { } user && !user.Equals(security.GetOwner(typeof(SecurityIdentifier))))
            {
                // Only the owner changes: the folder keeps the permissions it inherited.
                security.SetOwner(user);
                directory.SetAccessControl(security);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // CheckSocketDirectory decides whether the folder can be used as it is.
        }
    }

    [SupportedOSPlatform("windows")]
    private static string DescribeAccount(IdentityReference? account)
    {
        if (account is null)
        {
            return "no owner";
        }

        try
        {
            return account.Translate(typeof(NTAccount)).Value;
        }
        catch (SystemException)
        {
            // IdentityNotMappedException, or a Win32 error: the SID still names the account.
            return account.Value;
        }
    }

    // A plain P/Invoke: LibraryImport would need unsafe code for this one call.
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();
}

/// <summary>
/// The content of <c>instances/&lt;id&gt;.json</c>. <see cref="Stopping"/> (<c>"stopping": true</c>, written only once it
/// is true) says that the daemon has begun to stop, at <see cref="StoppingSince"/>: it is set before the daemon closes its
/// socket, which removes the socket file, and stays while the daemon finishes its requests and writes, so that clients do
/// not take that daemon for one that lost its socket. It counts for <see cref="StoppingBound"/> at most (see
/// <see cref="IsStopping"/>).
/// </summary>
public sealed record InstanceInfo(
    [property: JsonPropertyName("pid")] int ProcessId,
    [property: JsonPropertyName("projectRoot")] string ProjectRoot,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("socket")] string SocketPath,
    [property: JsonPropertyName("startTime")] DateTimeOffset StartTime,
    [property: JsonPropertyName("stopping"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Stopping = false,
    [property: JsonPropertyName("stoppingSince"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? StoppingSince = null)
{
    /// <summary>
    /// The longest a daemon takes to stop: 10 s for its requests, 3 s for its connections and 60 s for a write that has
    /// started, with a margin. A daemon still stopping after that hangs, and is ended like one that lost its socket.
    /// </summary>
    public static readonly TimeSpan StoppingBound = TimeSpan.FromSeconds(90);

    /// <summary>Whether the daemon is stopping now: marked so, no longer ago than <see cref="StoppingBound"/>.</summary>
    [JsonIgnore]
    public bool IsStopping => Stopping && (StoppingSince is not { } since || DateTimeOffset.UtcNow - since < StoppingBound);

    /// <summary>How often <see cref="Write"/> tries to replace the file on Windows before it gives up.</summary>
    private const int MoveAttempts = 20;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>How long <see cref="Write"/> waits between two tries.</summary>
    private static readonly TimeSpan MoveRetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>Reads an instance file; <c>null</c> when it is missing or unreadable.</summary>
    public static InstanceInfo? Read(string path)
    {
        try
        {
            // Sharing write and delete lets the read succeed on Windows while another program (a virus scanner) holds the
            // file. It does not let the daemon's rename replace the file during the read: Windows refuses to replace a
            // file that any handle holds open, so Write tries again.
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<InstanceInfo>(stream, Options);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the instance file atomically (write to a temporary file, then rename). On Windows the rename is tried again
    /// for about a second: it fails while any program holds the old file open, a client reading it or a virus scanner.
    /// </summary>
    public void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, Options));
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException) && OperatingSystem.IsWindows() && attempt < MoveAttempts)
            {
                Thread.Sleep(MoveRetryDelay);
            }
        }
    }
}

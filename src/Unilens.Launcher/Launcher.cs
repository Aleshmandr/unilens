using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Unilens.Launcher;

/// <summary>
/// The plugin launcher on Windows, a port of the POSIX sh launcher <c>plugin/bin/unilens</c> with the same lookup,
/// variables, budgets, lock, data folder, messages and stand-in server; docs/architecture.md describes them. The
/// executable is the first of: UNILENS_BIN; %USERPROFILE%\.unilens\bin\unilens.exe (while scripts/install.ps1 replaces
/// that folder, it waits up to 10 seconds for it); unilens.exe on PATH, never this file nor another launcher copy; the
/// release build of this plugin's version in the plugin's data folder; a download of it; the newest other release build.
/// The launcher runs the build with its standard handles and waits for it: Claude Code takes the launcher's exit for the
/// end of the server and of the hook.
/// </summary>
internal sealed partial class Launcher
{
    /// <summary>Other launchers recognize a copy of this program on PATH by this product name.</summary>
    public const string ProductName = "Unilens launcher";

    public const string Usage =
        "usage: unilens <command> [arguments]; `unilens --help` lists the commands, `unilens launcher` shows which build runs";

    private const string HomeBinText = @"%USERPROFILE%\.unilens\bin";
    private const int PollMilliseconds = 250;

    private static readonly Regex VersionPattern = new("^[0-9]+\\.[0-9]+\\.[0-9]+$", RegexOptions.CultureInvariant);

    private readonly string _self;
    private readonly DateTime _launchTime;
    private readonly long _launchEpoch;
    private readonly int _pid;

    private string? _unilens;
    private string? _sourceName;
    private string? _problem;
    private string? _writeProblem;
    private bool _releaseLive;
    private bool _setupDone;
    private bool _mayStart;

    private string? _rootOverride;
    private string _root = string.Empty;
    private string _version = string.Empty;
    private string _repository = string.Empty;
    private string _rid = string.Empty;
    private string _machine = string.Empty;
    private string _data = string.Empty;
    private string _base = string.Empty;
    private string _proto = string.Empty;
    private string _name = string.Empty;
    private string _asset = string.Empty;
    private string _build = string.Empty;

    private string _state = "none";
    private long _stateMb;
    private long _failureTime;
    private string _failureKey = string.Empty;
    private string _failureClass = string.Empty;
    private string _failureReason = string.Empty;

    public Launcher(string self, DateTime launchTime)
    {
        _self = self;
        _launchTime = launchTime;
        _launchEpoch = new DateTimeOffset(launchTime).ToUnixTimeSeconds();
        _pid = NativeMethods.GetCurrentProcessId();
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private string LockDir => Path.Combine(_data, "lock");

    private string OwnerFile => Path.Combine(_data, "lock", "owner");

    public int Run(string[] args)
    {
        if (args.Length == 0)
        {
            // Claude Code before 2.1.139 ignores an exec-form hook's arguments and runs the command alone after every edit.
            ConsoleText.Out(Usage);
            return 0;
        }

        string command = args[0];
        switch (command)
        {
            case "__fetch-starter":
                return StartWorkerProcess(args.Skip(1).ToArray());
            case "__fetch-worker":
                // A worker that runs from the copy in the data folder reads plugin.json in the plugin folder it was given.
                if (args.Length > 2 && args[2].Length > 0)
                {
                    _rootOverride = args[2];
                }

                return FetchWorker(args.Length > 1 ? args[1] : string.Empty);
            case "launcher":
                string subcommand = args.Length > 1 && args[1].Length > 0 ? args[1] : "which";
                switch (subcommand)
                {
                    case "which":
                        return LauncherInfo();
                    case "fetch":
                        return LauncherFetch();
                    default:
                        ConsoleText.Error($"unilens: unknown launcher command {subcommand}; use `unilens launcher` or `unilens launcher fetch`");
                        return 2;
                }
        }

        // A hook never waits: install.ps1 stops every daemon before it replaces %USERPROFILE%\.unilens\bin, so it would
        // find none anyway. `mcp` waits for that folder no longer than for a download, because both count against
        // Claude Code's start limit.
        switch (command)
        {
            case "hook":
                FindOwn(0);
                break;
            case "mcp":
                FindOwn(Math.Min(McpBudget(), 10));
                break;
            default:
                FindOwn(10);
                break;
        }

        if (_unilens is null && _problem is null)
        {
            ReleaseLookup(command);
        }

        if (_unilens is null)
        {
            if (command == "hook")
            {
                return 0;
            }

            ConsoleText.Error("unilens: " + _problem);
            return command == "mcp" ? ServeUnavailable() : 127;
        }

        return RunBuild(command, args);
    }

    private int RunBuild(string command, string[] args)
    {
        string program;
        try
        {
            program = Path.GetFullPath(_unilens!);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            program = _unilens!;
        }

        if (ProcessRunner.TryRun(program, args, out int exitCode, out string error))
        {
            return exitCode;
        }

        if (command == "hook")
        {
            return 0;
        }

        // A build that Windows refuses to start, such as one Smart App Control blocks: the stand-in says so, where an
        // exit would make Claude Code skip the server for 15 minutes.
        _problem = $"cannot start {_unilens}: {error}";
        _releaseLive = false;
        ConsoleText.Error("unilens: " + _problem);
        return command == "mcp" ? ServeUnavailable() : 126;
    }

    private static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? string.Empty;

    private static bool DownloadsOff => Env("UNILENS_DOWNLOAD") == "0";

    private static bool IsVersion(string text) => VersionPattern.IsMatch(text);

    private static void Pause() => Thread.Sleep(PollMilliseconds);

    private bool Expired(int seconds) => DateTime.UtcNow >= _launchTime.AddSeconds(seconds);

    /// <summary>A file that can run as the executable: it exists and is not this launcher.</summary>
    private bool Usable(string path)
    {
        try
        {
            return File.Exists(path) && !FileSystem.SameFile(path, _self);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Whether a path names an .exe. Checked after <see cref="Usable"/>: .NET Framework refuses a path with quotes.</summary>
    private static bool IsExe(string path)
    {
        try
        {
            return string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Another copy of this launcher, such as the bin folder of another plugin version on PATH: it would run the release
    /// build of its own version.
    /// </summary>
    private static bool IsLauncher(string path)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(path).ProductName == ProductName;
        }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>How long `mcp` may wait for a build, in seconds: Claude Code waits MCP_TIMEOUT for a server to start, and
    /// the proxy needs up to 20 seconds of it for its first connect.</summary>
    private static int McpBudget()
    {
        string? value = Environment.GetEnvironmentVariable("MCP_TIMEOUT");
        string timeout = string.IsNullOrEmpty(value) ? "30000" : value!.TrimStart('0');
        long milliseconds;
        if (timeout.Length == 0)
        {
            milliseconds = 0;
        }
        else if (timeout.Any(c => c is < '0' or > '9'))
        {
            milliseconds = 30000;
        }
        else if (timeout.Length >= 10)
        {
            milliseconds = 100000;
        }
        else
        {
            milliseconds = long.Parse(timeout, System.Globalization.CultureInfo.InvariantCulture);
        }

        long wait = (milliseconds / 1000) - 22;
        return (int)Math.Max(0, Math.Min(60, wait));
    }

    /// <summary>Steps 1-3 of the lookup, a build of the user's own. <paramref name="waitSeconds"/>: how many seconds after
    /// the start to wait for a complete %USERPROFILE%\.unilens\bin.</summary>
    private void FindOwn(int waitSeconds)
    {
        string bin = Env("UNILENS_BIN");
        if (bin.Length > 0)
        {
            // Windows runs only an .exe directly; a script or the sh launcher named here would fail at every start.
            if (Usable(bin) && IsExe(bin))
            {
                _unilens = bin;
                _sourceName = "UNILENS_BIN";
            }
            else
            {
                _problem = $"UNILENS_BIN is {bin}, which is not the unilens executable (unilens.exe)";
            }

            return;
        }

        if (Env("UNILENS_USE_RELEASE") == "1")
        {
            return;
        }

        string profile = Env("USERPROFILE");
        if (profile.Length > 0)
        {
            string homeBin = Path.Combine(profile, ".unilens", "bin");
            string homeOld = homeBin + ".old";
            // scripts/install.ps1 moves the folder to bin.old, copies the new build into bin, writes the marker and then
            // removes bin.old; never download a release build in the meantime.
            if (Directory.Exists(homeBin) || Directory.Exists(homeOld))
            {
                while (!HomeBuildReady(homeBin, homeOld))
                {
                    if (Expired(waitSeconds))
                    {
                        if (!Directory.Exists(homeBin))
                        {
                            _problem = HomeBinText + ".old is left from an unfinished scripts/install.ps1; rerun it from the Unilens repository or delete that folder";
                        }
                        else if (Directory.Exists(homeOld))
                        {
                            _problem = HomeBinText + " holds no complete Unilens build, and " + HomeBinText + ".old is left from an unfinished scripts/install.ps1; rerun it from the Unilens repository or delete both folders";
                        }
                        else
                        {
                            _problem = HomeBinText + " holds no complete Unilens build; rerun scripts/install.ps1 from the Unilens repository or delete that folder";
                        }

                        break;
                    }

                    Pause();
                }

                if (_problem is null)
                {
                    _unilens = Path.Combine(homeBin, "unilens.exe");
                    _sourceName = HomeBinText;
                    return;
                }
            }
        }

        if (Env("UNILENS_LAUNCHER").Length == 0)
        {
            // A launcher started by an older launcher, which did not skip copies of itself, does not search PATH again.
            foreach (string entry in Env("PATH").Split(';'))
            {
                string folder = entry.Trim().Trim('"');
                if (folder.Length == 0)
                {
                    continue;
                }

                string candidate;
                try
                {
                    candidate = Path.Combine(folder, "unilens.exe");
                }
                catch (ArgumentException)
                {
                    continue;
                }

                if (Usable(candidate) && !IsLauncher(candidate))
                {
                    _unilens = candidate;
                    _sourceName = "PATH";
                    _problem = null;
                    break;
                }
            }
        }
    }

    private bool HomeBuildReady(string homeBin, string homeOld) =>
        Usable(Path.Combine(homeBin, "unilens.exe"))
        && (!Directory.Exists(homeOld) || FileSystem.Exists(Path.Combine(homeBin, ".unilens-install")));

    private void ReleaseSetup()
    {
        if (_setupDone)
        {
            return;
        }

        _setupDone = true;
        string binFolder = Path.GetDirectoryName(_self) ?? ".";
        _root = Path.GetFullPath(_rootOverride ?? Path.Combine(binFolder, ".."));
        string manifest = Path.Combine(_root, ".claude-plugin", "plugin.json");
        _version = ManifestString("version", manifest);
        _repository = ManifestString("repository", manifest);
        DetectRid();
        DetectData(manifest);
        DetectBase();
        _name = $"unilens-{_version}-{_rid}";
        _asset = _name + ".zip";
        _build = _data.Length > 0 ? Path.Combine(_data, "builds", _name) : string.Empty;
    }

    /// <summary>The value of the first <c>"key": "string"</c> in a JSON file, line by line as the sh launcher's sed.</summary>
    private static string ManifestString(string key, string file)
    {
        string? text = FileSystem.ReadText(file);
        if (text is null)
        {
            return string.Empty;
        }

        Regex pattern = new(".*\"" + Regex.Escape(key) + "\"[ \\t\\r\\f\\v]*:[ \\t\\r\\f\\v]*\"([^\"]*)\"", RegexOptions.CultureInvariant);
        foreach (string line in text.Split('\n'))
        {
            Match match = pattern.Match(line);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }

        return string.Empty;
    }

    /// <summary>The runtime identifier of a release build for this computer, or empty. The native machine comes from
    /// IsWow64Process2: an AnyCPU program runs as emulated x64 on Windows on Arm with .NET Framework 4.8.</summary>
    private void DetectRid()
    {
        _rid = Env("UNILENS_RID");
        ushort machine;
        try
        {
            if (!NativeMethods.IsWow64Process2(NativeMethods.GetCurrentProcess(), out _, out machine))
            {
                machine = Environment.Is64BitOperatingSystem ? (ushort)0x8664 : (ushort)0x014C;
            }
        }
        catch (EntryPointNotFoundException)
        {
            // Windows 10 before 1709 has no IsWow64Process2, and no Arm64 either.
            machine = Environment.Is64BitOperatingSystem ? (ushort)0x8664 : (ushort)0x014C;
        }

        _machine = machine switch
        {
            0x014C => "x86",
            0x01C4 => "Arm",
            0x8664 => "x64",
            0xAA64 => "Arm64",
            _ => $"machine 0x{machine:x4}",
        };
        if (_rid.Length == 0)
        {
            _rid = machine switch
            {
                0x8664 => "win-x64",
                0xAA64 => "win-arm64",
                _ => string.Empty,
            };
        }
    }

    private string PlatformLabel() => _rid switch
    {
        "win-x64" => "Windows on x64",
        "win-arm64" => "Windows on Arm64",
        "osx-arm64" => "macOS on Apple silicon",
        "osx-x64" => "macOS on Intel",
        "linux-x64" => "Linux on x64",
        "linux-arm64" => "Linux on Arm64",
        "linux-musl-x64" => "Linux with musl on x64",
        "linux-musl-arm64" => "Linux with musl on Arm64",
        _ => _rid,
    };

    /// <summary>
    /// The plugin's data folder: CLAUDE_PLUGIN_DATA, else derived from where this plugin copy lies, as in Claude's Bash
    /// tool, which does not set CLAUDE_PLUGIN_DATA. An installed copy,
    /// <c>&lt;plugins&gt;\cache\&lt;marketplace&gt;\&lt;plugin&gt;\&lt;version&gt;\</c>, has
    /// <c>&lt;plugins&gt;\data\&lt;plugin&gt;-&lt;marketplace&gt;</c>; a copy loaded in place from a marketplace folder,
    /// the plugin folder next to .claude-plugin\marketplace.json, has the same folder in &lt;config&gt;\plugins,
    /// &lt;config&gt; being CLAUDE_CONFIG_DIR or %USERPROFILE%\.claude.
    /// </summary>
    private void DetectData(string manifest)
    {
        _data = Env("CLAUDE_PLUGIN_DATA");
        if (_data.Length == 0)
        {
            string[] parts = _self.Split('\\', '/');
            int n = parts.Length;
            if (n >= 7
                && string.Equals(parts[n - 1], "unilens.exe", StringComparison.OrdinalIgnoreCase)
                && string.Equals(parts[n - 2], "bin", StringComparison.OrdinalIgnoreCase)
                && string.Equals(parts[n - 6], "cache", StringComparison.OrdinalIgnoreCase)
                && parts[n - 3].Length > 0 && parts[n - 4].Length > 0 && parts[n - 5].Length > 0)
            {
                string pluginsRoot = string.Join("\\", parts, 0, n - 6);
                _data = pluginsRoot + "\\data\\" + PluginId(parts[n - 4], parts[n - 5]);
            }
        }

        string? parent = Path.GetDirectoryName(_root);
        string marketplace = parent is null ? string.Empty : Path.Combine(parent, ".claude-plugin", "marketplace.json");
        string profile = Env("USERPROFILE");
        string config = Env("CLAUDE_CONFIG_DIR");
        if (config.Length == 0 && profile.Length > 0)
        {
            config = Path.Combine(profile, ".claude");
        }

        if (_data.Length == 0 && marketplace.Length > 0 && File.Exists(marketplace) && config.Length > 0)
        {
            string pluginName = ManifestString("name", manifest);
            string marketName = ManifestString("name", marketplace);
            if (pluginName.Length > 0 && marketName.Length > 0)
            {
                _data = Path.Combine(config, "plugins", "data", PluginId(pluginName, marketName));
            }
        }

        if (_data.Length > 0 && !IsFullyQualified(_data))
        {
            try
            {
                _data = Path.GetFullPath(_data);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                _data = string.Empty;
            }
        }
    }

    /// <summary>Claude Code's id of a plugin's data folder: every character outside [A-Za-z0-9_-] becomes -.</summary>
    private static string PluginId(string plugin, string marketplace) =>
        new((plugin + "@" + marketplace)
            .Select(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-' ? c : '-')
            .ToArray());

    private static bool IsFullyQualified(string path) =>
        (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/')
        || path.StartsWith(@"\\", StringComparison.Ordinal)
        || path.StartsWith("//", StringComparison.Ordinal);

    /// <summary>Where releases are downloaded from, and the only protocol curl may use for it.</summary>
    private void DetectBase()
    {
        _base = string.Empty;
        _proto = string.Empty;
        string url = Env("UNILENS_RELEASE_URL");
        if (url.Length > 0)
        {
            // curl refuses a URL with a space, such as a file:// folder with one in its path.
            string candidate = (url.EndsWith("/", StringComparison.Ordinal) ? url.Substring(0, url.Length - 1) : url).Replace(" ", "%20");
            if (candidate.StartsWith("https://", StringComparison.Ordinal) && candidate.Length > 8)
            {
                _proto = "https";
            }
            else if (candidate.StartsWith("file://", StringComparison.Ordinal) && candidate.Length > 7)
            {
                _proto = "file";
            }
            else if (candidate.StartsWith("http://", StringComparison.Ordinal) && candidate.Length > 7)
            {
                string authority = candidate.Substring(7);
                int slash = authority.IndexOf('/');
                if (slash >= 0)
                {
                    authority = authority.Substring(0, slash);
                }

                string? port = null;
                foreach (string host in new[] { "127.0.0.1", "localhost", "[::1]" })
                {
                    if (authority == host || authority.StartsWith(host + ":", StringComparison.Ordinal))
                    {
                        port = authority.Substring(host.Length);
                        break;
                    }
                }

                if (port is not null && (port.Length == 0 || (port.Length > 1 && port.Skip(1).All(c => c is >= '0' and <= '9'))))
                {
                    _proto = "http";
                }
            }

            if (_proto.Length > 0)
            {
                _base = candidate;
            }
        }
        else if (_repository.StartsWith("https://", StringComparison.Ordinal) && _repository.Length > 8)
        {
            _base = _repository.TrimEnd('/') == _repository
                ? _repository + "/releases/download"
                : _repository.Substring(0, _repository.Length - 1) + "/releases/download";
            _proto = "https";
        }
    }

    /// <summary>A URL as text for messages and the marker: without a user name and password, a query or a fragment.</summary>
    private static string DisplayUrl(string url)
    {
        string text = url;
        int scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            string rest = url.Substring(scheme + 3);
            int slash = rest.IndexOf('/');
            string authority = slash < 0 ? rest : rest.Substring(0, slash);
            int at = authority.LastIndexOf('@');
            text = url.Substring(0, scheme) + "://" + (at < 0 ? authority : authority.Substring(at + 1)) + rest.Substring(authority.Length);
        }

        int query = text.IndexOf('?');
        if (query >= 0)
        {
            text = text.Substring(0, query);
        }

        int fragment = text.IndexOf('#');
        return fragment < 0 ? text : text.Substring(0, fragment);
    }

    /// <summary>Whether the release path applies here; otherwise <see cref="_problem"/> says why not.</summary>
    private bool ReleaseValidate()
    {
        if (_rid.Length == 0)
        {
            _problem = $"there is no Unilens release build for Windows on {_machine} yet; build it with scripts/install.ps1 from the Unilens repository";
        }
        else if (_data.Length == 0)
        {
            _problem = "this plugin copy has no data folder: CLAUDE_PLUGIN_DATA is not set, and the copy is neither in Claude Code's plugin cache nor in a marketplace folder; set CLAUDE_PLUGIN_DATA or UNILENS_BIN";
        }
        else if (!IsVersion(_version))
        {
            _problem = $"this plugin copy (version {(_version.Length > 0 ? _version : "unknown")}) has no release build";
        }
        else if (_base.Length == 0)
        {
            _problem = Env("UNILENS_RELEASE_URL").Length > 0
                ? "UNILENS_RELEASE_URL must start with https://, file://, or http:// to this computer"
                : $"this plugin copy (version {_version}) has no release build";
        }
        else
        {
            return true;
        }

        return false;
    }

    private bool Installed() =>
        _build.Length > 0 && File.Exists(Path.Combine(_build, ".unilens-download")) && Usable(Path.Combine(_build, "unilens.exe"));

    /// <summary>The newest release build other than this version's, by version: its version, or null.</summary>
    private string? NewestOther()
    {
        string builds = Path.Combine(_data, "builds");
        string prefix = "unilens-";
        string suffix = "-" + _rid;
        List<string> versions = [];
        try
        {
            if (!Directory.Exists(builds))
            {
                return null;
            }

            foreach (string found in Directory.GetDirectories(builds))
            {
                string folder = Path.GetFileName(found);
                if (folder.Length <= prefix.Length + suffix.Length
                    || !folder.StartsWith(prefix, StringComparison.Ordinal)
                    || !folder.EndsWith(suffix, StringComparison.Ordinal))
                {
                    continue;
                }

                string version = folder.Substring(prefix.Length, folder.Length - prefix.Length - suffix.Length);
                if (IsVersion(version) && version != _version
                    && File.Exists(Path.Combine(found, ".unilens-download")) && Usable(Path.Combine(found, "unilens.exe")))
                {
                    versions.Add(version);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return versions.OrderBy(v => v, VersionComparer.Instance).LastOrDefault();
    }

    private string BuildOf(string version) => Path.Combine(_data, "builds", $"unilens-{version}-{_rid}");

    /// <summary>The pid and start time of the lock's owner line; false when there is no complete owner line.</summary>
    private bool ReadOwner(out string pid, out string started)
    {
        pid = string.Empty;
        started = string.Empty;
        string? line = FileSystem.ReadFirstLine(OwnerFile);
        if (line is null)
        {
            return false;
        }

        string trimmed = line.Trim(' ', '\t');
        int space = trimmed.IndexOfAny([' ', '\t']);
        pid = space < 0 ? trimmed : trimmed.Substring(0, space);
        started = space < 0 ? string.Empty : trimmed.Substring(space + 1).Trim(' ', '\t');
        return true;
    }

    private bool LockStale()
    {
        if (ReadOwner(out string pid, out string started) && pid.Length > 0)
        {
            if ((pid + started).Any(c => c is < '0' or > '9'))
            {
                return true;
            }

            if (!long.TryParse(started.Length > 0 ? started : "0", out long time) || Now - time > 1800)
            {
                return true;
            }

            return !OwnerRuns(pid, time);
        }

        // A lock without its owner line is being taken right now, unless it is minutes old.
        return OlderThanTwoMinutes(LockDir);
    }

    private static bool OlderThanTwoMinutes(string folder)
    {
        try
        {
            return Directory.Exists(folder) && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) > TimeSpan.FromMinutes(2);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the lock's owner still runs: a process with this id that this user can open and that already existed
    /// when the owner line was written at <paramref name="started"/>, in seconds since the epoch.
    /// </summary>
    private static bool OwnerRuns(string pid, long started)
    {
        if (!int.TryParse(pid, out int id) || id <= 0)
        {
            return false;
        }

        IntPtr process = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, id);
        if (process == IntPtr.Zero)
        {
            // The owner runs as this user, so one this user cannot open, as a service's that took over its id, is not
            // the owner: kill -0 in the sh launcher judges it the same way.
            return false;
        }

        try
        {
            if (!NativeMethods.GetExitCodeProcess(process, out int code) || code != NativeMethods.StillActive)
            {
                return false;
            }

            // Windows gives the id of a killed worker to new processes within minutes. The owner was created before it
            // wrote its line; the slack covers the truncation to seconds and a small clock step.
            return !NativeMethods.GetProcessTimes(process, out long created, out _, out _, out _)
                || new DateTimeOffset(DateTime.FromFileTimeUtc(created), TimeSpan.Zero).ToUnixTimeSeconds() <= started + 2;
        }
        finally
        {
            NativeMethods.CloseHandle(process);
        }
    }

    /// <summary>Whether a process with this id runs: one that exists but cannot be opened, as another user's, counts.</summary>
    private static bool IsAlive(string pid)
    {
        if (!int.TryParse(pid, out int id) || id <= 0)
        {
            return false;
        }

        IntPtr process = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, id);
        if (process == IntPtr.Zero)
        {
            return System.Runtime.InteropServices.Marshal.GetLastWin32Error() == NativeMethods.ErrorAccessDenied;
        }

        try
        {
            return NativeMethods.GetExitCodeProcess(process, out int code) && code == NativeMethods.StillActive;
        }
        finally
        {
            NativeMethods.CloseHandle(process);
        }
    }

    /// <summary>
    /// Removes a stale lock. One process at a time does, holding lock.break, and only after it has checked again that the
    /// lock is stale: two that both judged it stale would otherwise both take it over, the second one the lock the first
    /// had just taken. Fails while another process holds lock.break.
    /// </summary>
    private bool BreakLock()
    {
        string breaker = Path.Combine(_data, "lock.break");
        if (!FileSystem.CreateDirectoryExclusive(breaker))
        {
            // A process that died while breaking the lock left it behind.
            if (OlderThanTwoMinutes(breaker))
            {
                FileSystem.RemoveEmptyDirectory(breaker);
            }

            return false;
        }

        if (Directory.Exists(LockDir) && LockStale())
        {
            FileSystem.RenameAndDelete(LockDir, Path.Combine(_data, "lock.stale." + _pid));
        }

        FileSystem.RemoveEmptyDirectory(breaker);
        return true;
    }

    /// <summary>Takes the lock and starts the worker, unless a live worker holds the lock or another process takes it
    /// first.</summary>
    private void StartWorker()
    {
        if (!FileSystem.TryCreateDirectories(_data))
        {
            _writeProblem = $"cannot create the plugin's data folder {_data}";
            return;
        }

        if (Directory.Exists(LockDir) && (!LockStale() || !BreakLock()))
        {
            return;
        }

        if (FileSystem.CreateDirectoryExclusive(LockDir))
        {
            FileSystem.TryWriteText(OwnerFile, $"{_pid} {Now}\n");
            SpawnWorker();
        }
        else if (!Directory.Exists(LockDir))
        {
            _writeProblem = $"cannot write to the plugin's data folder {_data}";
        }
    }

    /// <summary>
    /// Starts the worker through a starter that exits at once, with no inherited handle, no console and out of this
    /// process's job where the job allows it. So Claude Code never waits for it, and the worker outlives this process and
    /// Claude Code's kill of the server's process tree, which takes direct children. Both run from the copy of this
    /// launcher in the data folder (<see cref="WorkerCopy"/>). The starter's exit code says whether the worker started:
    /// without it, the lock would stay with this live process, and every start would report a download until it exits.
    /// </summary>
    private void SpawnWorker()
    {
        string pid = _pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[] arguments = ["__fetch-starter", pid, _root];
        string program = WorkerCopy() ?? _self;
        string? previous = Environment.GetEnvironmentVariable("CLAUDE_PLUGIN_DATA");
        Environment.SetEnvironmentVariable("CLAUDE_PLUGIN_DATA", _data);
        IntPtr starter;
        int error;
        try
        {
            starter = ProcessRunner.StartDetached(program, arguments, _data, out error);
            if (starter == IntPtr.Zero && program != _self)
            {
                // An antivirus may still hold the fresh copy.
                starter = ProcessRunner.StartDetached(_self, arguments, _data, out error);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_PLUGIN_DATA", previous);
        }

        string reason;
        if (starter == IntPtr.Zero)
        {
            reason = ProcessRunner.Win32Message(error);
        }
        else
        {
            // The starter exits within moments; one that takes longer is taken to have started the worker.
            int? code = ProcessRunner.WaitAndClose(starter, 5000);
            if (code is null or 0)
            {
                return;
            }

            reason = code == Program.FailedExitCode
                ? $"the starter of the download failed (exit code {code})"
                : ProcessRunner.Win32Message(code.Value);
        }

        FileSystem.RenameAndDelete(LockDir, Path.Combine(_data, "lock.stale." + _pid));
        _writeProblem = $"cannot start the download: {reason}";
    }

    /// <summary>
    /// The starter: starts the worker detached and exits, so that the worker is no child of the launcher. Its exit code
    /// is 0, or the Win32 error that kept the worker from starting.
    /// </summary>
    private int StartWorkerProcess(string[] arguments)
    {
        string folder = Env("CLAUDE_PLUGIN_DATA");
        IntPtr worker = ProcessRunner.StartDetached(
            _self, ["__fetch-worker", .. arguments], folder.Length > 0 ? folder : Environment.CurrentDirectory, out int error);
        if (worker == IntPtr.Zero)
        {
            return error != 0 ? error : 1;
        }

        NativeMethods.CloseHandle(worker);
        return 0;
    }

    /// <summary>
    /// A copy of this launcher in the data folder, &lt;data&gt;\launcher\unilens.exe, made when it is missing or differs,
    /// or null when it cannot be made, such as while a worker of another launcher version runs from it. A download can
    /// outlive the session by many minutes, and a program that runs from the plugin's folder keeps Claude Code from
    /// replacing or removing that plugin version.
    /// </summary>
    private string? WorkerCopy()
    {
        string folder = Path.Combine(_data, "launcher");
        string copy = Path.Combine(folder, "unilens.exe");
        // A file named tmp.<pid>, which a later worker removes once this process is gone.
        string temporary = Path.Combine(_data, "tmp." + _pid);
        try
        {
            byte[] launcher = File.ReadAllBytes(_self);
            if (File.Exists(copy) && File.ReadAllBytes(copy).SequenceEqual(launcher))
            {
                return copy;
            }

            Directory.CreateDirectory(folder);
            File.WriteAllBytes(temporary, launcher);
            // Once: a copy in use stays, and this start runs the worker from the plugin's folder instead.
            if (NativeMethods.MoveFileExW(temporary, copy, NativeMethods.MoveFileReplaceExisting))
            {
                return copy;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The plugin's folder runs the worker.
        }

        FileSystem.DeleteTree(temporary);
        return null;
    }

    /// <summary>
    /// Waits until <paramref name="seconds"/> after the start for this version's build while a worker downloads it. A
    /// waiter that may start a download takes over the lock of a worker that died, and starts a download when the lock
    /// is gone without a failure of this version since the launcher started: the worker was killed, or it was one of
    /// another version.
    /// </summary>
    private bool WaitForBuild(int seconds)
    {
        while (!Installed())
        {
            if (Directory.Exists(LockDir))
            {
                if (LockStale())
                {
                    if (!_mayStart)
                    {
                        return false;
                    }

                    StartWorker();
                }
            }
            else if (!_mayStart || FailedSince(_launchEpoch))
            {
                return Installed();
            }
            else
            {
                StartWorker();
            }

            if (_writeProblem is not null || Expired(seconds))
            {
                return false;
            }

            Pause();
        }

        return true;
    }

    private bool ReadFailure()
    {
        string? line = FileSystem.ReadFirstLine(Path.Combine(_data, "last-failure"));
        if (line is null)
        {
            return false;
        }

        string[] fields = line.Trim(' ', '\t').Split([' ', '\t'], 4, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 0 || fields[0].Any(c => c is < '0' or > '9') || !long.TryParse(fields[0], out _failureTime))
        {
            return false;
        }

        _failureKey = fields.Length > 1 ? fields[1] : string.Empty;
        _failureClass = fields.Length > 2 ? fields[2] : string.Empty;
        _failureReason = fields.Length > 3 ? fields[3].Trim(' ', '\t') : string.Empty;
        return true;
    }

    private string FailureKey => $"{_version}-{_rid}";

    /// <summary>Whether a download of this version failed at <paramref name="time"/> or later.</summary>
    private bool FailedSince(long time) => ReadFailure() && _failureKey == FailureKey && _failureTime >= time;

    /// <summary>An automatic start waits an hour after a build of this version turned out unusable; network failures
    /// are tried again at the next start.</summary>
    private bool CoolingDown()
    {
        if (!ReadFailure() || _failureKey != FailureKey || _failureClass != "unusable")
        {
            return false;
        }

        long age = Now - _failureTime;
        return age is >= 0 and < 3600;
    }

    private string AgeText()
    {
        long age = Math.Max(0, Now - _failureTime);
        return age switch
        {
            < 60 => $"{age} s",
            < 3600 => $"{age / 60} min",
            < 172800 => $"{age / 3600} h",
            _ => $"{age / 86400} days",
        };
    }

    /// <summary>What helps after the recorded failure, as a sentence: a build of one's own when the release build cannot
    /// run here, else another try.</summary>
    private string FailureAdvice() =>
        (_failureReason.StartsWith("release v", StringComparison.Ordinal) && _failureReason.IndexOf(" has no build for ", StringComparison.Ordinal) >= 0)
        || _failureReason.StartsWith("the build does not run on this computer", StringComparison.Ordinal)
        || _failureReason.StartsWith("the build reports version ", StringComparison.Ordinal)
            ? "A build of one's own runs instead: `scripts/install.ps1` in the Unilens repository makes one."
            : "`unilens launcher fetch` in the shell tries again and shows the error.";

    private void DownloadedMb()
    {
        _stateMb = 0;
        try
        {
            foreach (string folder in Directory.GetDirectories(_data, "tmp.*"))
            {
                foreach (string partial in Directory.GetFiles(folder, "unilens-*.zip"))
                {
                    _stateMb = Math.Max(_stateMb, new FileInfo(partial).Length / 1048576);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A download that ends while it is measured.
        }
    }

    /// <summary>The state of this version's release build: installed, downloading, failed (a recorded failure of this
    /// version), or none.</summary>
    private void ReleaseState()
    {
        _state = "none";
        if (Installed())
        {
            _state = "installed";
        }
        else if (Directory.Exists(LockDir) && !LockStale())
        {
            _state = "downloading";
            DownloadedMb();
        }
        else if (ReadFailure() && _failureKey == FailureKey)
        {
            _state = "failed";
        }
    }

    /// <summary>The problem when this version's build is not installed.</summary>
    private void PendingProblem()
    {
        ReleaseState();
        if (_state == "downloading")
        {
            _problem = $"Unilens {_version} is still downloading ({_stateMb} MB so far); it continues in the background";
        }
        else if (DownloadsOff)
        {
            _problem = "downloads are turned off (UNILENS_DOWNLOAD=0); set UNILENS_BIN or build with scripts/install.ps1";
        }
        else if (_state == "failed")
        {
            _problem = $"Unilens {_version} could not be installed {AgeText()} ago: {_failureReason}";
        }
        else if (_writeProblem is not null)
        {
            _problem = _writeProblem;
        }
        else
        {
            _problem = $"Unilens {_version} has not been downloaded yet; `unilens launcher fetch` downloads it";
        }
    }

    /// <summary>Step 4 of the lookup: the release build of this version, a download of it, or the newest other release
    /// build.</summary>
    private void ReleaseLookup(string command)
    {
        ReleaseSetup();
        if (!ReleaseValidate())
        {
            return;
        }

        _releaseLive = true;
        if (Installed())
        {
            _unilens = Path.Combine(_build, "unilens.exe");
            _sourceName = "release build";
            return;
        }

        if (command != "hook" && !DownloadsOff && !CoolingDown())
        {
            _mayStart = true;
            StartWorker();
        }

        string? previous = NewestOther();
        int budget;
        if (command == "hook")
        {
            budget = 0;
        }
        else if (previous is not null || command == "mcp")
        {
            budget = McpBudget();
        }
        else
        {
            // The Bash tool's default timeout is 120 seconds.
            budget = 100;
        }

        if (WaitForBuild(budget))
        {
            _unilens = Path.Combine(_build, "unilens.exe");
            _sourceName = "release build";
            return;
        }

        if (previous is not null && Usable(Path.Combine(BuildOf(previous), "unilens.exe")))
        {
            if (command == "hook")
            {
                // Silent.
            }
            else if (DownloadsOff)
            {
                ConsoleText.Error($"unilens: running Unilens {previous}; Unilens {_version} is not downloaded, because UNILENS_DOWNLOAD=0");
            }
            else
            {
                ConsoleText.Error($"unilens: running Unilens {previous} until Unilens {_version} is installed");
            }

            _unilens = Path.Combine(BuildOf(previous), "unilens.exe");
            _sourceName = "previous release build";
            return;
        }

        PendingProblem();
        if (_state == "installed")
        {
            _unilens = Path.Combine(_build, "unilens.exe");
            _sourceName = "release build";
        }
    }

    /// <summary>`unilens launcher`: which executable runs and the state of this version's release build. Never
    /// downloads.</summary>
    private int LauncherInfo()
    {
        FindOwn(0);
        string? ownProblem = _problem;
        _problem = null;
        ReleaseSetup();
        string? releaseProblem = null;
        if (ReleaseValidate())
        {
            _releaseLive = true;
        }
        else
        {
            releaseProblem = _problem;
        }

        string? shownProblem = null;
        if (_unilens is not null)
        {
            // A build of the user's own.
        }
        else if (ownProblem is not null)
        {
            shownProblem = ownProblem;
        }
        else if (_releaseLive && Installed())
        {
            _unilens = Path.Combine(_build, "unilens.exe");
            _sourceName = "release build";
        }
        else
        {
            string? previous = _releaseLive ? NewestOther() : null;
            if (previous is not null)
            {
                _unilens = Path.Combine(BuildOf(previous), "unilens.exe");
                _sourceName = "previous release build";
                if (DownloadsOff)
                {
                    shownProblem = $"downloads are turned off (UNILENS_DOWNLOAD=0), so Unilens {_version} is not downloaded";
                }
            }
            else if (_releaseLive)
            {
                PendingProblem();
                shownProblem = _problem;
            }
            else
            {
                shownProblem = releaseProblem;
            }
        }

        ConsoleText.Out($"plugin: Unilens {(_version.Length > 0 ? _version : "unknown")} in {_root}");
        ConsoleText.Out(_rid.Length > 0 ? $"platform: {_rid} ({PlatformLabel()})" : $"platform: none (Windows {_machine})");
        ConsoleText.Out("executable: " + (_unilens ?? "none"));
        ConsoleText.Out("source: " + (_sourceName ?? "none"));
        ConsoleText.Out(_rid.Length > 0 && IsVersion(_version) && _base.Length > 0
            ? $"release: {DisplayUrl(_base)}/v{_version}/{_asset}"
            : "release: none");
        ConsoleText.Out("data: " + (_data.Length > 0 ? _data : "unknown"));
        _state = "none";
        if (_data.Length > 0 && _rid.Length > 0 && IsVersion(_version))
        {
            ReleaseState();
        }

        ConsoleText.Out(_state switch
        {
            "installed" => "state: installed",
            "downloading" => $"state: downloading ({_stateMb} MB so far)",
            "failed" => $"state: failed {AgeText()} ago: {_failureReason}",
            _ => "state: not downloaded",
        });
        if (shownProblem is not null)
        {
            ConsoleText.Out("problem: " + shownProblem);
        }

        return 0;
    }

    /// <summary>`unilens launcher fetch`: downloads this version's release build now, also within the hour after a
    /// failure. Exit code 0: installed; 1: failed or still downloading; 2: not applicable here.</summary>
    private int LauncherFetch()
    {
        FindOwn(0);
        if (_unilens is not null)
        {
            // UNILENS_USE_RELEASE skips %USERPROFILE%\.unilens\bin and PATH, not UNILENS_BIN.
            string hint = _sourceName == "UNILENS_BIN"
                ? "unset UNILENS_BIN to use the release build"
                : "UNILENS_USE_RELEASE=1 uses the release build instead";
            ConsoleText.Error($"unilens: a build of your own runs here ({_sourceName}: {_unilens}); {hint}");
            return 2;
        }

        if (_problem is not null)
        {
            ConsoleText.Error("unilens: " + _problem);
            return 2;
        }

        ReleaseSetup();
        if (!ReleaseValidate())
        {
            ConsoleText.Error("unilens: " + _problem);
            return 2;
        }

        if (DownloadsOff)
        {
            ConsoleText.Error("unilens: downloads are turned off (UNILENS_DOWNLOAD=0)");
            return 2;
        }

        if (!Installed())
        {
            _mayStart = true;
            StartWorker();
            if (!WaitForBuild(100))
            {
                PendingProblem();
                ConsoleText.Error("unilens: " + _problem);
                return 1;
            }
        }

        ConsoleText.Out($"Unilens {_version} is installed in {_build}");
        return 0;
    }

    /// <summary>Orders versions X.Y.Z by their numbers, as <c>sort -t. -k1,1n -k2,2n -k3,3n</c>.</summary>
    private sealed class VersionComparer : IComparer<string>
    {
        public static readonly VersionComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            string[] left = (x ?? string.Empty).Split('.');
            string[] right = (y ?? string.Empty).Split('.');
            for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
            {
                string a = left[i].TrimStart('0');
                string b = right[i].TrimStart('0');
                int result = a.Length != b.Length ? a.Length - b.Length : string.CompareOrdinal(a, b);
                if (result != 0)
                {
                    return result;
                }
            }

            return left.Length - right.Length;
        }
    }
}

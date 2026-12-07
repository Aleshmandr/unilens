using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Unilens.Launcher;

internal sealed partial class Launcher
{
    private const long FreeBytesNeeded = 300L * 1024 * 1024;

    private static readonly string[] DeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    private string _tmp = string.Empty;

    /// <summary>
    /// The worker: downloads, verifies and installs this version's build, then removes builds nobody needs. It writes
    /// nothing on standard output; a failure is recorded in last-failure as "&lt;epoch&gt; &lt;version&gt;-&lt;rid&gt;
    /// &lt;class&gt; &lt;reason&gt;". <paramref name="launcherPid"/>: the pid of the launcher that started it and holds
    /// the lock, or empty when it runs by hand.
    /// </summary>
    private int FetchWorker(string launcherPid)
    {
        ReleaseSetup();
        if (_data.Length == 0 || !FileSystem.TryCreateDirectories(_data))
        {
            return 1;
        }

        // Run by hand, the worker takes the lock. A lock its launcher no longer holds was taken over by another process,
        // whose own worker downloads.
        if (!FileSystem.CreateDirectoryExclusive(LockDir)
            && (launcherPid.Length == 0 || !ReadOwner(out string owner, out _) || owner != launcherPid))
        {
            return 0;
        }

        if (!FileSystem.TryWriteText(OwnerFile, $"{_pid} {Now}\n"))
        {
            return 1;
        }

        _tmp = Path.Combine(_data, "tmp." + _pid);
        try
        {
            if (!ReleaseValidate() || Installed())
            {
                return 0;
            }

            Fetch();
            return 0;
        }
        catch (FetchFailure failure)
        {
            RecordFailure(failure.Kind, failure.Message);
            return 1;
        }
        catch (Exception e)
        {
            // Waiters stop at a recorded failure; without one they would start another worker. And a detached process
            // that dies of an unhandled exception may show the user an error dialog.
            RecordFailure("network", "the download failed: " + e.Message);
            return 1;
        }
        finally
        {
            FileSystem.DeleteTree(_tmp);
            if (ReadOwner(out string holder, out _) && holder == _pid.ToString(CultureInfo.InvariantCulture))
            {
                FileSystem.RenameAndDelete(LockDir, Path.Combine(_data, "lock.stale." + _pid));
            }
        }
    }

    private void Fetch()
    {
        RemoveLeftovers();
        if (FileSystem.FreeBytes(_data) is { } free && free < FreeBytesNeeded)
        {
            throw new FetchFailure("network", $"needs about 300 MB free in {_data}");
        }

        // curl.exe of Windows 10 1803 and later adds no Mark of the Web, which SmartScreen checks.
        string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
        if (!File.Exists(curl))
        {
            throw new FetchFailure("network", "curl is needed to download Unilens; Windows has it in System32 from Windows 10 1803");
        }

        if (!FileSystem.CreateDirectoryExclusive(_tmp))
        {
            throw new FetchFailure("network", $"cannot write to {_data}");
        }

        // Both downloads end within 30 minutes, the age at which another process takes the lock over.
        string sums = Path.Combine(_tmp, "SHA256SUMS");
        Download(curl, $"{_base}/v{_version}/SHA256SUMS", sums, 120);
        string? expected = ExpectedHash(sums);
        if (expected is null)
        {
            throw new FetchFailure("unusable", $"release v{_version} has no build for {_rid}");
        }

        string archive = Path.Combine(_tmp, _asset);
        Download(curl, $"{_base}/v{_version}/{_asset}", archive, 1500);
        string actual = Sha256(archive);
        if (actual != expected)
        {
            throw new FetchFailure("unusable", $"the download did not match the SHA-256 published with release v{_version}; it was deleted and not run");
        }

        string unpacked = Path.Combine(_tmp, "x", _name);
        Unpack(archive);
        CheckVersion(Path.Combine(unpacked, "unilens.exe"));
        string marker = $"version={_version}\nrid={_rid}\nsha256={actual}\nurl={DisplayUrl($"{_base}/v{_version}/{_asset}")}\ninstalled={Now}\n";
        if (!FileSystem.TryWriteText(Path.Combine(unpacked, ".unilens-download"), marker))
        {
            throw new FetchFailure("network", $"cannot write to {_data}");
        }

        string builds = Path.Combine(_data, "builds");
        if (!FileSystem.TryCreateDirectories(builds))
        {
            throw new FetchFailure("network", $"cannot write to {builds}");
        }

        // A folder of this name that is not a verified build is in the way; nothing runs it.
        if (FileSystem.Exists(_build) && !Installed())
        {
            FileSystem.RenameAndDelete(_build, Path.Combine(_data, "trash." + _pid));
        }

        // Moving fails rather than nesting when another worker installed the build first. An antivirus may hold a file
        // it has just seen for a moment.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(unpacked, _build);
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (Installed())
                {
                    break;
                }

                if (attempt >= 10)
                {
                    throw new FetchFailure("unusable", $"could not move the build into {builds}");
                }

                Thread.Sleep(500);
            }
        }

        try
        {
            File.Delete(Path.Combine(_data, "last-failure"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Another start reads it; the next install removes it.
        }

        RemoveUnusedBuilds();
    }

    /// <summary>Removes what dead processes left: temporary, trash and stale lock folders and failure files.</summary>
    private void RemoveLeftovers()
    {
        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(_data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (string entry in entries)
        {
            string name = Path.GetFileName(entry);
            if (!(name.StartsWith("tmp.", StringComparison.Ordinal) || name.StartsWith("trash.", StringComparison.Ordinal)
                    || name.StartsWith("lock.stale.", StringComparison.Ordinal) || name.StartsWith("last-failure.", StringComparison.Ordinal)))
            {
                continue;
            }

            // This worker has made none of these yet, so one with its pid was left by a dead process whose pid Windows has
            // given to this one; its tmp folder would keep this worker from making its own.
            string pid = name.Substring(name.LastIndexOf('.') + 1);
            if (pid.Length == 0 || pid.Any(c => c is < '0' or > '9') || (pid != _pid.ToString(CultureInfo.InvariantCulture) && IsAlive(pid)))
            {
                continue;
            }

            FileSystem.DeleteTree(entry);
        }
    }

    /// <summary>Records a failure of class network (tried again at the next start) or unusable (an hour later).</summary>
    private void RecordFailure(string kind, string reason)
    {
        string line = $"{Now} {_version}-{_rid} {kind} {reason.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ')}\n";
        string temporary = Path.Combine(_data, "last-failure." + _pid);
        if (FileSystem.TryWriteText(temporary, line))
        {
            FileSystem.ReplaceFile(temporary, Path.Combine(_data, "last-failure"));
        }
    }

    /// <summary>
    /// Downloads <paramref name="url"/> into <paramref name="file"/> with curl within <paramref name="seconds"/>,
    /// failing with a fixed phrase: no text from the network reaches a message. A failure within the first minute is
    /// tried twice more. A redirect may lead only to https://.
    /// </summary>
    private void Download(string curl, string url, string file, int seconds)
    {
        string[] arguments =
        [
            "--proto", "=" + _proto, "--proto-redir", "=https", "--fail", "--silent", "--location", "--retry", "2",
            "--retry-max-time", "60", "--connect-timeout", "15", "--speed-limit", "1024", "--speed-time", "60",
            "--max-time", seconds.ToString(CultureInfo.InvariantCulture), "--output", file, "--write-out", "%{http_code}", url,
        ];
        (int? exited, string output) = RunQuietly(curl, arguments, null);
        int code = exited ?? -1;
        if (code == 0)
        {
            return;
        }

        string shown = DisplayUrl(url);
        string host = shown.Substring(shown.IndexOf("://", StringComparison.Ordinal) + 3);
        int slash = host.IndexOf('/');
        host = slash < 0 ? host : host.Substring(0, slash);
        if (Env("UNILENS_RELEASE_URL").Length == 0 && host == "github.com")
        {
            // GitHub redirects a release file to another host, which may be the one that failed.
            host = "github.com or its download host release-assets.githubusercontent.com";
        }

        string httpCode = new(output.Where(c => c is >= '0' and <= '9').Take(3).ToArray());
        string reason = code switch
        {
            1 => $"{host} redirected the download to an address that is not https://",
            3 => "the release URL is not a valid URL",
            6 => $"could not resolve {host} (offline?)",
            7 => $"could not connect to {host}",
            22 when httpCode == "404" => $"Unilens {_version} is not published at {shown} yet",
            22 => $"{host} answered HTTP {(httpCode.Length > 0 ? httpCode : "error")} for {shown.Substring(shown.LastIndexOf('/') + 1)}",
            28 => "the download timed out",
            35 or 51 or 58 or 60 => $"TLS error talking to {host} (a network that inspects HTTPS needs CURL_CA_BUNDLE, or use UNILENS_RELEASE_URL)",
            37 => "cannot read " + (shown.StartsWith("file://", StringComparison.Ordinal) ? shown.Substring(7) : shown),
            _ => $"the download failed (curl exit {code})",
        };
        throw new FetchFailure("network", reason);
    }

    /// <summary>
    /// Runs a program without a window, with standard input closed, and gives its exit code (null when it ran out of
    /// time and was stopped) and standard output; standard error is dropped. Null <paramref name="timeoutMilliseconds"/>
    /// waits as long as it runs.
    /// </summary>
    private static (int? Code, string Output) RunQuietly(string program, IEnumerable<string> arguments, int? timeoutMilliseconds)
    {
        StringBuilder line = new();
        foreach (string argument in arguments)
        {
            if (line.Length > 0)
            {
                line.Append(' ');
            }

            ProcessRunner.AppendArgument(line, argument);
        }

        using Process process = new();
        process.StartInfo = new ProcessStartInfo(program, line.ToString())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = ConsoleText.Utf8,
        };
        process.ErrorDataReceived += static (_, _) => { };
        process.Start();
        process.BeginErrorReadLine();
        process.StandardInput.Close();
        System.Threading.Tasks.Task<string> output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMilliseconds ?? -1))
        {
            try
            {
                process.Kill();
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception)
            {
                // It has just exited.
            }

            process.WaitForExit();
            return (null, string.Empty);
        }

        process.WaitForExit();
        return (process.ExitCode, output.GetAwaiter().GetResult());
    }

    /// <summary>The expected hash of the archive from SHA256SUMS: "&lt;hash&gt;  &lt;file&gt;" or the binary form
    /// "&lt;hash&gt; *&lt;file&gt;".</summary>
    private string? ExpectedHash(string sums)
    {
        string? text = FileSystem.ReadText(sums);
        if (text is null)
        {
            return null;
        }

        foreach (string raw in text.Split('\n'))
        {
            string[] fields = raw.TrimEnd('\r').Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 2 && (fields[1] == _asset || fields[1] == "*" + _asset) && fields[0].Length == 64
                && fields[0].All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F')))
            {
                return fields[0].ToLowerInvariant();
            }
        }

        return null;
    }

    private static string Sha256(string file)
    {
        using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        // The CNG implementation also runs where FIPS mode refuses the managed one.
        using SHA256Cng sha = new();
        byte[] hash = sha.ComputeHash(stream);
        StringBuilder hex = new(64);
        foreach (byte b in hash)
        {
            hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return hex.ToString();
    }

    /// <summary>
    /// Unpacks the verified archive into tmp.&lt;pid&gt;\x. The archive must hold exactly the folder
    /// unilens-&lt;version&gt;-&lt;rid&gt; of plain files and folders, with unilens.exe in it: no other folder, no "..",
    /// no rooted name, no link and no name Windows would read as something else.
    /// </summary>
    private void Unpack(string archive)
    {
        string couldNot = "could not unpack " + _asset;
        string root = Path.Combine(_tmp, "x");
        try
        {
            using FileStream stream = new(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
            using ZipArchive zip = new(stream, ZipArchiveMode.Read);
            List<(ZipArchiveEntry Entry, string Name)> entries = [];
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                string name = entry.FullName.Replace('\\', '/');
                if (!InsideTop(name))
                {
                    throw new FetchFailure("unusable", $"{couldNot}: it holds more than the folder {_name}");
                }

                entries.Add((entry, name));
            }

            if (entries.Count == 0)
            {
                throw new FetchFailure("unusable", $"{couldNot}: it holds more than the folder {_name}");
            }

            foreach ((ZipArchiveEntry entry, _) in entries)
            {
                if (!PlainEntry(entry))
                {
                    throw new FetchFailure("unusable", $"{couldNot}: it holds more than the folder {_name} of plain files");
                }
            }

            if (!FileSystem.CreateDirectoryExclusive(root))
            {
                throw new FetchFailure("unusable", couldNot);
            }

            string rootPrefix = Path.GetFullPath(root) + "\\";
            foreach ((ZipArchiveEntry entry, string name) in entries)
            {
                bool folder = name.EndsWith("/", StringComparison.Ordinal);
                string target = Path.GetFullPath(Path.Combine(root, name.TrimEnd('/').Replace('/', '\\')));
                if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    throw new FetchFailure("unusable", $"{couldNot}: it holds more than the folder {_name}");
                }

                if (folder)
                {
                    Directory.CreateDirectory(target);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using Stream source = entry.Open();
                using FileStream destination = new(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                source.CopyTo(destination);
            }
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new FetchFailure("unusable", couldNot);
        }

        if (!Usable(Path.Combine(root, _name, "unilens.exe")))
        {
            throw new FetchFailure("unusable", $"{couldNot}: it holds no executable {_name}/unilens.exe");
        }
    }

    /// <summary>Whether an entry's name lies in the archive's one folder and means the same on Windows as written.</summary>
    private bool InsideTop(string name)
    {
        if (name != _name && name != _name + "/" && !name.StartsWith(_name + "/", StringComparison.Ordinal))
        {
            return false;
        }

        string[] parts = name.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0)
            {
                // Only the trailing slash of a folder.
                if (i == parts.Length - 1 && i > 0)
                {
                    continue;
                }

                return false;
            }

            if (part is "." or ".." || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal)
                || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.IndexOf(':') >= 0)
            {
                return false;
            }

            string stem = part.Split('.')[0].TrimEnd(' ');
            if (DeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A plain file or folder: no symbolic link of a Unix archiver and no reparse point of a Windows one.</summary>
    private static bool PlainEntry(ZipArchiveEntry entry)
    {
        int attributes = entry.ExternalAttributes;
        int unixType = (attributes >> 16) & 0xF000;
        if (unixType != 0 && unixType != 0x8000 && unixType != 0x4000)
        {
            return false;
        }

        // FILE_ATTRIBUTE_REPARSE_POINT
        return (attributes & 0x400) == 0;
    }

    /// <summary>Runs the unpacked build's `version`, which must print the plugin's version: this catches a wrong
    /// architecture and a build Windows refuses to run.</summary>
    private void CheckVersion(string executable)
    {
        int? code;
        string output;
        try
        {
            (code, output) = RunQuietly(executable, ["version"], 120000);
        }
        catch (Win32Exception e)
        {
            throw new FetchFailure("unusable", $"the build does not run on this computer ({e.Message})");
        }

        if (code is null)
        {
            throw new FetchFailure("unusable", "the build does not run on this computer (it did not answer within 120 s)");
        }

        if (code != 0)
        {
            throw new FetchFailure("unusable", $"the build does not run on this computer (exit code {code})");
        }

        int end = output.IndexOf('\n');
        string first = end < 0 ? output : output.Substring(0, end);
        string got = new(first.Where(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '+' or '-').Take(40).ToArray());
        if (got != _version)
        {
            throw new FetchFailure("unusable", $"the build reports version {(got.Length > 0 ? got : "nothing")}, not {_version}");
        }
    }

    /// <summary>
    /// Keeps this version's build and the newest other one (the fallback); removes the others unless a running process
    /// has its image in them. A build folder can be renamed while a program runs from it, and its processes would then
    /// lose the path they start a daemon from. When the processes cannot be listed, nothing is removed.
    /// </summary>
    private void RemoveUnusedBuilds()
    {
        List<string>? images = ProcessImages();
        if (images is null)
        {
            return;
        }

        string? keep = NewestOther();
        string keepFolder = keep is null ? string.Empty : BuildOf(keep);
        string[] folders;
        try
        {
            folders = Directory.GetDirectories(Path.Combine(_data, "builds"), "unilens-*-" + _rid);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (string other in folders)
        {
            if (!Path.GetFileName(other).EndsWith("-" + _rid, StringComparison.Ordinal)
                || !File.Exists(Path.Combine(other, ".unilens-download"))
                || string.Equals(other, _build, StringComparison.OrdinalIgnoreCase)
                || string.Equals(other, keepFolder, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] prefixes = new[] { other, FileSystem.FinalPath(other) }
                .Where(p => p is not null)
                .Select(p => p!.TrimEnd('\\') + "\\")
                .ToArray();
            if (images.Any(image => prefixes.Any(prefix => image.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }

            FileSystem.RenameAndDelete(other, Path.Combine(_data, "trash." + _pid));
        }
    }

    /// <summary>The image paths of the running processes this user can see, or null when they cannot be listed.</summary>
    private static List<string>? ProcessImages()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            return null;
        }

        List<string> images = [];
        int self = NativeMethods.GetCurrentProcessId();
        bool sawSelf = false;
        StringBuilder buffer = new(32768);
        foreach (Process process in processes)
        {
            using (process)
            {
                IntPtr handle = NativeMethods.OpenProcess(NativeMethods.ProcessQueryLimitedInformation, false, process.Id);
                if (handle == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    // The image path the system gives is the final one, with links and short names resolved.
                    int size = buffer.Capacity;
                    if (NativeMethods.QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                    {
                        images.Add(buffer.ToString(0, size));
                        sawSelf |= process.Id == self;
                    }
                }
                finally
                {
                    NativeMethods.CloseHandle(handle);
                }
            }
        }

        // A list that misses this very process is no proof that a build is unused.
        return sawSelf ? images : null;
    }

    /// <summary>A failed download: the class (network or unusable) and a fixed phrase that says why.</summary>
    private sealed class FetchFailure(string kind, string message) : Exception(message)
    {
        public string Kind { get; } = kind;
    }
}

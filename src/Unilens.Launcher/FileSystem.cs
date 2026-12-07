using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Unilens.Launcher;

/// <summary>File operations with the semantics the launcher's lock and installs rely on.</summary>
internal static class FileSystem
{
    private const int ShareAll = 0x7;
    private const int OpenExisting = 3;
    private const int BackupSemantics = 0x02000000;

    /// <summary>Creates a folder only when it does not exist yet: the atomic step of taking a lock, as <c>mkdir</c>.</summary>
    public static bool CreateDirectoryExclusive(string path) => NativeMethods.CreateDirectoryW(path, IntPtr.Zero);

    /// <summary>Removes an empty folder.</summary>
    public static bool RemoveEmptyDirectory(string path) => NativeMethods.RemoveDirectoryW(path);

    public static bool TryCreateDirectories(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The first line of a file when it ends with a line break, as <c>read</c> in sh requires; null otherwise. Readers
    /// allow writing and deleting, so they never stand in the way of the process that replaces the file.
    /// </summary>
    public static string? ReadFirstLine(string path)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] buffer = new byte[4096];
            int length = 0;
            int read;
            while (length < buffer.Length && (read = stream.Read(buffer, length, buffer.Length - length)) > 0)
            {
                length += read;
            }

            string text = ConsoleText.Utf8.GetString(buffer, 0, length);
            int end = text.IndexOf('\n');
            return end < 0 ? null : text.Substring(0, end);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The whole text of a file read as UTF-8, or null.</summary>
    public static string? ReadText(string path)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader reader = new(stream, ConsoleText.Utf8);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static bool TryWriteText(string path, string text)
    {
        try
        {
            File.WriteAllText(path, text, ConsoleText.Utf8);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Moves a file over another, retrying briefly while a reader or an antivirus holds the target.</summary>
    public static bool ReplaceFile(string source, string target)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (NativeMethods.MoveFileExW(source, target, NativeMethods.MoveFileReplaceExisting))
            {
                return true;
            }

            if (attempt >= 20)
            {
                return false;
            }

            Thread.Sleep(50);
        }
    }

    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>
    /// Renames <paramref name="path"/> to <paramref name="trash"/>, so that nobody sees it half deleted, and deletes it.
    /// When <paramref name="trash"/> is left over from an earlier removal that could not delete everything, the folder
    /// moves into it, as <c>mv</c> does. Whatever stays in use is deleted by a later worker. Returns false when the
    /// rename failed.
    /// </summary>
    public static bool RenameAndDelete(string path, string trash)
    {
        string target = Directory.Exists(trash) ? Path.Combine(trash, Path.GetFileName(path)) : trash;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Move(path, target);
                }
                else
                {
                    File.Move(path, target);
                }

                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 4 || !Exists(path))
                {
                    return false;
                }

                Thread.Sleep(100);
            }
        }

        DeleteTree(trash);
        return true;
    }

    /// <summary>
    /// Deletes a file or a folder with everything in it, as far as it can: files in use stay. A link inside is removed,
    /// never followed.
    /// </summary>
    public static void DeleteTree(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) == 0)
            {
                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                }

                File.Delete(path);
                return;
            }

            if ((attributes & FileAttributes.ReparsePoint) == 0)
            {
                foreach (string entry in Directory.GetFileSystemEntries(path))
                {
                    DeleteTree(entry);
                }
            }

            NativeMethods.RemoveDirectoryW(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // In use, or gone already: a later worker tries again.
        }
    }

    /// <summary>Whether two paths name one file: the same volume serial number and file index, as <c>test -ef</c>.</summary>
    public static bool SameFile(string left, string right)
    {
        NativeMethods.ByHandleFileInformation? leftId = FileId(left);
        NativeMethods.ByHandleFileInformation? rightId = FileId(right);
        return leftId is { } a && rightId is { } b
            && a.VolumeSerialNumber == b.VolumeSerialNumber
            && a.FileIndexHigh == b.FileIndexHigh
            && a.FileIndexLow == b.FileIndexLow;
    }

    /// <summary>The path of a folder with links, junctions and short names resolved, or null.</summary>
    public static string? FinalPath(string path)
    {
        using SafeFileHandle handle = NativeMethods.CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return null;
        }

        StringBuilder buffer = new(32768);
        int length = NativeMethods.GetFinalPathNameByHandleW(handle, buffer, buffer.Capacity, 0);
        if (length <= 0 || length >= buffer.Capacity)
        {
            return null;
        }

        string final = buffer.ToString();
        if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
        {
            return @"\\" + final.Substring(8);
        }

        return final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final.Substring(4) : final;
    }

    /// <summary>Free bytes for this user on the volume of <paramref name="folder"/>, or null when unknown.</summary>
    public static ulong? FreeBytes(string folder) =>
        NativeMethods.GetDiskFreeSpaceExW(folder, out ulong available, out _, out _) ? available : null;

    private static NativeMethods.ByHandleFileInformation? FileId(string path)
    {
        try
        {
            using SafeFileHandle handle = NativeMethods.CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid || !NativeMethods.GetFileInformationByHandle(handle, out NativeMethods.ByHandleFileInformation information))
            {
                return null;
            }

            return information;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The full path of this program's file.</summary>
    public static string ModulePath()
    {
        StringBuilder buffer = new(32768);
        int length = NativeMethods.GetModuleFileNameW(IntPtr.Zero, buffer, buffer.Capacity);
        if (length <= 0)
        {
            throw new InvalidOperationException("GetModuleFileNameW failed: " + Marshal.GetLastWin32Error());
        }

        return buffer.ToString(0, length);
    }
}

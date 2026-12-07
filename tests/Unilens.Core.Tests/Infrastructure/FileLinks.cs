using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Unilens.Tests.Infrastructure;

/// <summary>
/// Links for tests. On Windows a symbolic link takes Developer Mode or an elevated process (GitHub's Windows runners run
/// elevated). A test that needs a symbolic link is skipped where this process cannot create one; a link to a folder by
/// its absolute path is a junction there instead, which the code under test resolves the same way: both are reparse
/// points that <see cref="FileSystemInfo.ResolveLinkTarget(bool)"/> follows.
/// </summary>
internal static class FileLinks
{
    private const string SkipReason =
        "This process cannot create symbolic links: on Windows that needs Developer Mode or an elevated process.";

    private static readonly Lazy<bool> SymbolicLinksWork = new(ProbeSymbolicLinks);

    /// <summary>Skips the current test when this process cannot create a symbolic link.</summary>
    public static void SkipUnlessSymbolicLinksWork() => Assert.SkipUnless(SymbolicLinksWork.Value, SkipReason);

    /// <summary>
    /// Creates <paramref name="link"/> as a link to the folder <paramref name="target"/>: a symbolic link, or a junction
    /// on Windows when this process cannot create a symbolic link.
    /// </summary>
    public static void CreateDirectoryLink(string link, string target)
    {
        if (OperatingSystem.IsWindows() && !SymbolicLinksWork.Value)
        {
            CreateJunction(link, target);
        }
        else
        {
            Directory.CreateSymbolicLink(link, target);
        }
    }

    private static bool ProbeSymbolicLinks()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        string folder = Directory.CreateTempSubdirectory("unilens-link-probe-").FullName;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(folder, "link"), Directory.CreateDirectory(Path.Combine(folder, "target")).FullName);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // ERROR_PRIVILEGE_NOT_HELD.
            return false;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Makes a new, empty folder <paramref name="link"/> a junction (a mount point) to <paramref name="target"/>.</summary>
    [SupportedOSPlatform("windows")]
    private static void CreateJunction(string link, string target)
    {
        const uint IoReparseTagMountPoint = 0xA0000003;
        const uint FsctlSetReparsePoint = 0x000900A4;
        const uint GenericWrite = 0x40000000;
        const uint OpenExisting = 3;
        const uint FileFlagOpenReparsePoint = 0x00200000;
        const uint FileFlagBackupSemantics = 0x02000000;

        // A junction holds an absolute target, as an NT path for the system and as a plain path to show.
        string full = Path.GetFullPath(target);
        byte[] substituteName = Encoding.Unicode.GetBytes(@"\??\" + full);
        byte[] printName = Encoding.Unicode.GetBytes(full);

        // REPARSE_DATA_BUFFER of a mount point: the tag, the length of what follows the header, a reserved word, the
        // offsets and lengths of both names, then both names, each followed by a null character.
        int dataLength = 8 + substituteName.Length + 2 + printName.Length + 2;
        byte[] buffer = new byte[8 + dataLength];
        Span<byte> span = buffer;
        BinaryPrimitives.WriteUInt32LittleEndian(span, IoReparseTagMountPoint);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], checked((ushort)dataLength));
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], checked((ushort)substituteName.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..], checked((ushort)(substituteName.Length + 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(span[14..], checked((ushort)printName.Length));
        substituteName.CopyTo(span[16..]);
        printName.CopyTo(span[(16 + substituteName.Length + 2)..]);

        Directory.CreateDirectory(link);
        using SafeFileHandle handle = CreateFileW(link, GenericWrite, 0, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot open {link}");
        }

        if (!DeviceIoControl(handle, FsctlSetReparsePoint, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot make {link} a junction to {full}");
        }
    }

    // Plain P/Invokes: LibraryImport would need unsafe code in the test project for these two calls.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, byte[] inBuffer, int inBufferSize, IntPtr outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);
}

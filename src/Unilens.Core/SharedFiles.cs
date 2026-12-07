using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Unilens;

/// <summary>
/// Reads files while other programs may write, rename or delete them. On Windows a file that a process has open cannot
/// be deleted, moved aside, replaced or rewritten unless that process shares it, and the <see cref="File"/> readers share
/// reading only: git deleting a file to write it anew, an editor moving the old file aside, replacing it with
/// <c>ReplaceFile</c> or a POSIX rename, or writing it in place, would fail during a scan. Every reader of a project file
/// goes through here. A save with <c>MoveFileEx</c> (<see cref="File.Move(string, string, bool)"/>) over an open file
/// still fails, whatever the reader shares, so readers keep files open no longer than a read.
/// </summary>
public static class SharedFiles
{
    /// <summary>The sharing every reader grants: others may read, write, rename and delete the file meanwhile.</summary>
    public const FileShare Share = FileShare.ReadWrite | FileShare.Delete;

    /// <summary>Opens a file for reading, as <see cref="File.OpenRead"/> does but with <see cref="Share"/>.</summary>
    public static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, Share);

    /// <summary>Opens a handle for reading with <see cref="Share"/>, for <see cref="RandomAccess"/>.</summary>
    public static SafeFileHandle OpenHandle(string path) => File.OpenHandle(path, FileMode.Open, FileAccess.Read, Share);

    /// <summary>
    /// Opens a file as text as <see cref="File.OpenText"/> does: UTF-8 unless a byte order mark names another Unicode
    /// encoding.
    /// </summary>
    public static StreamReader OpenText(string path) =>
        new(OpenRead(path), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

    /// <summary>The bytes of a file, as <see cref="File.ReadAllBytes"/> returns them.</summary>
    public static byte[] ReadAllBytes(string path)
    {
        // No buffer of its own: the bytes are read in one call.
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, Share, bufferSize: 0, FileOptions.SequentialScan);
        return ReadAllBytes(stream, path);
    }

    /// <summary>
    /// The bytes of <paramref name="stream"/>, as many as its length says. Writers are allowed, so the file may be cut
    /// during the read; that throws <see cref="EndOfStreamException"/>, as <see cref="File.ReadAllBytes"/> does, so that
    /// callers retry instead of taking part of the file for all of it.
    /// </summary>
    internal static byte[] ReadAllBytes(Stream stream, string path)
    {
        long length = stream.Length;
        if (length > Array.MaxLength)
        {
            throw new IOException($"{path} is too large to read ({length} bytes).");
        }

        if (length == 0)
        {
            // Some files report no length although they have content; read them to the end.
            using MemoryStream content = new();
            stream.CopyTo(content);
            return content.ToArray();
        }

        byte[] bytes = new byte[length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>The text of a file, decoded as <see cref="File.ReadAllText(string)"/> does (see <see cref="OpenText"/>).</summary>
    public static string ReadAllText(string path)
    {
        using StreamReader reader = OpenText(path);
        return reader.ReadToEnd();
    }

    /// <summary>The text of a file, decoded as <see cref="File.ReadAllTextAsync(string, CancellationToken)"/> does.</summary>
    public static async Task<string> ReadAllTextAsync(string path, CancellationToken cancellationToken)
    {
        FileStream stream = new(path, FileMode.Open, FileAccess.Read, Share, bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The lines of a file, decoded as <see cref="File.ReadLines(string)"/> does. The file is opened when the enumeration
    /// starts and closed when it ends or is disposed, so errors surface on the first <c>MoveNext</c>.
    /// </summary>
    public static IEnumerable<string> ReadLines(string path)
    {
        using StreamReader reader = OpenText(path);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }
}

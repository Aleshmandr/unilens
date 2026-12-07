using System.Text;
using System.Text.Unicode;
using Microsoft.CodeAnalysis.Text;

namespace Unilens.Workspace;

/// <summary>A text file read from disk with the stamp it had.</summary>
internal sealed record LoadedText(SourceText Text, FileStamp Stamp);

/// <summary>How a file is written: line ending, final newline and byte order mark.</summary>
/// <param name="LineEnding">The line break to use: <c>"\n"</c>, <c>"\r\n"</c> or <c>"\r"</c>.</param>
/// <param name="FinalNewline">True to end with a line break, false to end without one, <c>null</c> to leave as is.</param>
/// <param name="Encoding">The encoding, including whether it writes a byte order mark.</param>
public sealed record TextFileFormat(string LineEnding, bool? FinalNewline, Encoding Encoding);

/// <summary>Reads and writes source files, keeping their encoding, byte order mark and line endings.</summary>
public static class TextFiles
{
    /// <summary>UTF-8 without a byte order mark.</summary>
    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>UTF-8 with a byte order mark.</summary>
    public static readonly Encoding Utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    /// <summary>
    /// The encoding of a file without a byte order mark that is not valid UTF-8 (a legacy code page such as
    /// Windows-1251 or 1252). Latin-1 maps every byte to one character and back, so the bytes an edit does not touch
    /// are written back unchanged; a character it cannot hold fails the write instead of turning into <c>?</c>.
    /// </summary>
    public static readonly Encoding LegacySingleByte = Encoding.GetEncoding(
        "iso-8859-1",
        EncoderFallback.ExceptionFallback,
        DecoderFallback.ExceptionFallback);

    /// <summary>Reads a file as <see cref="SourceText"/>, detecting the encoding from its byte order mark.</summary>
    internal static LoadedText? TryRead(string path)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                FileStamp? stamp = FileStamp.TryGet(path);
                if (stamp is null)
                {
                    return null;
                }

                byte[] bytes = SharedFiles.ReadAllBytes(path);
                Encoding encoding = DetectEncoding(bytes);
                SourceText text = SourceText.From(bytes, bytes.Length, encoding, SourceHashAlgorithm.Sha256);
                return new LoadedText(text, stamp.Value with { Length = bytes.Length });
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException) when (attempt < 2)
            {
                // Another process is writing the file; try again shortly.
                Thread.Sleep(20);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// The encoding of a file's bytes: from its byte order mark, otherwise UTF-8 without one when the bytes are valid
    /// UTF-8, otherwise <see cref="LegacySingleByte"/>.
    /// </summary>
    public static Encoding DetectEncoding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return Utf8WithBom;
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return Encoding.Unicode;
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return Encoding.BigEndianUnicode;
        }

        // Decoding invalid UTF-8 would replace the bytes with U+FFFD, and writing the file would then lose them.
        return Utf8.IsValid(bytes) ? Utf8NoBom : LegacySingleByte;
    }

    /// <summary>The most frequent line ending in <paramref name="text"/>, or <c>null</c> when it has none.</summary>
    public static string? GetDominantLineEnding(string text)
    {
        int crlf = 0;
        int lf = 0;
        int cr = 0;
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] == '\r')
            {
                if (index + 1 < text.Length && text[index + 1] == '\n')
                {
                    crlf++;
                    index++;
                }
                else
                {
                    cr++;
                }
            }
            else if (text[index] == '\n')
            {
                lf++;
            }
        }

        if (crlf == 0 && lf == 0 && cr == 0)
        {
            return null;
        }

        return crlf >= lf && crlf >= cr ? "\r\n" : lf >= cr ? "\n" : "\r";
    }

    /// <summary>Whether the text ends with a line break.</summary>
    public static bool EndsWithLineBreak(string text) => text.Length > 0 && text[^1] is '\n' or '\r';

    /// <summary>Converts every line break to the format's line ending and applies the final newline rule.</summary>
    public static string Normalize(string text, TextFileFormat format)
    {
        StringBuilder builder = new(text.Length + 64);
        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            if (character == '\r')
            {
                if (index + 1 < text.Length && text[index + 1] == '\n')
                {
                    index++;
                }

                builder.Append(format.LineEnding);
            }
            else if (character == '\n')
            {
                builder.Append(format.LineEnding);
            }
            else
            {
                builder.Append(character);
            }
        }

        string result = builder.ToString();
        if (format.FinalNewline == true && result.Length > 0 && !EndsWithLineBreak(result))
        {
            result += format.LineEnding;
        }
        else if (format.FinalNewline == false)
        {
            result = result.TrimEnd('\r', '\n');
        }

        return result;
    }

    /// <summary>
    /// Decides how to write a file. An existing file keeps its byte order mark, its dominant line ending and its final
    /// newline unless <c>.editorconfig</c> sets <c>end_of_line</c> or <c>insert_final_newline</c>. A new file follows
    /// <c>.editorconfig</c> (<c>charset</c> too) and otherwise uses the line endings of <paramref name="text"/>, or
    /// <c>"\n"</c> when it has none.
    /// </summary>
    public static TextFileFormat GetFormat(string path, string text, IReadOnlyDictionary<string, string> editorConfig)
    {
        string? existing = null;
        Encoding? encoding = null;
        try
        {
            if (File.Exists(path))
            {
                byte[] bytes = SharedFiles.ReadAllBytes(path);
                encoding = DetectEncoding(bytes);
                existing = encoding.GetString(bytes, encoding.GetPreamble().Length, bytes.Length - encoding.GetPreamble().Length);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            existing = null;
        }

        encoding ??= editorConfig.GetValueOrDefault("charset") switch
        {
            "utf-8-bom" => Utf8WithBom,
            "utf-16le" => Encoding.Unicode,
            "utf-16be" => Encoding.BigEndianUnicode,
            _ => Utf8NoBom,
        };

        string lineEnding = editorConfig.GetValueOrDefault("end_of_line") switch
        {
            "lf" => "\n",
            "crlf" => "\r\n",
            "cr" => "\r",
            // Not Environment.NewLine: the same edit writes the same bytes on every platform.
            _ => (existing is not null ? GetDominantLineEnding(existing) : null) ?? GetDominantLineEnding(text) ?? "\n",
        };

        bool? finalNewline = editorConfig.GetValueOrDefault("insert_final_newline") switch
        {
            "true" => true,
            "false" => false,
            _ => existing is not null && existing.Length > 0 ? EndsWithLineBreak(existing) : null,
        };

        return new TextFileFormat(lineEnding, finalNewline, encoding);
    }

    /// <summary>
    /// Writes <paramref name="text"/> with <paramref name="encoding"/>, creating the folder when needed. The bytes go to
    /// a temporary file next to the target that then replaces it, so a failure (a full disk) never leaves a truncated
    /// file. A file that may not be written (read-only, locked) fails as a direct write would, and a symbolic link keeps
    /// pointing at its target, which is the file replaced. On Windows, where another process that has the file open
    /// keeps it from being replaced, the replacement is tried again for a moment and then the file is written in place;
    /// should that fail halfway, the temporary file is kept and the error names it.
    /// </summary>
    public static void Write(string path, string text, Encoding encoding)
    {
        // Encode before touching the disk: a character the encoding cannot hold fails here.
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
        FileInfo info = new(path);
        string target = info.Exists && info.LinkTarget is not null
            ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path
            : path;
        string directory = Path.GetDirectoryName(Path.GetFullPath(target))!;
        Directory.CreateDirectory(directory);
        bool exists = File.Exists(target);
        if (exists)
        {
            // Opening for writing checks permissions and locks exactly as a direct write would, without truncating.
            new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose();
        }

        // A hidden name ending in '~': Unity and the workspace ignore it.
        string temporary = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.unilens~");
        bool keepTemporary = false;
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
            }

            if (exists && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(target));
            }

            if (!TryReplace(temporary, target, exists))
            {
                // Windows refuses to replace a file another process has open (access denied, or a sharing violation
                // without delete sharing), as a virus scanner or an editor may hold it; write it in place as an editor
                // would. Opening, locking and a refused change of length leave the file as it was. Unbuffered, the write
                // fails where it happens, not in a Dispose whose error would hide the one that names the temporary file.
                using FileStream stream = new(target, FileMode.Open, FileAccess.Write, FileShare.Read, bufferSize: 0);
                if (bytes.Length > 0 && OperatingSystem.IsWindows())
                {
                    // A lock another process holds on part of the file refuses a write there but not cutting the file
                    // shorter, so take the range first: such a lock fails here. Ours goes with the handle.
                    stream.Lock(0, bytes.Length);
                }

                if (bytes.Length < stream.Length)
                {
                    // Windows refuses to shrink a file another process has mapped; a longer text needs no length set.
                    stream.SetLength(bytes.Length);
                }

                try
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    keepTemporary = true;
                    throw new IOException($"{exception.Message} The file may be cut short; its new text is in {temporary}.", exception);
                }
            }
        }
        finally
        {
            if (!keepTemporary)
            {
                TryDelete(temporary);
            }
        }
    }

    /// <summary>
    /// Moves <paramref name="temporary"/> over <paramref name="target"/>; <c>false</c> when Windows still refuses to
    /// replace an existing file after a few short waits.
    /// </summary>
    private static bool TryReplace(string temporary, string target, bool exists)
    {
        ReadOnlySpan<int> delays = [10, 20, 30, 50, 90];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, target, overwrite: exists);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && exists && OperatingSystem.IsWindows())
            {
                if (attempt == delays.Length)
                {
                    return false;
                }

                Thread.Sleep(delays[attempt]);
            }
        }
    }

    private static void TryDelete(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A virus scanner may hold the new file for a moment on Windows. A leftover temporary file is hidden
                // from Unity and harmless.
                if (attempt == 2 || !OperatingSystem.IsWindows())
                {
                    return;
                }

                Thread.Sleep(20);
            }
        }
    }
}

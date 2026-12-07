using System.Text;

namespace Unilens.Commands;

/// <summary>
/// The encoding of what the commands print. On Windows, <see cref="Console.Out"/> and <see cref="Console.Error"/> encode
/// with the console's code page (an OEM one such as 866 or 437) even when the output goes to a file or a pipe, so a path
/// with non-ASCII letters reaches a reader that expects UTF-8 (Claude Code, Git Bash, an editor) garbled.
/// </summary>
internal static class ConsoleOutput
{
    /// <summary>
    /// On Windows, writes redirected standard output and standard error as UTF-8 without a byte order mark. Output to a
    /// console keeps the normal writers, which the console decodes itself. <see cref="Console.OutputEncoding"/> stays
    /// untouched: setting it changes the code page of the whole console, for every program that shares it. PowerShell
    /// decodes a program's captured, piped or redirected output with <c>[Console]::OutputEncoding</c>, so in a console
    /// with an OEM code page it shows non-ASCII letters garbled until that is set to UTF-8; Claude's tool consoles use
    /// UTF-8 already, and <c>cmd</c> redirection, Git Bash and Claude Code take the bytes as they are.
    /// </summary>
    public static void UseUtf8WhenRedirected()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (Console.IsOutputRedirected)
        {
            Console.SetOut(CreateWriter(Console.OpenStandardOutput()));
        }

        if (Console.IsErrorRedirected)
        {
            Console.SetError(CreateWriter(Console.OpenStandardError()));
        }
    }

    /// <summary>A writer of UTF-8 without a byte order mark that flushes every write, as the console's own writers do.</summary>
    internal static TextWriter CreateWriter(Stream stream) =>
        TextWriter.Synchronized(new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true });
}

using System;
using System.IO;
using System.Text;

namespace Unilens.Launcher;

/// <summary>
/// Writes text to standard output and error: UTF-16 to a console window, else UTF-8 without a byte order mark. The
/// console's code page (866 for the processes Claude Code starts here) would garble every character outside it.
/// </summary>
internal static class ConsoleText
{
    public static readonly UTF8Encoding Utf8 = new(false);

    private static Stream? _output;
    private static Stream? _error;

    public static void Out(string line) => Write(NativeMethods.StdOutputHandle, line + "\n");

    public static void Error(string line) => Write(NativeMethods.StdErrorHandle, line + "\n");

    /// <summary>Standard output as bytes, for the stand-in server's messages.</summary>
    public static Stream OutputStream => _output ??= Console.OpenStandardOutput();

    private static void Write(int which, string text)
    {
        IntPtr handle = NativeMethods.GetStdHandle(which);
        if (handle == IntPtr.Zero || handle == NativeMethods.InvalidHandleValue)
        {
            return;
        }

        if (NativeMethods.GetConsoleMode(handle, out _))
        {
            NativeMethods.WriteConsoleW(handle, text, text.Length, out _, IntPtr.Zero);
            return;
        }

        Stream stream = which == NativeMethods.StdErrorHandle
            ? _error ??= Console.OpenStandardError()
            : OutputStream;
        byte[] bytes = Utf8.GetBytes(text);
        try
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }
        catch (IOException)
        {
            // The reader has gone; there is nobody left to tell.
        }
    }
}

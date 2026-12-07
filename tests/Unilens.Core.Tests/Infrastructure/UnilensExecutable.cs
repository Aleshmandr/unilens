using System.Diagnostics;
using Unilens.Instances;

namespace Unilens.Tests.Infrastructure;

/// <summary>What a run of the <c>unilens</c> executable printed, as bytes.</summary>
public sealed record UnilensRun(int ExitCode, byte[] Output, byte[] Error);

/// <summary>
/// Runs the <c>unilens</c> executable that the build copies next to the tests, with redirected standard streams and a
/// console of its own without a window, as Claude Code starts hooks and servers on Windows: that console has the system's
/// OEM code page, which <see cref="Console"/> uses unless Unilens decides otherwise.
/// </summary>
public static class UnilensExecutable
{
    public static string Path { get; } = System.IO.Path.Combine(
        AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "unilens.exe" : "unilens");

    /// <summary>Starts the executable with <paramref name="home"/> as its state root.</summary>
    public static Process Start(IEnumerable<string> arguments, string home)
    {
        ProcessStartInfo startInfo = new(Path)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment[InstancePaths.HomeVariable] = home;
        return Process.Start(startInfo)!;
    }

    /// <summary>Runs the executable to its end, with <paramref name="input"/> on its standard input.</summary>
    public static async Task<UnilensRun> RunAsync(IEnumerable<string> arguments, string home, byte[]? input = null)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        using Process process = Start(arguments, home);
        return await FinishAsync(process, input, timeout.Token);
    }

    /// <summary>Writes <paramref name="input"/>, closes the standard input and collects the output until the process exits.</summary>
    public static async Task<UnilensRun> FinishAsync(Process process, byte[]? input, CancellationToken cancellationToken)
    {
        Task<byte[]> output = ReadAllAsync(process.StandardOutput.BaseStream, cancellationToken);
        Task<byte[]> error = ReadAllAsync(process.StandardError.BaseStream, cancellationToken);
        if (input is not null)
        {
            await process.StandardInput.BaseStream.WriteAsync(input, cancellationToken);
        }

        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return new UnilensRun(process.ExitCode, await output, await error);
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken cancellationToken)
    {
        using MemoryStream memory = new();
        await stream.CopyToAsync(memory, cancellationToken);
        return memory.ToArray();
    }
}

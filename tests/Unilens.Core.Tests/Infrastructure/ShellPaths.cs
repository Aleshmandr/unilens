namespace Unilens.Tests.Infrastructure;

/// <summary>How Git Bash and WSL spell a Windows drive path, for tests of the paths agents pass on Windows.</summary>
public static class ShellPaths
{
    /// <summary><c>C:\Users\x</c> as Git Bash spells it: <c>/c/Users/x</c>.</summary>
    public static string GitBash(string windowsPath) =>
        "/" + char.ToLowerInvariant(windowsPath[0]) + windowsPath[2..].Replace('\\', '/');

    /// <summary><c>C:\Users\x</c> as WSL spells it: <c>/mnt/c/Users/x</c>.</summary>
    public static string Wsl(string windowsPath) => "/mnt" + GitBash(windowsPath);
}

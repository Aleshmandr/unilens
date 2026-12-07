namespace Unilens.Tests.Infrastructure;

/// <summary>
/// What Unity does to the files and folders a daemon uses: it moves a newly compiled assembly over the old one, a package
/// update deletes or renames files and writes new ones, and it deletes and recreates <c>Library/ScriptAssemblies/</c>.
/// On Windows each of these fails while another process holds the file or folder without sharing it, so a test that
/// runs them fails there when Unilens holds one. On macOS and Linux they always succeed.
/// </summary>
internal static class UnityFileOperations
{
    /// <summary>Asserts that no process holds the file open: an exclusive open succeeds.</summary>
    public static void AssertNotHeld(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();

    /// <summary>Replaces a file in every way Unity does, leaving <paramref name="bytes"/> in its place.</summary>
    public static void Replace(string path, byte[] bytes)
    {
        AssertNotHeld(path);

        // A compilation writes a temporary file and moves it over the assembly.
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, path, overwrite: true);

        // A package update renames or deletes the old file, then writes the new one.
        string old = path + ".old";
        File.Move(path, old);
        File.Delete(old);
        File.WriteAllBytes(path, bytes);
    }
}

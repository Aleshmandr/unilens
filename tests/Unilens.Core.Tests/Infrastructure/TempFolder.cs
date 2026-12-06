namespace Unilens.Tests.Infrastructure;

/// <summary>An empty temporary folder for tests that lay out folders themselves; deleted when disposed.</summary>
public sealed class TempFolder : IDisposable
{
    private TempFolder(string rootPath)
    {
        RootPath = rootPath;
    }

    /// <summary>The folder, absolute.</summary>
    public string RootPath { get; }

    public static TempFolder Create() => new(Directory.CreateTempSubdirectory("unilens-").FullName);

    /// <summary>Creates the folder <paramref name="relativePath"/> and returns its absolute path.</summary>
    public string Folder(string relativePath)
    {
        string path = Path.GetFullPath(Path.Combine(RootPath, relativePath));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Creates the smallest folder Unilens takes for a Unity project: <c>Assets/</c> and <c>ProjectSettings/ProjectVersion.txt</c>.</summary>
    public string UnityProject(string relativePath)
    {
        string root = Folder(relativePath);
        Directory.CreateDirectory(Path.Combine(root, "Assets"));
        Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
        File.WriteAllText(Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.0f1\n");
        return root;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(RootPath, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The system cleans its temporary folder.
        }
    }
}

namespace Unilens.Projects;

/// <summary>Produces an immutable <see cref="ProjectModel"/> from the files on disk.</summary>
public interface IProjectModelLoader
{
    /// <summary>Reads the project at <paramref name="rootPath"/>. Problems become skipped projects, never exceptions.</summary>
    ProjectModel Load(string rootPath, UnilensConfiguration configuration, CancellationToken cancellationToken = default);
}

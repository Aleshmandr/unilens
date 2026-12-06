using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Unilens.Features.Refactoring;
using Unilens.Projects;
using Unilens.Workspace;

namespace Unilens.Features.Formatting;

/// <summary>The documents a formatting tool works on, one per file, and the inputs it could not use.</summary>
/// <param name="Documents">Editable C# documents, one per file (source projects first for linked files).</param>
/// <param name="Problems">One line per path or project that was skipped, with the reason.</param>
public sealed record DocumentSelection(ImmutableArray<Document> Documents, ImmutableArray<string> Problems)
{
    /// <summary>Selects files (relative or absolute) and, optionally, every document of a project by name or assembly name.</summary>
    public static DocumentSelection Select(ProjectSession session, Solution solution, IEnumerable<string> files, string? project)
    {
        Dictionary<string, Document> documents = new(PathComparer.Instance);
        List<string> problems = [];
        foreach (string file in files.Where(f => !string.IsNullOrWhiteSpace(f)))
        {
            ImmutableArray<Document> found = session.FindDocuments(solution, file);
            if (found.IsEmpty)
            {
                problems.Add($"{session.ToRelativePath(session.ToAbsolutePath(file))}: not a C# file of the loaded projects.");
            }
            else if (RefactoringTargets.IsReadOnly(solution, session, found[0].FilePath!))
            {
                problems.Add($"{session.ToRelativePath(found[0].FilePath!)}: in a package, which is read-only.");
            }
            else
            {
                documents.TryAdd(found[0].FilePath!, found[0]);
            }
        }

        if (!string.IsNullOrWhiteSpace(project))
        {
            Project? match = solution.Projects.FirstOrDefault(p => p.Name == project.Trim())
                ?? solution.Projects.FirstOrDefault(p => p.AssemblyName == project.Trim());
            if (match is null)
            {
                IEnumerable<string> names = solution.Projects.Where(p => session.GetProjectKind(p.Id) == ProjectKind.Source).Select(p => p.Name).Order(StringComparer.Ordinal);
                problems.Add($"No project named '{project}'. Source projects: {string.Join(", ", names)}.");
            }
            else if (session.GetProjectKind(match.Id) == ProjectKind.Package)
            {
                problems.Add($"{match.Name} is a package project, which is read-only.");
            }
            else
            {
                foreach (Document document in match.Documents.Where(d => d.FilePath is not null).OrderBy(d => d.FilePath, StringComparer.Ordinal))
                {
                    documents.TryAdd(document.FilePath!, document);
                }
            }
        }

        return new DocumentSelection([.. documents.Values.OrderBy(d => d.FilePath, StringComparer.Ordinal)], [.. problems]);
    }
}

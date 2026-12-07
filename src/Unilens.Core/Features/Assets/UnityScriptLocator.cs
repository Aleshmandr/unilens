using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Unilens.Unity;
using Unilens.Workspace;

namespace Unilens.Features.Assets;

/// <summary>A script asset: a Unity object class and the <c>.cs</c> file whose <c>.meta</c> GUID assets use for it.</summary>
internal sealed record UnityScript(INamedTypeSymbol Type, string Path, string Guid);

/// <summary>Finds the script asset of a type: Unity refers to a <c>MonoBehaviour</c> or <c>ScriptableObject</c> by the GUID of the file named after it.</summary>
internal sealed class UnityScriptLocator
{
    private readonly ProjectSession _session;
    private readonly UnityAssetIndex _index;

    public UnityScriptLocator(ProjectSession session, UnityAssetIndex index)
    {
        _session = session;
        _index = index;
    }

    /// <summary>The script of <paramref name="type"/>, or <c>null</c> with the reason in <paramref name="problem"/>.</summary>
    public UnityScript? Locate(INamedTypeSymbol type, out string? problem)
    {
        problem = null;
        string name = SymbolDisplayName(type);
        if (!UnitySymbols.IsUnityObject(type))
        {
            problem = $"{name} is not a UnityEngine.Object, so no asset refers to it by GUID.";
            return null;
        }

        if (type.ContainingType is not null)
        {
            problem = $"{name} is a nested class: Unity cannot use it as a script, so assets do not refer to it.";
            return null;
        }

        if (type.IsGenericType)
        {
            problem = $"{name} is generic: Unity cannot use it as a script; assets refer to its non-generic subclasses.";
            return null;
        }

        string expected = type.Name + ".cs";
        string[] files = [.. type.Locations
            .Where(l => l.IsInSource && !string.IsNullOrEmpty(l.SourceTree?.FilePath))
            .Select(l => l.SourceTree!.FilePath)
            .Distinct(PathComparer.Instance)];
        if (files.Length == 0)
        {
            return LocateInPackages(type, expected, out problem);
        }

        string? file = files.FirstOrDefault(f => Path.GetFileName(f) == expected)
            ?? files.FirstOrDefault(f => Path.GetFileName(f).Equals(expected, StringComparison.OrdinalIgnoreCase));
        if (file is null)
        {
            problem = $"{name} is declared in {string.Join(", ", files.Select(_session.ToRelativePath))}; Unity uses a class as a script only " +
                $"from a file named {expected}, so assets cannot refer to it.";
            return null;
        }

        string relative = _session.ToRelativePath(file);
        string? guid = _index.GetGuid(relative) ?? UnityMetaFiles.GetScriptGuid(file);
        if (guid is null)
        {
            problem = $"{relative} has no .meta file yet (Unity creates it when it imports the script), so no asset refers to {name}.";
            return null;
        }

        return new UnityScript(type, relative, guid);
    }

    /// <summary>
    /// The scripts of a type and of its non-abstract subclasses (an abstract script has no components of its own, and a
    /// subclass carries the base class's fields).
    /// </summary>
    public async Task<IReadOnlyList<UnityScript>> LocateWithSubclassesAsync(INamedTypeSymbol type, Solution solution, CancellationToken cancellationToken)
    {
        List<UnityScript> scripts = [];
        if (!type.IsAbstract && Locate(type, out _) is { } own)
        {
            scripts.Add(own);
        }

        if (type.IsSealed || type.TypeKind != TypeKind.Class)
        {
            return scripts;
        }

        IEnumerable<INamedTypeSymbol> derived = await SymbolFinder.FindDerivedClassesAsync(type.OriginalDefinition, solution, transitive: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (INamedTypeSymbol subclass in derived.Where(d => !d.IsAbstract).Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default))
        {
            if (Locate(subclass, out _) is { } script && !scripts.Any(s => s.Guid == script.Guid))
            {
                scripts.Add(script);
            }
        }

        return [.. scripts.OrderBy(s => s.Path, StringComparer.Ordinal)];
    }

    private static string SymbolDisplayName(ISymbol symbol) => Symbols.SymbolFormat.GetQualifiedName(symbol);

    // A type from a package assembly: the package's script of the same name, when exactly one exists.
    private UnityScript? LocateInPackages(INamedTypeSymbol type, string fileName, out string? problem)
    {
        string name = SymbolDisplayName(type);
        IReadOnlyList<string> candidates = _index.Read(store => store.FindPackageScripts(fileName)) ?? [];
        if (candidates.Count > 1)
        {
            candidates = [.. candidates.Where(c => Declares(c, type))];
        }

        if (candidates.Count == 1 && _index.GetGuid(candidates[0]) is { } guid)
        {
            problem = null;
            return new UnityScript(type, candidates[0], guid);
        }

        problem = candidates.Count > 1
            ? $"{name} comes from a package assembly and several package scripts are named {fileName}: {string.Join(", ", candidates)}. Pass one of them as the target."
            : $"{name} comes from {type.ContainingAssembly?.Name ?? "an assembly"} without a script file in the project or its packages: " +
                "built-in Unity components are stored by class id, not by a script GUID, and Unilens indexes script references only.";
        return null;
    }

    // Whether a package script declares the type: its namespace and class name appear in the text.
    private bool Declares(string path, INamedTypeSymbol type)
    {
        try
        {
            string text = SharedFiles.ReadAllText(_session.ToAbsolutePath(path));
            bool hasNamespace = type.ContainingNamespace is not { IsGlobalNamespace: false } ns || text.Contains("namespace " + ns.ToDisplayString(), StringComparison.Ordinal);
            return hasNamespace && text.Contains("class " + type.Name, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

using System.Collections.Immutable;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Unilens.Projects;

/// <summary>The raw content of a legacy-format <c>.csproj</c> that Unity writes. Paths are absolute.</summary>
internal sealed record CsprojFile(
    string Name,
    string Path,
    string AssemblyName,
    string LangVersion,
    string? Nullable,
    bool AllowUnsafe,
    ImmutableArray<string> Defines,
    ImmutableArray<string> NoWarn,
    ImmutableArray<string> Compile,
    ImmutableArray<string> References,
    ImmutableArray<string> ProjectReferences,
    ImmutableArray<string> Analyzers,
    ImmutableArray<string> AdditionalFiles);

/// <summary>Reads Unity's project files as plain XML, without MSBuild.</summary>
internal static class CsprojReader
{
    public static CsprojFile Read(string path)
    {
        string directory = System.IO.Path.GetDirectoryName(path)!;
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        XDocument document;
        using (FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            document = XDocument.Load(stream);
        }

        string? assemblyName = null;
        string langVersion = "latest";
        string? nullable = null;
        bool allowUnsafe = false;
        List<string> defines = [];
        List<string> noWarn = [];
        List<string> compile = [];
        List<string> references = [];
        List<string> projectReferences = [];
        List<string> analyzers = [];
        List<string> additionalFiles = [];

        foreach (XElement group in document.Root!.Elements().Where(e => e.Name.LocalName == "PropertyGroup"))
        {
            string? condition = (string?)group.Attribute("Condition");
            if (condition is not null && condition.Contains("Release", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (XElement property in group.Elements())
            {
                string value = property.Value.Trim();
                switch (property.Name.LocalName)
                {
                    case "AssemblyName":
                        assemblyName = value;
                        break;
                    case "LangVersion":
                        langVersion = value;
                        break;
                    case "Nullable":
                        nullable = value;
                        break;
                    case "AllowUnsafeBlocks":
                        allowUnsafe = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "DefineConstants":
                        defines.AddRange(SplitList(value));
                        break;
                    case "NoWarn":
                        noWarn.AddRange(SplitList(value).Select(NormalizeDiagnosticId));
                        break;
                }
            }
        }

        foreach (XElement item in document.Root.Elements().Where(e => e.Name.LocalName == "ItemGroup").Elements())
        {
            string? include = (string?)item.Attribute("Include");
            if (string.IsNullOrWhiteSpace(include))
            {
                continue;
            }

            switch (item.Name.LocalName)
            {
                case "Compile":
                    compile.Add(ResolvePath(directory, include));
                    break;
                case "Reference":
                    string? hintPath = item.Elements().FirstOrDefault(e => e.Name.LocalName == "HintPath")?.Value.Trim();
                    if (!string.IsNullOrEmpty(hintPath))
                    {
                        references.Add(ResolvePath(directory, hintPath));
                    }
                    else if (include.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        references.Add(ResolvePath(directory, include));
                    }

                    break;
                case "ProjectReference":
                    projectReferences.Add(System.IO.Path.GetFileNameWithoutExtension(include.Replace('\\', '/')));
                    break;
                case "Analyzer":
                    analyzers.Add(ResolvePath(directory, include));
                    break;
                case "AdditionalFiles":
                    additionalFiles.Add(ResolvePath(directory, include));
                    break;
            }
        }

        return new CsprojFile(
            name,
            path,
            string.IsNullOrEmpty(assemblyName) ? name : assemblyName,
            langVersion,
            nullable,
            allowUnsafe,
            [.. defines.Distinct(StringComparer.Ordinal)],
            [.. noWarn.Distinct(StringComparer.OrdinalIgnoreCase)],
            [.. compile.Distinct(PathComparer.Instance)],
            [.. references.Distinct(PathComparer.Instance)],
            [.. projectReferences.Distinct(StringComparer.OrdinalIgnoreCase)],
            [.. analyzers.Distinct(PathComparer.Instance)],
            [.. additionalFiles.Distinct(PathComparer.Instance)]);
    }

    /// <summary>Reads a project file, returning <c>null</c> and the reason when it cannot be read.</summary>
    public static CsprojFile? TryRead(string path, out string? error)
    {
        try
        {
            error = null;
            return Read(path);
        }
        catch (Exception exception) when (exception is IOException or XmlException or UnauthorizedAccessException)
        {
            error = exception.Message;
            return null;
        }
    }

    /// <summary>Turns <c>0169</c> or <c>169</c> into <c>CS0169</c>; other ids are kept.</summary>
    public static string NormalizeDiagnosticId(string id)
    {
        string trimmed = id.Trim();
        return trimmed.Length > 0 && trimmed.All(char.IsAsciiDigit) ? "CS" + trimmed.PadLeft(4, '0') : trimmed;
    }

    private static IEnumerable<string> SplitList(string value) =>
        value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string ResolvePath(string directory, string path) =>
        PathUtilities.Normalize(System.IO.Path.Combine(directory, path.Replace('\\', '/')));
}

/// <summary>Reads the project list of a Visual Studio solution file that Unity writes.</summary>
internal static partial class SolutionReader
{
    /// <summary>Returns the <c>.csproj</c> files the solution lists, in order, as absolute paths.</summary>
    public static ImmutableArray<string> ReadProjectPaths(string solutionPath)
    {
        string directory = Path.GetDirectoryName(solutionPath)!;
        List<string> result = [];
        foreach (string line in File.ReadLines(solutionPath))
        {
            Match match = ProjectLine().Match(line);
            if (match.Success)
            {
                string relative = match.Groups["path"].Value.Replace('\\', '/');
                if (relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(PathUtilities.Normalize(Path.Combine(directory, relative)));
                }
            }
        }

        return [.. result];
    }

    [GeneratedRegex("""^\s*Project\("\{[^}]*\}"\)\s*=\s*"(?<name>[^"]*)"\s*,\s*"(?<path>[^"]*)"\s*,""")]
    private static partial Regex ProjectLine();
}

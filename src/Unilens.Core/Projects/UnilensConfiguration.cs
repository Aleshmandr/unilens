using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace Unilens.Projects;

/// <summary>Settings from the optional <c>unilens.json</c> in the Unity project root. See docs/configuration.md.</summary>
public sealed record UnilensConfiguration
{
    /// <summary>The configuration file name, looked up in the project root.</summary>
    public const string FileName = "unilens.json";

    /// <summary>How packages are loaded.</summary>
    public PackageSettings Packages { get; init; } = new();

    /// <summary>Which analyzers are added to source projects.</summary>
    public AnalyzerSettings Analyzers { get; init; } = new();

    /// <summary>Daemon lifetime.</summary>
    public DaemonSettings Daemon { get; init; } = new();

    /// <summary>The Unity asset index.</summary>
    public AssetSettings Assets { get; init; } = new();

    /// <summary>The file the settings were read from, or <c>null</c> when defaults are used.</summary>
    public string? SourcePath { get; init; }

    /// <summary>Problems found while reading the file; the affected settings keep their defaults.</summary>
    public ImmutableArray<string> Warnings { get; init; } = [];

    /// <summary>The defaults, used when there is no <c>unilens.json</c>.</summary>
    public static UnilensConfiguration Default { get; } = new();

    /// <summary>Reads <c>unilens.json</c> from <paramref name="projectRoot"/>; never throws.</summary>
    public static UnilensConfiguration Load(string projectRoot)
    {
        string path = Path.Combine(projectRoot, FileName);
        if (!File.Exists(path))
        {
            return Default;
        }

        string json;
        try
        {
            json = SharedFiles.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Default with { SourcePath = path, Warnings = [$"{FileName}: cannot read: {exception.Message}"] };
        }

        return Parse(json, projectRoot) with { SourcePath = path };
    }

    /// <summary>Parses the JSON text of a configuration file; relative paths resolve against <paramref name="projectRoot"/>.</summary>
    public static UnilensConfiguration Parse(string json, string projectRoot)
    {
        List<string> warnings = [];
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (JsonException exception)
        {
            return Default with { Warnings = [$"{FileName}: invalid JSON: {exception.Message}"] };
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Default with { Warnings = [$"{FileName}: the root must be an object"] };
            }

            UnilensConfiguration result = Default;
            foreach (JsonProperty section in document.RootElement.EnumerateObject())
            {
                switch (section.Name)
                {
                    case "packages":
                        result = result with { Packages = ReadPackages(section.Value, warnings) };
                        break;
                    case "analyzers":
                        result = result with { Analyzers = ReadAnalyzers(section.Value, projectRoot, warnings) };
                        break;
                    case "daemon":
                        result = result with { Daemon = ReadDaemon(section.Value, warnings) };
                        break;
                    case "assets":
                        result = result with { Assets = ReadAssets(section.Value, warnings) };
                        break;
                    case "$schema":
                        break;
                    default:
                        warnings.Add($"{FileName}: unknown setting '{section.Name}'");
                        break;
                }
            }

            return result with { Warnings = [.. warnings] };
        }
    }

    private static PackageSettings ReadPackages(JsonElement element, List<string> warnings)
    {
        PackageSettings settings = new();
        foreach (JsonProperty property in Properties(element, "packages", warnings))
        {
            if (property.Name == "loadAsSource")
            {
                settings = settings with { LoadAsSource = ReadBool(property, "packages", settings.LoadAsSource, warnings) };
            }
            else
            {
                warnings.Add($"{FileName}: unknown setting 'packages.{property.Name}'");
            }
        }

        return settings;
    }

    private static AnalyzerSettings ReadAnalyzers(JsonElement element, string projectRoot, List<string> warnings)
    {
        AnalyzerSettings settings = new();
        foreach (JsonProperty property in Properties(element, "analyzers", warnings))
        {
            switch (property.Name)
            {
                case "paths":
                    if (property.Value.ValueKind != JsonValueKind.Array)
                    {
                        warnings.Add($"{FileName}: 'analyzers.paths' must be an array of paths");
                        break;
                    }

                    List<string> paths = [];
                    foreach (JsonElement item in property.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        {
                            string value = item.GetString()!.Replace('\\', '/');
                            paths.Add(Path.GetFullPath(Path.Combine(projectRoot, value)));
                        }
                        else
                        {
                            warnings.Add($"{FileName}: 'analyzers.paths' items must be strings");
                        }
                    }

                    settings = settings with { Paths = [.. paths] };
                    break;
                case "unity":
                    settings = settings with { Unity = ReadBool(property, "analyzers", settings.Unity, warnings) };
                    break;
                case "codeStyle":
                    settings = settings with { CodeStyle = ReadBool(property, "analyzers", settings.CodeStyle, warnings) };
                    break;
                default:
                    warnings.Add($"{FileName}: unknown setting 'analyzers.{property.Name}'");
                    break;
            }
        }

        return settings;
    }

    private static DaemonSettings ReadDaemon(JsonElement element, List<string> warnings)
    {
        DaemonSettings settings = new();
        foreach (JsonProperty property in Properties(element, "daemon", warnings))
        {
            if (property.Name == "idleTimeout")
            {
                TimeSpan? timeout = ReadDuration(property.Value);
                if (timeout is { } value && value > TimeSpan.Zero)
                {
                    settings = settings with { IdleTimeout = value };
                }
                else
                {
                    warnings.Add($"{FileName}: 'daemon.idleTimeout' must be minutes (a number) or a duration such as \"45m\", \"2h\" or \"01:30:00\"");
                }
            }
            else
            {
                warnings.Add($"{FileName}: unknown setting 'daemon.{property.Name}'");
            }
        }

        return settings;
    }

    private static AssetSettings ReadAssets(JsonElement element, List<string> warnings)
    {
        AssetSettings settings = new();
        foreach (JsonProperty property in Properties(element, "assets", warnings))
        {
            if (property.Name == "enabled")
            {
                settings = settings with { Enabled = ReadBool(property, "assets", settings.Enabled, warnings) };
            }
            else
            {
                warnings.Add($"{FileName}: unknown setting 'assets.{property.Name}'");
            }
        }

        return settings;
    }

    private static IEnumerable<JsonProperty> Properties(JsonElement element, string section, List<string> warnings)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            warnings.Add($"{FileName}: '{section}' must be an object");
            return [];
        }

        return element.EnumerateObject();
    }

    private static bool ReadBool(JsonProperty property, string section, bool fallback, List<string> warnings)
    {
        if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return property.Value.GetBoolean();
        }

        warnings.Add($"{FileName}: '{section}.{property.Name}' must be true or false");
        return fallback;
    }

    /// <summary>Reads minutes as a number, or a string: <c>90s</c>, <c>45m</c>, <c>2h</c>, <c>01:30:00</c>.</summary>
    internal static TimeSpan? ReadDuration(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double minutes))
        {
            return TimeSpan.FromMinutes(minutes);
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string text = value.GetString()!.Trim();
        if (text.Length > 1 && double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double amount))
        {
            switch (char.ToLowerInvariant(text[^1]))
            {
                case 's':
                    return TimeSpan.FromSeconds(amount);
                case 'm':
                    return TimeSpan.FromMinutes(amount);
                case 'h':
                    return TimeSpan.FromHours(amount);
            }
        }

        return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out TimeSpan span) ? span : null;
    }
}

/// <summary><c>packages</c> section.</summary>
/// <param name="LoadAsSource">Load every package from its sources instead of its compiled assembly. Default false.</param>
public sealed record PackageSettings(bool LoadAsSource = false);

/// <summary><c>analyzers</c> section.</summary>
/// <param name="Paths">Extra analyzer assemblies (absolute after loading) added to every source project.</param>
/// <param name="Unity">Add the bundled Microsoft.Unity.Analyzers. Default true.</param>
/// <param name="CodeStyle">Add the bundled C# code style analyzers (IDE rules). Default true.</param>
public sealed record AnalyzerSettings(ImmutableArray<string> Paths = default, bool Unity = true, bool CodeStyle = true)
{
    /// <summary>Extra analyzer assemblies; never default.</summary>
    public ImmutableArray<string> Paths { get; init; } = Paths.IsDefault ? [] : Paths;
}

/// <summary><c>daemon</c> section.</summary>
public sealed record DaemonSettings
{
    /// <summary>The default idle timeout: 30 minutes.</summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(30);

    /// <summary>How long a daemon stays alive without any connection.</summary>
    public TimeSpan IdleTimeout { get; init; } = DefaultIdleTimeout;
}

/// <summary><c>assets</c> section.</summary>
/// <param name="Enabled">Build the Unity asset index. Default true.</param>
public sealed record AssetSettings(bool Enabled = true);

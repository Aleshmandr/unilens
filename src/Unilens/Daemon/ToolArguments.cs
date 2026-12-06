using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Unilens.Daemon;

/// <summary>
/// Checks the arguments of a tool call against the tool's input schema before the call binds them. The SDK answers a
/// missing or mistyped argument only with "An error occurred invoking 'tool'", which does not say what to change; this
/// names the argument and lists the tool's parameters.
/// </summary>
internal static class ToolArguments
{
    /// <summary>Adds the check to the call-tool filters of <paramref name="options"/>.</summary>
    public static void Register(McpServerOptions options) =>
        options.Filters.Request.CallToolFilters.Add(next => async (context, cancellationToken) =>
        {
            if (context.MatchedPrimitive is McpServerTool tool
                && Check(tool.ProtocolTool, context.Params?.Arguments) is { } problem)
            {
                return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = problem }] };
            }

            return await next(context, cancellationToken).ConfigureAwait(false);
        });

    /// <summary>A message naming each missing or mistyped argument, or <c>null</c> when the arguments fit the schema.</summary>
    public static string? Check(Tool tool, IDictionary<string, JsonElement>? arguments)
    {
        JsonElement schema = tool.InputSchema;
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out JsonElement properties) || properties.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        List<string> problems = [];
        if (schema.TryGetProperty("required", out JsonElement required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement name in required.EnumerateArray())
            {
                if (name.GetString() is { } parameter && (arguments is null || !arguments.ContainsKey(parameter)))
                {
                    problems.Add($"missing required argument '{parameter}'");
                }
            }
        }

        List<string> unknown = [];
        foreach ((string name, JsonElement value) in arguments ?? new Dictionary<string, JsonElement>())
        {
            if (!properties.TryGetProperty(name, out JsonElement property))
            {
                unknown.Add(name);
            }
            else if (!Fits(value, property, out string? expected))
            {
                problems.Add($"argument '{name}' must be {expected}");
            }
        }

        if (problems.Count == 0)
        {
            return null;
        }

        StringBuilder message = new($"Invalid arguments for '{tool.Name}': {string.Join("; ", problems)}.");
        if (unknown.Count > 0)
        {
            message.Append($" Unknown argument{(unknown.Count == 1 ? string.Empty : "s")}: {string.Join(", ", unknown.Select(u => $"'{u}'"))}.");
        }

        message.Append(" Parameters: ").Append(string.Join(", ", DescribeParameters(properties, required))).Append('.');
        return message.ToString();
    }

    private static IEnumerable<string> DescribeParameters(JsonElement properties, JsonElement required)
    {
        HashSet<string> requiredNames = required.ValueKind == JsonValueKind.Array
            ? [.. required.EnumerateArray().Select(r => r.GetString()).OfType<string>()]
            : [];
        foreach (JsonProperty property in properties.EnumerateObject())
        {
            string type = string.Join(" or ", Types(property.Value).Where(t => t != "null"));
            string text = type.Length == 0 ? property.Name : $"{property.Name} ({type})";
            yield return requiredNames.Contains(property.Name) ? text + " required" : text;
        }
    }

    private static bool Fits(JsonElement value, JsonElement property, out string? expected)
    {
        string[] types = Types(property);
        expected = null;
        if (types.Length == 0 || types.Any(type => FitsType(value, type)))
        {
            return true;
        }

        expected = string.Join(" or ", types.Where(t => t != "null").Select(Describe));
        if (types.Contains("array") && property.TryGetProperty("items", out JsonElement items) && Types(items).Where(t => t != "null").ToArray() is [string itemType])
        {
            expected = $"an array of {itemType}s";
        }

        return false;
    }

    private static string[] Types(JsonElement property)
    {
        if (!property.TryGetProperty("type", out JsonElement type))
        {
            return [];
        }

        return type.ValueKind switch
        {
            JsonValueKind.String => [type.GetString()!],
            JsonValueKind.Array => [.. type.EnumerateArray().Select(t => t.GetString()).OfType<string>()],
            _ => [],
        };
    }

    private static bool FitsType(JsonElement value, string type) => type switch
    {
        "string" => value.ValueKind == JsonValueKind.String,
        // The SDK reads numbers from strings too ("50"), so a numeric string fits.
        "integer" => value.ValueKind == JsonValueKind.Number ? value.TryGetInt64(out _) : value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), CultureInfo.InvariantCulture, out _),
        "number" => value.ValueKind == JsonValueKind.Number || (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), CultureInfo.InvariantCulture, out _)),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "array" => value.ValueKind == JsonValueKind.Array,
        "object" => value.ValueKind == JsonValueKind.Object,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => true,
    };

    private static string Describe(string type) => type switch
    {
        "string" => "a string",
        "integer" => "an integer",
        "number" => "a number",
        "boolean" => "true or false",
        "array" => "an array",
        "object" => "an object",
        _ => type,
    };
}

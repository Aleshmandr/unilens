using System.Text.Json;

namespace Unilens.Commands;

/// <summary>Extracts the C# files left on disk by a single successful Codex apply_patch operation.</summary>
internal static class CodexPatch
{
    public static IReadOnlyCollection<string> EditedFiles(JsonElement message)
    {
        if (Field(message, "hook_event_name") != "PostToolUse" || Field(message, "tool_name") != "apply_patch"
            || string.IsNullOrWhiteSpace(Field(message, "cwd"))
            || !message.TryGetProperty("tool_input", out JsonElement input)
            || Field(input, "command") is not { } patch)
        {
            return [];
        }

        const string exit = "Exit code: ";
        if (Field(message, "tool_response") is { } response && response.StartsWith(exit, StringComparison.Ordinal)
            && !response.AsSpan(exit.Length).StartsWith("0", StringComparison.Ordinal))
        {
            return [];
        }

        // Patch bodies prefix each line with a space, '+' or '-'. Only headers begin in column one.
        const string add = "*** Add File: ";
        const string update = "*** Update File: ";
        const string delete = "*** Delete File: ";
        const string move = "*** Move to: ";
        using StringReader reader = new(patch.Trim());
        if (reader.ReadLine() != "*** Begin Patch")
        {
            return [];
        }

        HashSet<string> files = new(StringComparer.FromComparison(PathUtilities.Comparison));
        string? source = null;
        while (reader.ReadLine() is { } line)
        {
            if (line == "*** End Patch")
            {
                return reader.Peek() == -1 ? files : [];
            }

            string? path = null;
            if (source is not null && line.StartsWith(move, StringComparison.Ordinal))
            {
                files.Remove(source);
                path = line[move.Length..];
            }
            else if (line.StartsWith(add, StringComparison.Ordinal))
            {
                path = line[add.Length..];
            }
            else if (line.StartsWith(delete, StringComparison.Ordinal))
            {
                files.Remove(line[delete.Length..]);
            }

            // A move header can only follow an update. The source can be a non-C# file.
            source = line.StartsWith(update, StringComparison.Ordinal) ? line[update.Length..] : null;
            path ??= source;
            if (path is not null && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                files.Add(path);
            }
        }

        return [];
    }

    private static string? Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

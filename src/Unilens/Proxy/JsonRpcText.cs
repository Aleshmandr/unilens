using System.Globalization;
using System.Text.Json;

namespace Unilens.Proxy;

/// <summary>
/// Reading the client's and the server's JSON-RPC messages without trusting their text: valid JSON may still hold a string
/// that is not valid UTF-16 (a lone surrogate escaped as <c>\ud800</c>), which <see cref="JsonElement.GetString"/> refuses.
/// </summary>
internal static class JsonRpcText
{
    /// <summary>The string <paramref name="element"/> holds; <c>null</c> for another kind of value or text that is not valid UTF-16.</summary>
    public static string? StringOf(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        try
        {
            return element.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// A request id as JSON that compares by value: a server writes an id back in its own spelling (the MCP SDK answers
    /// <c>"a+b"</c> as <c>"a\u002Bb"</c>, and <c>-0</c> as <c>0</c>), so the raw text of a request and of its answer may
    /// differ.
    /// </summary>
    public static string IdOf(JsonElement id)
    {
        if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out long number))
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        try
        {
            return JsonSerializer.Serialize(id);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return id.GetRawText();
        }
    }
}

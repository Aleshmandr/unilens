using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Unilens.Proxy;

/// <summary>What the proxy does about the session's folder for one <c>tools/call</c>.</summary>
internal enum RootsUse
{
    /// <summary>Nothing: the client does not tell its roots this way, or the call is a retry the proxy did not ask for.</summary>
    None,

    /// <summary>Answer the call with an input request for the client's roots; the client then sends the call again.</summary>
    Ask,

    /// <summary>The call is sent again with the client's roots: read them, and forward the call without them.</summary>
    Answer,
}

/// <summary>
/// The session's folder from the client's MCP roots. Claude Code moves a session to another folder (<c>/cd</c>, a git
/// worktree it enters) without restarting its MCP servers, and on MCP 2026-07-28 it neither answers a server's
/// <c>roots/list</c> request nor says that its roots changed. It gives them inside a request instead (multi round-trip
/// requests, SEP-2322): a <c>tools/call</c> answered with <c>resultType: "input_required"</c> and an input request for
/// <c>roots/list</c> is sent again, with a new id, carrying the roots in <c>inputResponses</c> and the server's
/// <c>requestState</c>. Its first root is the session's primary folder, followed by the folders added with
/// <c>/add-dir</c>.
/// </summary>
internal static class SessionRoots
{
    /// <summary>The <c>requestState</c> of the proxy's input request, which marks the retry as its own.</summary>
    public const string RequestState = "unilens-session-folder";

    private const string InputKey = "roots";
    private const string FirstRevision = "2026-07-28";
    private const string MetaPrefix = "io.modelcontextprotocol/";

    // Results keep non-ASCII text as it came; escaping it would only make the line longer.
    private static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// What to do about the session's folder for a <c>tools/call</c> with these <paramref name="parameters"/>. Only Claude
    /// Code is asked: the order of the roots, primary folder first, is what Claude Code sends, not a rule of the protocol.
    /// </summary>
    public static RootsUse Classify(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("_meta", out JsonElement meta)
            || meta.ValueKind != JsonValueKind.Object
            || !(meta.TryGetProperty(MetaPrefix + "protocolVersion", out JsonElement version)
                && JsonRpcText.StringOf(version) is { } revision
                && string.CompareOrdinal(revision, FirstRevision) >= 0)
            || !(meta.TryGetProperty(MetaPrefix + "clientInfo", out JsonElement client)
                && client.ValueKind == JsonValueKind.Object
                && client.TryGetProperty("name", out JsonElement name)
                && JsonRpcText.StringOf(name) == "claude-code")
            || !(meta.TryGetProperty(MetaPrefix + "clientCapabilities", out JsonElement capabilities)
                && capabilities.ValueKind == JsonValueKind.Object
                && capabilities.TryGetProperty("roots", out JsonElement roots)
                && roots.ValueKind == JsonValueKind.Object))
        {
            return RootsUse.None;
        }

        if (!parameters.TryGetProperty("requestState", out JsonElement state))
        {
            return RootsUse.Ask;
        }

        // A retry of an input request of the daemon's own goes to the daemon as it is.
        return JsonRpcText.StringOf(state) == RequestState ? RootsUse.Answer : RootsUse.None;
    }

    /// <summary>The answer to the <c>tools/call</c> with <paramref name="id"/> that asks the client for its roots.</summary>
    public static string InputRequired(string id) =>
        "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"inputRequests\":{\"" + InputKey + "\":{\"method\":\"roots/list\",\"params\":{}}}," +
        "\"requestState\":\"" + RequestState + "\",\"resultType\":\"input_required\"}}";

    /// <summary>
    /// The retried <c>tools/call</c> without the proxy's <c>requestState</c> and roots, and the URI of the first root, or
    /// <c>null</c> when the client sent none. <c>null</c> for a call that cannot be rewritten: valid JSON can still hold
    /// a name twice or text that is not valid UTF-16 (a lone surrogate escaped as <c>\ud83d</c>).
    /// </summary>
    public static string? TakeAnswer(string line, out string? firstRootUri)
    {
        firstRootUri = null;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject request || request["params"] is not JsonObject parameters)
            {
                return null;
            }

            parameters.Remove("requestState");
            if (parameters["inputResponses"] is JsonObject responses)
            {
                if (responses[InputKey] is JsonObject answer
                    && answer["roots"] is JsonArray roots
                    && roots.Count > 0
                    && roots[0] is JsonObject first
                    && first["uri"] is JsonValue uri
                    && uri.TryGetValue(out string? text))
                {
                    firstRootUri = text;
                }

                responses.Remove(InputKey);
                if (responses.Count == 0)
                {
                    parameters.Remove("inputResponses");
                }
            }

            return request.ToJsonString(WriteOptions);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            firstRootUri = null;
            return null;
        }
    }

    /// <summary>
    /// The existing local folder a root's <c>file:</c> URI names, normalized; <c>null</c> for anything else. Parsed by hand:
    /// <see cref="Uri"/> reads <c>file://localhost/</c> as a network share and ends a path at an unencoded <c>#</c>.
    /// </summary>
    public static string? ToFolder(string? uri)
    {
        string? path = ToLocalPath(uri);
        if (path is null)
        {
            return null;
        }

        try
        {
            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return Directory.Exists(folder) ? folder : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The local path of a <c>file:</c> URI, not checked against the file system; <c>null</c> for other URIs.</summary>
    internal static string? ToLocalPath(string? uri)
    {
        const string Scheme = "file://";
        if (uri is null || !uri.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string rest = uri[Scheme.Length..];
        if (rest.StartsWith("localhost/", StringComparison.OrdinalIgnoreCase))
        {
            rest = rest["localhost".Length..];
        }

        string path;
        if (rest.StartsWith('/'))
        {
            path = Uri.UnescapeDataString(rest);
        }
        else if (OperatingSystem.IsWindows() && rest.Length > 0)
        {
            // file://server/share/folder names a network share.
            path = "//" + Uri.UnescapeDataString(rest);
        }
        else
        {
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            // file:///C:/Users/... names C:\Users\...
            if (path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':')
            {
                path = path[1..];
            }

            path = path.Replace('/', '\\');
        }

        return Path.IsPathFullyQualified(path) ? path : null;
    }
}

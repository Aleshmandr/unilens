using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Unilens.Launcher;

internal sealed partial class Launcher
{
    private static readonly string[] ProtocolVersions = ["\"2024-11-05\"", "\"2025-03-26\"", "\"2025-06-18\"", "\"2025-11-25\""];

    /// <summary>The stand-in's instructions, for the state at the time of `initialize`.</summary>
    private string Instructions()
    {
        string kind = "other";
        if (_releaseLive && !DownloadsOff)
        {
            ReleaseState();
            kind = _state switch
            {
                "installed" or "downloading" => "downloading",
                "failed" => "failed",
                _ => kind,
            };
        }

        return kind switch
        {
            "downloading" => $"Unilens, C# code intelligence for Unity projects, is downloading its build (version {_version} for {PlatformLabel()}, about 40 MB) and has no code tools in this session yet; for C# use grep and Read meanwhile. Before C# work in a Unity project, call its workspace_status tool once, and again only when the user asks; when it says the download has finished, tell the user once to run /mcp and reconnect plugin:unilens:unilens, or to start a new session.",
            "failed" => $"Unilens, C# code intelligence for Unity projects, is not available in this session: its build (version {_version} for {PlatformLabel()}) could not be installed: {_failureReason}. For C# use grep and Read. If the user works on C# in a Unity project, tell them once. {FailureAdvice()}",
            // Downloads turned off are the user's choice, not news to them.
            _ when _releaseLive && DownloadsOff => $"Unilens, C# code intelligence for Unity projects, is not available in this session: {_problem}. For C# in a Unity project use grep and Read.",
            _ => $"Unilens, C# code intelligence for Unity projects, is not available in this session: {_problem}. This matters only for C# in a Unity project: use grep and Read there, and tell the user once.",
        };
    }

    /// <summary>The stand-in's workspace_status text, computed when it is called.</summary>
    private string StatusText()
    {
        if (_releaseLive)
        {
            ReleaseState();
            switch (_state)
            {
                case "installed":
                    return $"Unilens {_version} has been downloaded. Tell the user once to run /mcp and reconnect plugin:unilens:unilens, or start a new session; its tools then appear.";
                case "downloading":
                    return $"Unilens {_version} is still downloading ({_stateMb} MB of about 40 MB).";
                case "failed" when !DownloadsOff:
                    return $"Unilens {_version} could not be installed {AgeText()} ago: {_failureReason}. {FailureAdvice()}";
            }
        }

        return $"Unilens is not available in this session: {_problem}.";
    }

    /// <summary>
    /// A stand-in MCP server until the client closes standard input: `initialize` gets instructions that say why Unilens
    /// is not available, `tools/list` the workspace_status tool, `tools/call` the state at that moment, `ping` an empty
    /// result, any other request (server/discover too) an error, a batch one error, and notifications nothing. Claude
    /// Code skips a plugin's server in every project for 15 minutes after it once closed before answering. Messages
    /// are UTF-8 lines without a byte order mark, whatever the console's code page.
    /// </summary>
    private int ServeUnavailable()
    {
        ReleaseSetup();
        Stream input = Console.OpenStandardInput();
        Stream output = ConsoleText.OutputStream;
        foreach (string line in Lines(input))
        {
            string? answer = Answer(line);
            if (answer is null)
            {
                continue;
            }

            byte[] bytes = ConsoleText.Utf8.GetBytes(answer + "\n");
            try
            {
                output.Write(bytes, 0, bytes.Length);
                output.Flush();
            }
            catch (IOException)
            {
                break;
            }
        }

        return 0;
    }

    private string? Answer(string line)
    {
        if (line.TrimStart(' ', '\t', '\n', '\v', '\f', '\r').StartsWith("[", StringComparison.Ordinal))
        {
            return "{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32600,\"message\":\"Unilens does not answer batches\"}}";
        }

        // An id that is neither a string nor a number makes the request a notification, which gets no answer.
        string id = JsonText.Member("id", line);
        bool stringId = id.Length >= 2 && id[0] == '"' && id[id.Length - 1] == '"';
        bool numberId = ((id.Length > 0 && id[0] is >= '0' and <= '9') || (id.Length > 1 && id[0] == '-' && id[1] is >= '0' and <= '9'))
            && id.All(c => c is (>= '0' and <= '9') or '.' or 'e' or 'E' or '+' or '-');
        string method = JsonText.Member("method", line);
        if (!(stringId || numberId) || method.Length == 0)
        {
            return null;
        }

        switch (method)
        {
            case "\"initialize\"":
                string protocol = JsonText.Member("protocolVersion", JsonText.Member("params", line));
                if (!ProtocolVersions.Contains(protocol))
                {
                    protocol = "\"2025-06-18\"";
                }

                string version = JsonText.Escape(_version.Length > 0 ? _version : "0");
                return $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"protocolVersion\":{protocol},\"capabilities\":{{\"tools\":{{}}}},\"serverInfo\":{{\"name\":\"unilens\",\"version\":\"{version}\"}},\"instructions\":\"{JsonText.Escape(Instructions())}\"}}}}";
            case "\"tools/list\"":
                return $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"tools\":[{{\"name\":\"workspace_status\",\"description\":\"Says why Unilens has no tools in this session and whether its download has finished.\",\"inputSchema\":{{\"type\":\"object\",\"properties\":{{}}}},\"annotations\":{{\"readOnlyHint\":true}}}}]}}}}";
            case "\"tools/call\"":
                return $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":\"{JsonText.Escape(StatusText())}\"}}]}}}}";
            case "\"ping\"":
                return $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{}}}}";
            default:
                return $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{{\"code\":-32601,\"message\":\"Unilens is not available\"}}}}";
        }
    }

    /// <summary>The lines of a stream decoded as UTF-8, split at \n only, as `read` in sh; the last one may lack it.</summary>
    private static IEnumerable<string> Lines(Stream input)
    {
        byte[] buffer = new byte[65536];
        List<byte> line = [];
        while (true)
        {
            int read;
            try
            {
                read = input.Read(buffer, 0, buffer.Length);
            }
            catch (IOException)
            {
                read = 0;
            }

            if (read <= 0)
            {
                break;
            }

            for (int i = 0; i < read; i++)
            {
                if (buffer[i] == (byte)'\n')
                {
                    yield return ConsoleText.Utf8.GetString(line.ToArray());
                    line.Clear();
                }
                else
                {
                    line.Add(buffer[i]);
                }
            }
        }

        if (line.Count > 0)
        {
            yield return ConsoleText.Utf8.GetString(line.ToArray());
        }
    }
}

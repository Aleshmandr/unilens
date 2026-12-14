using System.CommandLine;
using Unilens.Commands;
using Unilens.Daemon;

namespace Unilens;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        ConsoleOutput.UseUtf8WhenRedirected();
        RootCommand root = new("Unilens: Roslyn code intelligence for Unity projects, served over MCP.");

        Command mcp = new("mcp", "Serve MCP over stdio for the Unity project that contains the current folder (what MCP clients start).");
        mcp.SetAction((_, cancellationToken) => McpCommand.RunAsync(cancellationToken));
        root.Subcommands.Add(mcp);

        Option<string> projectOption = new("--project") { Description = "The Unity project root.", Required = true };
        Command daemon = new("daemon", "Run the per-project daemon (started automatically by the other commands).");
        daemon.Options.Add(projectOption);
        daemon.SetAction((parseResult, cancellationToken) => DaemonCommand.RunAsync(parseResult.GetRequiredValue(projectOption), cancellationToken));
        root.Subcommands.Add(daemon);

        Option<string> starterProjectOption = new("--project") { Description = "The Unity project root.", Required = true };
        Command startDaemon = new(DaemonClient.StarterCommand, "Windows: start the daemon detached and exit (what clients run).") { Hidden = true };
        startDaemon.Options.Add(starterProjectOption);
        startDaemon.SetAction((parseResult, cancellationToken) => StartDaemonCommand.RunAsync(parseResult.GetRequiredValue(starterProjectOption), cancellationToken));
        root.Subcommands.Add(startDaemon);

        Command hook = new("hook", "Hooks for coding agents.");
        Command postToolUse = new("claude-post-tool-use", "Claude Code PostToolUse hook: reports diagnostics of an edited C# file.");
        postToolUse.SetAction((_, cancellationToken) => HookCommand.RunAsync(codex: false, cancellationToken));
        hook.Subcommands.Add(postToolUse);
        Command codexPostToolUse = new("codex-post-tool-use", "Codex PostToolUse hook: reports C# diagnostics after apply_patch.");
        codexPostToolUse.SetAction((_, cancellationToken) => HookCommand.RunAsync(codex: true, cancellationToken));
        hook.Subcommands.Add(codexPostToolUse);
        root.Subcommands.Add(hook);

        Argument<string> toolArgument = new("tool") { Description = "The MCP tool name, for example workspace_status." };
        Argument<string?> argumentsArgument = new("arguments")
        {
            Description = "The tool arguments as a JSON object.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        Option<string?> callProjectOption = new("--project") { Description = "The Unity project root (default: found from the current folder)." };
        Option<int> timeoutOption = new("--timeout") { Description = "Seconds to wait for the result.", DefaultValueFactory = _ => 600 };
        Command call = new("call", "Debugging aid: call one MCP tool of the project's daemon (starting it if needed) and print the text result.");
        call.Arguments.Add(toolArgument);
        call.Arguments.Add(argumentsArgument);
        call.Options.Add(callProjectOption);
        call.Options.Add(timeoutOption);
        call.SetAction((parseResult, cancellationToken) => CallCommand.RunAsync(
            parseResult.GetRequiredValue(toolArgument),
            parseResult.GetValue(argumentsArgument),
            parseResult.GetValue(callProjectOption),
            TimeSpan.FromSeconds(parseResult.GetValue(timeoutOption)),
            cancellationToken));
        root.Subcommands.Add(call);

        Command status = new("status", "List running daemons and their projects.");
        status.SetAction((_, cancellationToken) => StatusCommand.RunAsync(cancellationToken));
        root.Subcommands.Add(status);

        Option<bool> allOption = new("--all") { Description = "Stop every daemon." };
        Option<string?> stopProjectOption = new("--project") { Description = "The Unity project root (default: found from the current folder)." };
        Command stop = new("stop", "Stop the daemon of the current project, or every daemon with --all.");
        stop.Options.Add(allOption);
        stop.Options.Add(stopProjectOption);
        stop.SetAction((parseResult, cancellationToken) => StopCommand.RunAsync(parseResult.GetValue(allOption), parseResult.GetValue(stopProjectOption), cancellationToken));
        root.Subcommands.Add(stop);

        Command version = new("version", "Print the version.");
        version.SetAction(_ =>
        {
            Console.WriteLine(BuildInfo.Version);
            return 0;
        });
        root.Subcommands.Add(version);

        return await root.Parse(args).InvokeAsync().ConfigureAwait(false);
    }
}

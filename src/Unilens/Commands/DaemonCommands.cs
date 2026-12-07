using System.Text.Json;
using Unilens.Daemon;
using Unilens.Instances;
using Unilens.Projects;

namespace Unilens.Commands;

/// <summary><c>unilens daemon --project &lt;root&gt;</c>.</summary>
internal static class DaemonCommand
{
    public static Task<int> RunAsync(string project, CancellationToken cancellationToken)
    {
        if (project.Length == 0)
        {
            Console.Error.WriteLine("unilens: --project is empty");
            return Task.FromResult(2);
        }

        string? root = ProjectRootLocator.Find(PathUtilities.ToFullPath(project, Environment.CurrentDirectory));
        if (root is null)
        {
            Console.Error.WriteLine($"unilens: {project} is not inside a Unity project (no Assets/ and ProjectSettings/ProjectVersion.txt)");
            return Task.FromResult(2);
        }

        return new DaemonServer(DaemonIdentity.Create(root), InstancePaths.Default).RunAsync(cancellationToken);
    }
}

/// <summary>
/// <c>unilens __start-daemon --project &lt;root&gt;</c>, hidden: on Windows, the short-lived starter that clients run
/// instead of the daemon (see <see cref="DaemonStarter"/>). Its exit code is all it says.
/// </summary>
internal static class StartDaemonCommand
{
    public static Task<int> RunAsync(string projectRoot, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine($"unilens: {DaemonClient.StarterCommand} is for Windows; run unilens daemon --project <root>");
            return Task.FromResult(2);
        }

        return DaemonStarter.RunAsync(projectRoot, cancellationToken);
    }
}

/// <summary><c>unilens status</c>.</summary>
internal static class StatusCommand
{
    public static async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        InstancePaths paths = InstancePaths.Default;
        if (paths.FindProblem() is { } problem)
        {
            Console.Error.WriteLine($"unilens: {problem}");
        }

        string[] files = Directory.Exists(paths.InstancesDirectory) ? Directory.GetFiles(paths.InstancesDirectory, "*.json") : [];
        if (files.Length == 0)
        {
            Console.WriteLine("No Unilens daemon is running.");
            return 0;
        }

        foreach (string file in files.Order(StringComparer.Ordinal))
        {
            InstanceInfo? instance = InstanceInfo.Read(file);
            if (instance is null)
            {
                continue;
            }

            DaemonClient client = new(new DaemonIdentity(instance.ProjectRoot, Path.GetFileNameWithoutExtension(file)), paths);
            JsonElement? reply = await client.SendControlAsync(ControlProtocol.Ping, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            string state = reply is { } value && value.TryGetProperty("state", out JsonElement stateElement)
                ? $"running ({stateElement.GetString()})"
                : !client.IsDaemonRunning() ? "stale" : instance.IsStopping ? "stopping" : "not answering";
            TimeSpan uptime = DateTimeOffset.UtcNow - instance.StartTime;
            Console.WriteLine($"{client.Identity.Id}  pid {instance.ProcessId}  v{instance.Version}  {state}  up {FormatDuration(uptime)}  {instance.ProjectRoot}");
        }

        return 0;
    }

    private static string FormatDuration(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours}h{span.Minutes:00}m" : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m" : $"{(int)span.TotalSeconds}s";
}

/// <summary><c>unilens stop [--all] [--project &lt;root&gt;]</c>.</summary>
internal static class StopCommand
{
    public static async Task<int> RunAsync(bool all, string? project, CancellationToken cancellationToken)
    {
        InstancePaths paths = InstancePaths.Default;
        List<DaemonClient> clients = [];
        if (all)
        {
            string[] files = Directory.Exists(paths.InstancesDirectory) ? Directory.GetFiles(paths.InstancesDirectory, "*.json") : [];
            foreach (string file in files)
            {
                if (InstanceInfo.Read(file) is { } instance)
                {
                    clients.Add(new DaemonClient(new DaemonIdentity(instance.ProjectRoot, Path.GetFileNameWithoutExtension(file)), paths));
                }
            }
        }
        else
        {
            string? root = CommandProject.Resolve(project, "use --project or --all");
            if (root is null)
            {
                return 2;
            }

            clients.Add(new DaemonClient(DaemonIdentity.Create(root), paths));
        }

        int failures = 0;
        foreach (DaemonClient client in clients)
        {
            InstanceInfo? instance = client.ReadInstance();
            if (instance is null)
            {
                Console.WriteLine($"No daemon runs for {client.Identity.ProjectRoot}.");
                continue;
            }

            if (!client.IsDaemonRunning())
            {
                client.DeleteStaleInstanceFile();
                Console.WriteLine($"No daemon runs for {client.Identity.ProjectRoot}; removed its stale instance file.");
                continue;
            }

            bool stopped = await client.StopAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            Console.WriteLine(stopped ? $"Stopped the daemon for {client.Identity.ProjectRoot}." : $"The daemon for {client.Identity.ProjectRoot} (pid {instance.ProcessId}) did not stop.");
            failures += stopped ? 0 : 1;
        }

        return failures == 0 ? 0 : 1;
    }
}

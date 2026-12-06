using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Unilens.Daemon;

/// <summary>
/// The MCP tools of the daemon: every method marked <see cref="McpServerToolAttribute"/> in a class marked
/// <see cref="McpServerToolTypeAttribute"/> in this assembly. Instance methods run on an instance created per call from
/// the request's service provider, so tool classes take their dependencies through the constructor.
/// </summary>
internal static class ToolCatalog
{
    public static IReadOnlyList<McpServerTool> Create(Assembly assembly)
    {
        List<McpServerTool> tools = [];
        foreach (Type type in assembly.GetTypes().Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null).OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (method.GetCustomAttribute<McpServerToolAttribute>() is null)
                {
                    continue;
                }

                Type toolType = type;
                McpServerTool tool = method.IsStatic
                    ? McpServerTool.Create(method, target: null, new McpServerToolCreateOptions())
                    : McpServerTool.Create(
                        method,
                        context => ActivatorUtilities.CreateInstance(context.Services!, toolType),
                        new McpServerToolCreateOptions());
                tools.Add(tool);
            }
        }

        return tools;
    }
}

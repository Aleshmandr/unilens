using Unilens.Workspace;

namespace Unilens.Tools;

/// <summary>
/// The common start of every tool: wait for the workspace load (up to <see cref="ProjectSession.DefaultLoadTimeout"/>)
/// and sync the files the tool is about to read. When the workspace is not ready, or has no C# loaded, the tool returns
/// <see cref="ReadySolution.NotReadyMessage"/> as its result.
/// </summary>
internal static class ToolSupport
{
    /// <summary>Waits for the load and returns the synchronized solution, or the reason there is none.</summary>
    /// <param name="session">The project session.</param>
    /// <param name="paths">Files the tool reads (absolute or relative); they are refreshed when changed on disk.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <param name="requireCode">
    /// Whether the tool needs C# code: then a workspace without source projects (no project files yet) answers with
    /// <see cref="ProjectSession.DescribeMissingCode"/> instead of finding nothing, which would read as "no such code".
    /// </param>
    public static async Task<ReadySolution> PrepareAsync(
        ProjectSession session,
        IEnumerable<string?>? paths,
        CancellationToken cancellationToken,
        bool requireCode = true)
    {
        ReadySolution ready = await session.GetReadySolutionAsync(paths?.OfType<string>(), cancellationToken).ConfigureAwait(false);
        return ready.IsReady && requireCode && session.DescribeMissingCode() is { } missing ? new ReadySolution(null, missing) : ready;
    }
}

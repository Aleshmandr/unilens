using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Unilens.Projects;
using Unilens.Unity;

namespace Unilens.Workspace;

public sealed partial class ProjectSession
{
    /// <summary>
    /// Writes the changes of <paramref name="newSolution"/> (a fork of a solution from this session) to disk and makes
    /// the workspace hold exactly what was written. Changed and added documents are written with the file's encoding and
    /// byte order mark, the line ending and final newline from <c>.editorconfig</c> (or the file's own); removed
    /// documents delete their files. <paramref name="fileOperations"/> move or delete files together with their
    /// <c>.meta</c>; a document whose file path changed in <paramref name="newSolution"/> is moved the same way.
    /// Writers are serialized. When the workspace changed after <paramref name="newSolution"/> was forked, or a file the
    /// change rewrites, moves or deletes changed on disk since the workspace read it, nothing is written and the result
    /// says to run the operation again. A file that cannot be written, moved or deleted is reported and left as it was,
    /// on disk and in the workspace. While the project files are borrowed from another git working tree, a change that
    /// would write, move or delete anything outside the project root (links resolved), or in another working tree of the
    /// repository nested in it, is refused as a whole.
    /// </summary>
    public async Task<ApplyChangesResult> ApplyChangesAsync(
        Solution newSolution,
        IReadOnlyList<FileOperation>? fileOperations,
        CancellationToken cancellationToken)
    {
        fileOperations ??= [];
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Solution current = _workspace.CurrentSolution;
            SolutionChanges changes = newSolution.GetChanges(current);
            if (changes.GetAddedProjects().Any() || changes.GetRemovedProjects().Any())
            {
                return ApplyChangesResult.Failed("Adding or removing projects is not supported; Unity owns the project files.");
            }

            List<FileMove> pathChanges = [];
            List<DocumentId> textChanged = [];
            List<string> removedPaths = [];
            List<string> replacedPaths = [];
            List<string> createdPaths = [];
            foreach (ProjectChanges projectChanges in changes.GetProjectChanges())
            {
                foreach (DocumentId id in projectChanges.GetChangedDocuments())
                {
                    Document oldDocument = projectChanges.OldProject.GetDocument(id)!;
                    Document newDocument = projectChanges.NewProject.GetDocument(id)!;
                    // Ordinal: a rename that changes only the case (Healthbar.cs to HealthBar.cs) is a move too.
                    if (oldDocument.FilePath is { } oldPath && newDocument.FilePath is { } newPath && !string.Equals(oldPath, newPath, StringComparison.Ordinal))
                    {
                        pathChanges.Add(new FileMove(oldPath, newPath));
                        replacedPaths.Add(oldPath);
                    }

                    SourceText oldText = await oldDocument.GetTextAsync(cancellationToken).ConfigureAwait(false);
                    SourceText newText = await newDocument.GetTextAsync(cancellationToken).ConfigureAwait(false);
                    if (!oldText.ContentEquals(newText))
                    {
                        textChanged.Add(id);
                        if (oldDocument.FilePath is { } changedPath)
                        {
                            replacedPaths.Add(changedPath);
                        }
                    }
                }

                foreach (DocumentId id in projectChanges.GetAddedDocuments())
                {
                    textChanged.Add(id);
                    if (projectChanges.NewProject.GetDocument(id)?.FilePath is { } addedPath)
                    {
                        createdPaths.Add(addedPath);
                    }
                }

                removedPaths.AddRange(projectChanges.GetRemovedDocuments()
                    .Select(id => projectChanges.OldProject.GetDocument(id)?.FilePath)
                    .OfType<string>());
            }

            replacedPaths.AddRange(removedPaths);
            replacedPaths.AddRange(fileOperations.OfType<MoveFileOperation>().Select(m => ToAbsolutePath(m.From)));
            replacedPaths.AddRange(fileOperations.OfType<DeleteFileOperation>().Select(d => ToAbsolutePath(d.Path)));
            IEnumerable<string> writtenPaths = textChanged
                .Select(id => newSolution.GetDocument(id)?.FilePath)
                .OfType<string>()
                .Concat(pathChanges.Select(m => m.To))
                .Concat(fileOperations.OfType<MoveFileOperation>().Select(m => ToAbsolutePath(m.To)));
            if (FindPathsOutsideRoot(replacedPaths.Concat(createdPaths).Concat(writtenPaths)) is { Count: > 0 } outside)
            {
                return ApplyChangesResult.Failed(
                    $"{string.Join(", ", outside.Take(5).Select(ToRelativePath))}{(outside.Count > 5 ? $" and {outside.Count - 5} more" : string.Empty)} " +
                    $"lie outside the project root {RootPath} or in another working tree of the repository inside it. While this git " +
                    $"worktree uses the project files of {BorrowedFrom}, Unilens writes only inside the worktree, so nothing was written.");
            }

            List<string> changedOnDisk = await FindChangedOnDiskAsync(current, replacedPaths, createdPaths, cancellationToken).ConfigureAwait(false);
            if (changedOnDisk.Count > 0)
            {
                foreach (string path in changedOnDisk)
                {
                    Watcher.MarkDirty(path);
                }

                return ApplyChangesResult.Failed(
                    $"{string.Join(", ", changedOnDisk.Select(ToRelativePath))} changed on disk while the change was being prepared, so nothing was written. Run the operation again.");
            }

            if (!ReferenceEquals(newSolution, current) && !_workspace.TryApplyChanges(newSolution))
            {
                return ApplyChangesResult.Failed(
                    "Files changed on disk while the change was being prepared, so nothing was written. Run the operation again.");
            }

            // The workspace holds the change now: write all of it, so a cancelled request (the daemon stopping) never leaves
            // the files half written.
            return await WriteChangesAsync(current, newSolution, fileOperations, pathChanges, textChanged, removedPaths, CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The paths of a change (and their <c>.meta</c> files) that lie outside the worktree while the project files are
    /// borrowed from another working tree: outside the project root, links resolved, or in another working tree of the
    /// repository nested in the root (a worktree made inside this one, which may be the donor). Their documents may come
    /// from the donor (a package in its <c>Library/</c>, a local package outside the repository), and a write there
    /// would change another checkout. Empty otherwise, since a project's own files may list local packages outside the
    /// root that the team edits.
    /// </summary>
    private List<string> FindPathsOutsideRoot(IEnumerable<string> paths)
    {
        if (_model?.Borrowed is null)
        {
            return [];
        }

        GitCheckout? own = GitWorktrees.FindCheckout(_resolvedRoot);
        return [.. paths
            .Distinct(PathComparer.Instance)
            .Where(path => !IsInsideWorktree(path, own) || !IsInsideWorktree(UnityMetaFiles.GetMetaPath(path), own))
            .Order(PathComparer.Instance)];
    }

    /// <summary>
    /// Whether a path, with every link along it resolved, lies inside the project root and in the root's own working tree
    /// (<paramref name="own"/>), not in another working tree of the same repository nested in the root. A submodule or a
    /// checkout of another repository inside the root belongs to the worktree.
    /// </summary>
    private bool IsInsideWorktree(string path, GitCheckout? own)
    {
        string resolved = PathUtilities.ResolveLinks(path);
        if (!PathUtilities.IsUnder(resolved, _resolvedRoot) || resolved.Length <= _resolvedRoot.Length)
        {
            return false;
        }

        // Both tops are found from paths with links resolved, so they compare as they are.
        return own is null
            || GitWorktrees.FindCheckout(resolved) is not { } checkout
            || !PathComparer.Instance.Equals(checkout.CommonDirectory, own.CommonDirectory)
            || PathComparer.Instance.Equals(checkout.Top, own.Top);
    }

    /// <summary>
    /// Waits until no write or sync holds the session, at most <paramref name="timeout"/>; false when one still does. The
    /// daemon calls it before it exits, so a write that has started is never cut off.
    /// </summary>
    public async Task<bool> WaitForWritesAsync(TimeSpan timeout)
    {
        if (!await _gate.WaitAsync(timeout).ConfigureAwait(false))
        {
            return false;
        }

        _gate.Release();
        return true;
    }

    /// <summary>
    /// The files a change would overwrite or remove that no longer hold what the workspace read from them (the watcher
    /// may not have reported the edit yet), and the files it would create that exist meanwhile. A file that was only
    /// touched (same content) does not count.
    /// </summary>
    private async Task<List<string>> FindChangedOnDiskAsync(
        Solution current,
        IEnumerable<string> replacedPaths,
        IEnumerable<string> createdPaths,
        CancellationToken cancellationToken)
    {
        List<string> changed = [];
        foreach (string path in replacedPaths.Distinct(PathComparer.Instance))
        {
            ImmutableArray<DocumentId> ids = current.GetDocumentIdsWithFilePath(path);
            TextDocument? document = ids.IsEmpty ? null : (TextDocument?)current.GetDocument(ids[0]) ?? current.GetAdditionalDocument(ids[0]);
            if (document is null)
            {
                // Not a document: the workspace never read it, so there is nothing it could be stale about.
                continue;
            }

            if (FileStamp.TryGet(path) is { } stamp && _documentStamps.TryGetValue(path, out FileStamp known) && known == stamp)
            {
                continue;
            }

            SourceText text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            if (TextFiles.TryRead(path) is not { } loaded || !loaded.Text.ContentEquals(text))
            {
                changed.Add(path);
            }
        }

        changed.AddRange(createdPaths
            .Distinct(PathComparer.Instance)
            .Where(path => current.GetDocumentIdsWithFilePath(path).IsEmpty && File.Exists(path)));
        return changed;
    }

    private async Task<ApplyChangesResult> WriteChangesAsync(
        Solution before,
        Solution newSolution,
        IReadOnlyList<FileOperation> fileOperations,
        List<FileMove> pathChanges,
        List<DocumentId> textChanged,
        List<string> removedPaths,
        CancellationToken cancellationToken)
    {
        List<string> errors = [];
        List<FileMove> moved = [];
        List<string> deleted = [];
        Dictionary<string, string> moveTargets = new(PathComparer.Instance);
        HashSet<FileMove> documentMoves = [.. pathChanges];
        List<FileMove> failedDocumentMoves = [];

        IEnumerable<FileMove> moves = fileOperations.OfType<MoveFileOperation>()
            .Select(m => new FileMove(ToAbsolutePath(m.From), ToAbsolutePath(m.To)))
            .Concat(pathChanges);
        foreach (FileMove move in moves)
        {
            if (moveTargets.ContainsKey(move.From))
            {
                continue;
            }

            if (MoveWithMeta(move, errors))
            {
                moved.Add(move);
                moveTargets[move.From] = move.To;
            }
            else if (documentMoves.Contains(move))
            {
                failedDocumentMoves.Add(move);
            }
        }

        // The new path of a document whose move failed is another file, or no file: never write its text there.
        HashSet<string> refusedTargets = new(failedDocumentMoves.Select(m => m.To), PathComparer.Instance);
        Dictionary<string, SourceText> written = new(PathComparer.Instance);
        List<string> failedWrites = [];
        foreach (DocumentId id in textChanged)
        {
            Document? document = newSolution.GetDocument(id);
            if (document?.FilePath is not { } documentPath || refusedTargets.Contains(documentPath))
            {
                continue;
            }

            string path = moveTargets.GetValueOrDefault(documentPath, documentPath);
            if (written.ContainsKey(path))
            {
                continue;
            }

            SourceText text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                TextFileFormat format = TextFiles.GetFormat(path, text.ToString(), GetEditorConfigOptions(path));
                string normalized = TextFiles.Normalize(text.ToString(), format);
                TextFiles.Write(path, normalized, format.Encoding);
                written[path] = SourceText.From(normalized, format.Encoding, text.ChecksumAlgorithm);
                if (FileStamp.TryGet(path) is { } stamp)
                {
                    _documentStamps[path] = stamp;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or EncoderFallbackException)
            {
                errors.Add($"{ToRelativePath(path)}: {exception.Message}");
                failedWrites.Add(path);
                Watcher.MarkDirty(path);
            }
        }

        IEnumerable<string> deletions = removedPaths
            .Where(path => newSolution.GetDocumentIdsWithFilePath(path).IsEmpty)
            .Concat(fileOperations.OfType<DeleteFileOperation>().Select(d => ToAbsolutePath(d.Path)))
            .Distinct(PathComparer.Instance);
        List<string> failedDeletes = [];
        foreach (string path in deletions)
        {
            int errorCount = errors.Count;
            if (DeleteWithMeta(path, errors))
            {
                deleted.Add(path);
            }
            else if (errors.Count > errorCount)
            {
                failedDeletes.Add(path);
            }
        }

        Solution solution = _workspace.CurrentSolution;
        foreach (FileMove move in moved)
        {
            solution = MoveDocuments(solution, move);
        }

        foreach ((string path, SourceText text) in written)
        {
            ImmutableArray<DocumentId> ids = solution.GetDocumentIdsWithFilePath(path);
            if (!ids.IsEmpty)
            {
                solution = solution.WithDocumentText(ids, text, PreservationMode.PreserveIdentity);
            }
        }

        foreach (string path in deleted)
        {
            ImmutableArray<DocumentId> ids = solution.GetDocumentIdsWithFilePath(path);
            if (!ids.IsEmpty)
            {
                solution = solution.RemoveDocuments(ids);
            }

            _documentStamps.Remove(path);
        }

        // What did not reach the disk is undone in the workspace too, so it keeps matching the files.
        foreach (FileMove move in failedDocumentMoves)
        {
            // The documents of the existing file at the target too: Roslyn treats documents with one path as linked
            // and gave them the moved document's text.
            foreach (DocumentId id in before.GetDocumentIdsWithFilePath(move.From).Concat(before.GetDocumentIdsWithFilePath(move.To)))
            {
                solution = await RestoreDocumentAsync(solution, before, id, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (string path in failedWrites)
        {
            solution = await ReadBackAsync(solution, before, path, cancellationToken).ConfigureAwait(false);
        }

        foreach (string path in failedDeletes)
        {
            foreach (DocumentId id in before.GetDocumentIdsWithFilePath(path).Where(id => !solution.ContainsDocument(id)))
            {
                solution = await RestoreDocumentAsync(solution, before, id, cancellationToken).ConfigureAwait(false);
            }
        }

        _workspace.SetSolution(solution);
        lock (_stateLock)
        {
            _workspaceVersion++;
        }

        foreach (string path in written.Keys)
        {
            _logger.LogInformation("Wrote {Path}", ToRelativePath(path));
        }

        return new ApplyChangesResult(errors.Count == 0, errors.Count == 0 ? null : string.Join("; ", errors), [.. written.Keys], [.. moved], [.. deleted], [.. errors]);
    }

    /// <summary>Puts a document back as <paramref name="before"/> had it: path, name, folders and text.</summary>
    private static async Task<Solution> RestoreDocumentAsync(Solution solution, Solution before, DocumentId id, CancellationToken cancellationToken)
    {
        if (before.GetDocument(id) is not { FilePath: { } path } old)
        {
            return solution.ContainsDocument(id) ? solution.RemoveDocument(id) : solution;
        }

        SourceText text = await old.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (!solution.ContainsDocument(id))
        {
            return solution.AddDocument(DocumentInfo.Create(
                id,
                old.Name,
                old.Folders,
                old.SourceCodeKind,
                TextLoader.From(TextAndVersion.Create(text, VersionStamp.Create(), path)),
                path));
        }

        return solution
            .WithDocumentFilePath(id, path)
            .WithDocumentName(id, old.Name)
            .WithDocumentFolders(id, old.Folders)
            .WithDocumentText(id, text, PreservationMode.PreserveIdentity);
    }

    /// <summary>
    /// After a failed write, makes the documents of <paramref name="path"/> hold what the file holds: its text when it
    /// can be read, nothing when it does not exist (a new file that could not be created), otherwise the text the
    /// workspace had before, with the stamp forgotten so the next sync reads the file.
    /// </summary>
    private async Task<Solution> ReadBackAsync(Solution solution, Solution before, string path, CancellationToken cancellationToken)
    {
        ImmutableArray<DocumentId> ids = solution.GetDocumentIdsWithFilePath(path);
        _documentStamps.Remove(path);
        if (TextFiles.TryRead(path) is { } loaded)
        {
            _documentStamps[path] = loaded.Stamp;
            return ids.IsEmpty ? solution : solution.WithDocumentText(ids, loaded.Text, PreservationMode.PreserveIdentity);
        }

        if (!File.Exists(path))
        {
            return ids.IsEmpty ? solution : solution.RemoveDocuments(ids);
        }

        foreach (DocumentId id in ids)
        {
            if (before.GetDocument(id) is { } old)
            {
                solution = solution.WithDocumentText(id, await old.GetTextAsync(cancellationToken).ConfigureAwait(false), PreservationMode.PreserveIdentity);
            }
        }

        return solution;
    }

    private bool MoveWithMeta(FileMove move, List<string> errors)
    {
        try
        {
            if (!File.Exists(move.From))
            {
                errors.Add($"{ToRelativePath(move.From)}: cannot move, the file does not exist");
                return false;
            }

            if (File.Exists(move.To) && !PathComparer.Instance.Equals(move.From, move.To))
            {
                errors.Add($"{ToRelativePath(move.To)}: cannot move {ToRelativePath(move.From)} there, the file exists");
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(move.To)!);
            MoveFile(move.From, move.To, overwrite: false);
            string fromMeta = UnityMetaFiles.GetMetaPath(move.From);
            if (File.Exists(fromMeta))
            {
                try
                {
                    MoveFile(fromMeta, UnityMetaFiles.GetMetaPath(move.To), overwrite: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // A script apart from its .meta gets a new GUID from Unity, which breaks every reference to it.
                    MoveFile(move.To, move.From, overwrite: false);
                    errors.Add($"{ToRelativePath(move.From)}: cannot move its .meta: {exception.Message}");
                    return false;
                }
            }

            if (_documentStamps.Remove(move.From) && FileStamp.TryGet(move.To) is { } stamp)
            {
                _documentStamps[move.To] = stamp;
            }

            _logger.LogInformation("Moved {From} to {To}", ToRelativePath(move.From), ToRelativePath(move.To));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{ToRelativePath(move.From)}: cannot move: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// Moves a file. A move that changes only the case of the name goes through a temporary name, so the name changes on
    /// a case-insensitive file system too, where the target already "exists" as the file itself.
    /// </summary>
    private static void MoveFile(string from, string to, bool overwrite)
    {
        if (!PathComparer.Instance.Equals(from, to))
        {
            File.Move(from, to, overwrite);
            return;
        }

        // A hidden name ending in '~': Unity and the workspace ignore it.
        string temporary = Path.Combine(Path.GetDirectoryName(to)!, $".{Path.GetFileName(to)}.{Guid.NewGuid():N}.unilens~");
        File.Move(from, temporary);
        try
        {
            File.Move(temporary, to);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            File.Move(temporary, from);
            throw;
        }
    }

    private bool DeleteWithMeta(string path, List<string> errors)
    {
        try
        {
            bool existed = File.Exists(path);
            if (existed)
            {
                File.Delete(path);
            }

            string meta = UnityMetaFiles.GetMetaPath(path);
            if (File.Exists(meta))
            {
                File.Delete(meta);
            }

            _logger.LogInformation("Deleted {Path}", ToRelativePath(path));
            return existed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{ToRelativePath(path)}: cannot delete: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// Points the documents of a moved file at the new path. A script that now falls under another assembly by Unity's
    /// rules moves to that project.
    /// </summary>
    private Solution MoveDocuments(Solution solution, FileMove move)
    {
        ImmutableArray<DocumentId> ids = solution.GetDocumentIdsWithFilePath(move.From);
        foreach (DocumentId id in ids)
        {
            solution = solution
                .WithDocumentFilePath(id, move.To)
                .WithDocumentName(id, Path.GetFileName(move.To))
                .WithDocumentFolders(id, GetFolders(move.To));
        }

        if (ids.Length != 1 || !move.To.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return solution;
        }

        string? assemblyName = _rules?.GetAssemblyName(move.To);
        ProjectSpec? target = assemblyName is null ? null : _model?.FindProjectByAssemblyName(assemblyName);
        ProjectSpec? source = GetProjectSpec(ids[0].ProjectId);
        if (target is null || source is null || target.Name == source.Name || !target.IsLoadedFromSources
            || !_projectIds.TryGetValue(target.Name, out ProjectId? targetId))
        {
            return solution;
        }

        Document document = solution.GetDocument(ids[0])!;
        SourceText? text = document.TryGetText(out SourceText? loaded) ? loaded : TextFiles.TryRead(move.To)?.Text;
        if (text is null)
        {
            return solution;
        }

        _logger.LogInformation("Moved {Path} from {Source} to {Target} by Unity's assembly rules", ToRelativePath(move.To), source.Name, target.Name);
        return solution.RemoveDocument(ids[0]).AddDocument(DocumentInfo.Create(
            DocumentId.CreateNewId(targetId, move.To),
            Path.GetFileName(move.To),
            GetFolders(move.To),
            SourceCodeKind.Regular,
            TextLoader.From(TextAndVersion.Create(text, VersionStamp.Create(), move.To)),
            move.To));
    }
}

---
name: unilens
description: Use Unilens for C# navigation, diagnostics, refactoring and serialized asset references in Unity projects, including Unity projects in a repository subfolder or Git worktree.
---

# Unilens in Codex

Use the tools of the `unilens` MCP server. They answer from Roslyn and Unity files on disk while the
Unity Editor is closed. If tools are deferred, search for `unilens` using the client's tool discovery.

## Confirm the project

Check `workspace_status` on first use and after changing folders. Tool paths are relative to its Unity root.
Verify that root against the intended checkout before a refactoring. Changing directory in a shell leaves
the server attached to the original workspace. If the root differs, avoid writes through this connection.
Use the file tools in the intended checkout or start a new local chat there.

If only `workspace_status` is available, check its explanation. For a first download that outlasted startup,
start a new chat once the download finishes. If Unity has yet to generate project files, inspect source
directly and report the gap. A missing C# model cannot establish that a symbol has no references.
Check for missing assemblies before interpreting a large number of compiler errors.

## Trace code and serialized data

- Start with `find_symbol` and a `query`. Use `file_outline` for a large file and `go_to_definition` for a usage.
- Pass `symbol` to `find_references`, `find_implementations`, `symbol_info` and `call_hierarchy`.
  For overloads use the returned documentation ID or pass `file`, a 1-based `line` and the identifier `name`.
- Before changing a serialized field, script class or public method, check `find_serialized_field_usages`
  or `find_asset_references`. The latter accepts a script, asset path, GUID or member name as `target`.
  Check the asset index state before relying on an empty result.
- For a requested rename or removal, preview `rename_symbol` or `safe_delete` with `preview: true`.
  Review Unity events, field migrations and script GUIDs. Apply only changes within scope and inspect
  the resulting diff. The server writes the files itself.

## Check edits

Edit C# files with `apply_patch`. When trusted, the plugin's PostToolUse hook reports diagnostics for
added, edited and moved C# files and affected dependents. Address the reported errors. A silent hook
can also mean a timeout, an untrusted hook or an unavailable daemon.

After shell edits and before finishing a C# change, call `get_diagnostics` with `files` containing the
changed C# paths still on disk and `includeDependents: true`. For deleted declarations or broad changes,
also check `scope: "solution"` and `minSeverity: "error"`. Report incomplete checks. Runtime behavior
still needs appropriate Unity tests.

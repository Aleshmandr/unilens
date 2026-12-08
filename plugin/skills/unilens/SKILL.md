---
name: unilens
description: Exact C# code intelligence for Unity projects (a folder with Assets/ and ProjectSettings/, or a repository with one in a subfolder) through the Unilens MCP tools. Use it whenever you read, navigate, edit, refactor, review or debug C# in a Unity project - to find declarations, references, implementations and callers, check compiler errors after an edit, rename or delete a type, member, serialized field or script safely, see which scenes, prefabs and assets use a script, method or field - and to look up code in another Unity project next to this one.
---

# Unilens in Unity projects

Unilens answers from the C# compiler (Roslyn) with the project loaded as Unity compiles it, so its answers are
exact where text search guesses: it tells a field from a local of the same name, follows overrides and
interface implementations, and knows which assembly compiles a file. It also reads Unity's scenes, prefabs and
`.meta` files. Its server instructions say when to use which tool; this skill adds how. The first call in a session
may wait a few seconds while the project loads; later calls take a fraction of a second.

## Loading the tools

A client that defers MCP tools shows them by name only, as `mcp__plugin_unilens_unilens__<tool>`. Load them all with
one tool search for `unilens` with `max_results` 30 (a search loads 5 by default), or the ones the task needs, for
example
`select:mcp__plugin_unilens_unilens__find_symbol,mcp__plugin_unilens_unilens__find_references,mcp__plugin_unilens_unilens__get_diagnostics`.

## Which tool

| Question | Tool |
|---|---|
| Where is `X` declared? I only know part of the name. | `find_symbol` (`GSys` finds `GameplaySystem`) |
| What does the code at this line refer to? | `go_to_definition` with `file` + `line` + `name` |
| Who uses `X`? Before changing or removing it. | `find_references` |
| What implements this interface or overrides this method? | `find_implementations` |
| Who calls this method, or what does it call? | `call_hierarchy` (`direction`: `incoming` or `outgoing`, `depth` up to 4) |
| Signature, docs, base types, serialized fields, script GUID of `X` | `symbol_info` |
| The members of a large file and their lines, before reading part of it | `file_outline` |
| Does it compile? | `get_diagnostics` (`file`, or `project`, or `scope: "solution"`) |
| Does code under `#if UNITY_IOS` or `#if !UNITY_EDITOR` compile? | `get_diagnostics` with the `defines` a clean answer names, such as `["UNITY_IOS"]` or `["!UNITY_EDITOR"]` |
| Rename a type, member, local or parameter | `rename_symbol` |
| Delete a type or member nobody uses | `safe_delete` |
| Remove unused usings, format | `organize_usings`, `format_document` |
| Which scenes, prefabs and assets use this script, asset or method? | `find_asset_references` |
| Which assets store a value of this serialized field? | `find_serialized_field_usages` |
| Results look wrong or a tool says the project is loading | `workspace_status` |

## Addressing a symbol

Every tool that takes a symbol accepts, in order of preference:

- a name: `EntityHealth`, `EntityHealth.SpendHealth`, or a namespace-qualified name;
- a name with parameter types for one overload: `TakeDamage(int, string)`, or as the tools print it,
  `TryGet(string id, out FlowTarget target)`;
- a documentation id: `M:Game.Player.TakeDamage(System.Int32)`;
- a place: `file` + `line` with the identifier `name` on that line (or a `column`).

When a name is ambiguous the tool lists the candidates with their ids: call it again with the id. Add `kind`
(`type`, `method`, `field`, `property`…) to narrow a name shared by a type and a member.

## After an edit

The plugin's hook reports compiler errors of an edited `.cs` file, and errors it causes in files that use what it
declares, as context right after Edit or Write; so does a note when it could not check every such file in time. Fix
reported errors before moving on. No message means the hook found no errors, but it is also silent when it could not
ask: the project was not loaded yet, no C# is loaded, or the check failed or ran out of time. Edits made through the
shell (`sed`, a heredoc, a script) do not run the hook at all, so edit `.cs` files with Edit or Write. So before you finish a change, call `get_diagnostics` with the changed files and
`includeDependents: true`.

## Refactoring

- Rename with `rename_symbol`, not by hand: it updates every reference, renames a script's file with its
  `.meta` (the GUID stays, so scenes keep the script), and adds `[FormerlySerializedAs]` to serialized fields.
- For a rename that touches many files, or of a type, a public member or a serialized field, run it with
  `preview: true` first, read the edits and warnings (Unity messages, UnityEvent calls in assets, string
  literals), then run it without `preview`.
- `safe_delete` refuses while code or assets still use the symbol and lists what uses it. Remove those uses
  first. `force: true` deletes despite field data in assets, UnityEvent calls, Unity messages and entry points
  (`[MenuItem]`, `[RuntimeInitializeOnLoadMethod]`…), enum renumbering and mentions in inactive `#if` branches, but
  never deletes a script that scenes, prefabs or assets use.
- Unilens writes files itself and keeps their encoding and line endings. Do not repeat its edits by hand.

## The session's folder is not one Unity project

Unilens serves the Unity project that contains the session's folder, or the only one in its subfolders two levels
down, and in Claude Code 2.1.292 or later follows the session: after `/cd` or entering a git worktree, the next tool
call is answered by the Unity project of the new folder, and its result starts with a note that names that project. A
folder in no single project keeps the project served before. When `workspace_status` says that no project was found,
or lists several projects below the folder, the other tools are not available until the session moves into a project
(call `workspace_status` after the move); until then use `unilens call` from the shell with `--project`, as below. C#
files outside the served project, such as tools in other folders of the repository, are not loaded: use grep and Read
for them.

When a tool answers `Unilens has no C# loaded`, the project has no `.sln` or `.csproj` files yet (a fresh clone, or a
git worktree when no other working tree of the repository has them either): use grep and Read for C# until Unity
writes them; Unilens then loads them by itself. A git worktree Unity has not opened borrows the project files of the
main checkout (or another worktree), mapped to the worktree, so every tool works there; the refactoring tools write
only inside the worktree, and the scripts of an assembly only the worktree's branch has are not loaded until Unity
opens the project there (`workspace_status` counts them).

## Another Unity project

To look up code in another Unity project, such as a reference project next to this one, run the tool from the shell:

```bash
unilens call find_symbol '{"query": "PlayerController"}' --project ../OtherGame
unilens call file_outline '{"file": "Assets/Scripts/Player.cs"}' --project ../OtherGame
```

On Windows, run these with the Bash tool (Git Bash), not PowerShell: Git Bash passes the JSON argument whole and the
plugin's `unilens` hands over to `unilens.exe`, while Windows PowerShell drops the quotes inside the JSON.

`unilens` is on the shell's `PATH` while the plugin is enabled; if it is not found, run
`sh "${CLAUDE_PLUGIN_ROOT}/bin/unilens"` in its place. It prints the tool's text and exits with 1 when the tool
reports an error. The first call starts a daemon for that project, which loads it (seconds, and about 1 GB of memory
for a large project) and stops 30 minutes after the last call. Use the read-only tools there; run a refactoring in
another project only with `"preview": true`, unless the user asked for that change.
`sh "${CLAUDE_PLUGIN_ROOT}/bin/unilens" launcher` shows which build runs and whether a download is pending; a plain
`unilens launcher` fails when the user's own `unilens` comes first on `PATH`.

# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/).

## [Unreleased]

## [0.2.0] - 2026-12-15

### Added

- Codex plugin for local chats in the app and CLI. It downloads the same verified platform build as Claude Code,
  includes a Unity skill and reports C# diagnostics after `apply_patch` edits once the hook is trusted. The
  macOS/Linux and native Windows entries use system launchers. No JavaScript runtime or .NET install is needed.

### Security

- Updated the server's System.Text.Json dependency to 11.0.1 (GHSA-jhxf-6qff-p2jg and GHSA-mr7c-36pq-2g89).

## [0.1.1] - 2026-12-08

### Added

- `unilens mcp` follows a Claude Code session into another folder (`/cd`, a git worktree it enters): the next tool
  call is answered by the Unity project there, whose daemon is started when needed, and its result carries that
  project's instructions. A session that starts outside a Unity project gets the tools once it moves into one, and a
  daemon that could not be started when the session began is tried again at later tool calls. This needs Claude Code
  2.1.292 or later (MCP 2026-07-28), which gives its folders only in answer to a request inside a tool call, so each
  of its tool calls takes one more round trip of a few milliseconds. Older versions and other clients keep the
  project found at the start.

## [0.1.0] - 2026-12-08

### Fixed

- A relative `UNILENS_HOME` names the same folder for a daemon as for the command that started it. The daemon ran in
  the project folder and took the path from there, so it kept its state in a folder inside the project, and a client
  started from another folder (`unilens call --project`, a session opened above the project) never reached it. The
  daemon now runs in its state folder and gets that folder as an absolute `UNILENS_HOME`.
- A daemon stops in a fraction of a second again while Claude Code sessions are connected. Claude Code from 2.1.292
  holds an MCP `subscriptions/listen` request open for the whole session, and the daemon waited for it as for a tool
  call still running, so every `unilens stop`, upgrade and install took 10 seconds more for each daemon in use.
- A client that arrives while a daemon stops (a reconnecting proxy, the hook, `unilens call`, a second `unilens stop`)
  no longer takes it for an orphan and signals it: closing its socket removed the socket file while the daemon still
  finished its requests. The daemon now marks its instance file as stopping first, and `unilens status` shows
  `stopping`.
- A daemon log that another program holds open no longer keeps the daemon from starting: the log grows on, with a
  warning. A lock file that cannot be opened, a socket path too long for the system and an unsafe socket folder are
  logged, and `unilens call`, `unilens status` and the server's fallback `workspace_status` name the problem.
- An empty `--project` (an unset variable in a script) is refused with a message and exit code 2 instead of failing
  with an exception.
- `Library/ScriptAssemblies/` is watched again after Unity deletes and creates it, and a folder's own change event no
  longer makes the folder be compared again.
- Assemblies and their XML documentation are read whole without blocking a writer, and an assembly read while Unity
  writes it no longer replaces the previous one.
- Previews of `format_document` and `organize_usings` on a file whose line endings are not the platform's, with no
  `end_of_line` in `.editorconfig`, no longer show the line before each re-indented line as changed.
- A `unilens.json` that cannot be read for lack of access rights gives a warning instead of stopping the daemon, and
  `go_to_definition` and `symbol_info` skip a package source file they cannot read (a package being updated) instead
  of failing.
- The hook reads its input as UTF-8 whatever the console's code page, so a path with non-ASCII letters arrives intact.
- `find_references` no longer depends on the daemon for uses through a framework member: Unity compiles runtime and
  editor assemblies against different framework assemblies (`netstandard.dll`, `mscorlib.dll` with a facade), and
  the uses in a project that does not depend on the symbol's own project were found only when Roslyn happened to walk
  a bridging project first. They are now searched for directly: a `Count` implementing `IReadOnlyCollection<T>.Count`
  in TanksClash had 2,086 or 2,097 references depending on the daemon, and has 2,097 in every one.
- Project ids are derived from the project names, so the order Roslyn walks projects in, and any answer that follows
  it, is the same in every daemon.
- The candidates of an ambiguous name and the "Did you mean" suggestions come in the same order however the files
  were loaded: a script removed and added again by a branch switch no longer moves its symbols to the end, and
  suggestions are ranked by how well the name matches instead of cut from the first 30 found.
- `workspace_status` applies the file changes the watcher has seen before it reports, and counts the scripts placed
  by Unity's rules and the scripts that are not loaded from the files as they are now, instead of as they were at
  the load: after a branch switch it reported the old branch's numbers until another tool ran. Sent while another
  call applies a branch switch, it waits for it (up to 5 seconds) instead of reporting the old branch's counts and
  errors as current; when the wait runs out it says the changes are still being applied and marks the warm-up as
  older than the files.
- A tool call that names no file (`find_symbol`, `find_references` or `symbol_info` by name, `get_diagnostics` of the
  solution, a `rename_symbol` preview) sent while another call applies a branch switch waits for it instead of
  answering from the files before the switch: the first call takes the changed paths, so the second found none to
  apply. Claude Code often sends tool calls in parallel.
- After a branch switch the warm-up compiles again (a change of the project files, or of at least 20 scripts), so
  `workspace_status` no longer reports the errors of the previous branch; after a smaller change it says that its
  result is older than the files.
- A batch of 100 or more changed paths (a branch switch, a pull) also compares every script and assembly definition on
  disk with the workspace, so a script or an assembly definition the file events left out is no longer missed.
- A script the project files list that comes back after the load (a branch switch) goes into the project that lists
  it, as at a load, instead of where Unity's rules would put it.
- Scripts of an assembly the project files do not have yet (an assembly definition added or renamed on another
  branch) are tracked as they change, and `file_outline`, `get_diagnostics`, a file + line address, `find_symbol` and
  a name that finds nothing say why such a script is not loaded and how Unity loads it, instead of "not part of any
  loaded project" or "not found".
- Stopping the daemon (`unilens stop`, an upgrade, the idle timeout) no longer loses the answers of requests in
  flight: it takes no new request, lets the running ones answer (up to 10 seconds), and never cuts off a write that
  has started. When an answer is lost anyway, the error of a refactoring that may have written files says so
  instead of asking to send it again.
- The proxy answers each request exactly once when its daemon goes away: a request that never reached the old
  daemon is sent to the new one without an error, and the client gets the answer to `initialize` when the daemon
  went away before answering it.
- Sockets live in a folder private to the user (`$XDG_RUNTIME_DIR/unilens` or `<temp>/unilens-<uid>`, mode 0700)
  instead of the shared `/tmp/unilens` on Linux, where another user could block or impersonate the daemon; a
  folder that is a link or belongs to another user is refused.
- A separate `UNILENS_HOME` gets sockets of its own, so a development build neither talks to nor replaces the
  socket of the installed daemon, and a daemon never removes a socket another process listens on.
- A daemon whose socket file was removed stops by itself, and clients signal one that holds the lock without a
  socket, instead of being unable to start or stop a daemon until its idle timeout.
- A symbolic-link spelling of a project folder (`/tmp` and `/private/tmp`) reaches the same daemon instead of
  starting a second one, and the hook finds the daemon for such paths.
- `unilens status` and `unilens stop` tell a running daemon by its lock: an instance file left by a killed daemon
  whose pid now belongs to another program is reported `stale` and removed at once, instead of a 15-second wait.
- A daemon that fails at startup writes the reason to its log, and the client stops waiting at once instead of
  after 30 seconds.
- Writes no longer overwrite a file edited on disk while a refactoring was being prepared, never write a renamed
  document's text over the file its refused move would have replaced, leave a file that cannot be written
  unchanged on disk and in the workspace, replace files through a temporary file (no truncated file on a full
  disk), move a script back when its `.meta` cannot follow, and keep the bytes of files that are not valid UTF-8.
- A cancelled `reload_workspace` no longer leaves the daemon failing every call until `unilens stop`.
- A sync that fails or is cancelled no longer loses the changes it had taken; project files Unity rewrites during
  a load, `.editorconfig` changes that arrive with a model reload or lost events, folders moved with their
  `.asmdef`, and referenced assemblies that appear after the load (with `Library/ScriptAssemblies/` watched once
  it exists) are now applied.
- Tool paths outside the project or outside `Assets/` and `Packages/` no longer walk large folders or reload the
  model on every call.
- An upgraded source generator at a new path runs its new code, and assemblies no project references any more are
  released from memory.
- `rename_symbol` never adds `using UnityEngine.Serialization;` inside an `#if` branch the field is not in, renames
  the file and `.meta` of a type whose name changes only in case, adds `[MovedFrom]` to `[SerializeReference]`
  classes nested in a renamed type, warns about UnityEvents that call a property setter and about the old name in
  inactive `#if` branches, and lists the asset data of fields of `[Serializable]` classes.
- `safe_delete` keeps a file that still has code in inactive `#if` branches, a global using or an extern alias, and
  without `force` refuses symbols that code in inactive `#if` branches names, Unity entry points without code
  references (`[RuntimeInitializeOnLoadMethod]`, `[MenuItem]`, `[InitializeOnLoad]`, `[CustomEditor]`,
  `AssetPostprocessor`…), enum members whose deletion renumbers the members after them, property setters that
  UnityEvents call, and fields of `[Serializable]` classes whose data assets hold.
- `organize_usings` keeps a using that an attribute in an inactive `#if` branch needs (`[DllImport]`).
- `AnimationCurve`, `Gradient`, `RectOffset` and `GUIStyle` fields count as serialized (Unity serializes them
  without `[Serializable]`), so renaming one adds `[FormerlySerializedAs]` and `safe_delete` checks its asset data;
  `decimal` fields no longer count.
- AnimationEvents (`functionName` in animation clips and model import settings) are indexed: `rename_symbol` warns
  and `safe_delete` refuses without `force` for a `MonoBehaviour` method of that name, private ones too,
  `find_asset_references` lists them for a method, and `find_references` notes them.
- `find_asset_references` on a property lists the UnityEvent calls of its setter (`set_X`).
- `find_serialized_field_usages` reports the `[SerializeReference]` records that store a field of a
  `[Serializable]` class (also of its subclasses) instead of saying that no asset stores it, and follows fields
  typed as a subclass; `rename_symbol` lists those assets and `safe_delete` refuses without `force`.
- `AssetModificationProcessor` callbacks (`OnWillCreateAsset`, `OnWillSaveAssets`…) and `ScriptableWizard` messages
  (`OnWizardCreate`…) count as Unity messages, so `safe_delete` no longer removes them as unused.
- When a copy of an asset gets a new GUID from Unity, the original keeps its GUID in the asset index instead of
  resolving to nothing until a rebuild, and the duplicate-GUID count shrinks.
- A prefab instance is named by the name override of its root, not by the first one, which may rename a child.
- Non-ASCII names in scenes and prefabs (`"\u041A…"`, `"8\xB0"`) are decoded instead of shown as escapes.
- After a package update the asset index reads the package GUIDs again, so package scripts show their new paths
  and scripts the new version added are found, without `reload_workspace`.
- `format_document` with `startLine`/`endLine` no longer changes attribute spacing outside the range.
- `find_references` lists target-typed `new(…)`: a constructor used only that way no longer reports 0 references,
  and a type's references mark these creations `[new]`.
- A name `X.X` addresses a type `X` in a namespace `X` (a class named like its folder), by its short or fully
  qualified name and with `kind: class`; its constructor is `X..ctor`, `X.X(…)` or `X.X` with `kind: constructor`.
  An unknown name no longer suggests itself.
- `get_diagnostics` with `includeDependents` also checks types that implement a changed interface or derive from a
  changed abstract class through another type, files that only import a renamed namespace, files that reach a
  changed constructor, operator, conversion, indexer or base list without naming the type (`new(…)`, `var`), and
  changes of `Obsolete`, `AttributeUsage`, `Conditional` and `[assembly: InternalsVisibleTo]`.
- An unfinished dependents check no longer starts with `No diagnostics`, so the Claude Code hook shows it, and the
  files it did not reach are checked first by the next call, also when the edit was synchronised by another request
  before it, instead of being dropped.
- `call_hierarchy` keeps local functions of the same name in different methods apart and names the member each is
  in.
- `find_implementations` marks overrides of overrides `[indirect]` and lists direct overrides first.
- `find_symbol` with `kind: constructor` says that constructors are found through their type instead of answering
  that nothing matches.
- `scripts/install.sh` refuses an install folder that holds other files (such as `~/.local/bin` through
  `UNILENS_INSTALL_DIR`) instead of deleting them with the old install; it marks its folder with `.unilens-install`.
- An overload can be addressed with parameter modifiers, names and default values as the tools print signatures
  (`TryGet(string id, out FlowTarget target)`), and a written `ref`, `out` or `in` tells overloads apart.
- `rename_symbol` and `safe_delete` treat an empty `kind`, `name`, `file` or `symbol` as not given, as the navigation
  tools do.
- A missing or mistyped tool argument gets an error that names it and lists the tool's parameters instead of
  "An error occurred invoking".
- "Did you mean" puts a name differing only in case first and types before same-named members, so the class is no
  longer cut off by ten fields.
- The README, the plugin README and the skill say that the MCP server starts and loads the project's daemon when the
  session starts, and that a silent hook can also mean it could not check.
- `unilens mcp` no longer exits before answering the client when the project's daemon cannot be started: after 20
  seconds at most it serves `workspace_status`, which names the daemon's log, with instructions to use grep and Read.
  The plugin's launcher does the same, in `sh`, when no Unilens executable is installed. Claude Code skipped a plugin
  server that closed before answering in every project for 15 minutes, also after the install was fixed.
- In a project without `.sln` and `.csproj` files (a fresh clone or a git worktree Unity has not opened), the server
  instructions, `workspace_status` and every tool that needs code say that no C# is loaded and why, instead of
  promising exact answers and finding nothing; the hook stays silent there. The instructions are built for each
  connection, so a session after Unity writes the files gets the full ones.
- The server instructions send C# outside the project root to grep and Read, ask for `.cs` edits through the
  client's edit tool so that the hook sees them, and load deferred tools with one search with `max_results` 30
  instead of the 5 that Claude Code's tool search loads by default.
- A file a tool cannot find is named with the project root when its path was relative, so a path given from another
  folder of the repository is recognisable.
- `scripts/install.sh` prints the hook of the registration by hand with the executable's path quoted, as the README
  does, and recognises an existing hook entry whatever the form of its command.
- The README and the plugin README say to run `scripts/install.sh` again after every pull (the server, its
  instructions and the hook are in the executable) and to give a development build its own `UNILENS_HOME`.

### Changed

- The plugin's launcher looks for a build of your own first (`UNILENS_BIN`, `~/.unilens/bin`, `unilens` on `PATH`),
  then for the release build of the plugin's version in the plugin's data folder, downloads it when it is missing,
  and meanwhile runs the newest other release build there. While `scripts/install.sh` replaces `~/.unilens/bin`, it
  waits up to 10 seconds for the new build instead of downloading.
- The launcher's stand-in MCP server, served while no build is available, has a `workspace_status` tool that says why
  and how far the download is, and its instructions name the reason (downloading, failed, turned off) instead of
  saying that Unilens is not installed. Its line on standard error no longer tells every user to run
  `scripts/install.sh`.
- Published builds keep English resources only and no XML documentation files.
- The plugin starts its launcher directly (`${CLAUDE_PLUGIN_ROOT}/bin/unilens`, no longer through `/bin/sh`), and its
  hook uses the exec form, which needs Claude Code 2.1.139 or later. `plugin/bin/unilens` must keep its executable
  bit, and on a home folder mounted `noexec` the server no longer starts.
- The launcher started without arguments prints one usage line and exits 0, without a lookup, a wait or a download,
  which is how an older Claude Code runs the exec-form hook.

### Added

- Unity project loader: reads Unity's solution and legacy project files without MSBuild, loads `Assets/` code,
  embedded and local packages from sources and registry packages as their compiled assemblies, skips test
  copies, duplicates and unused packages, and places scripts the project files do not list yet by Unity's
  assembly rules (`.asmdef`, `.asmref`, `Plugins`, `Editor` folders).
- Workspace that follows the disk without restarts: edited, added, moved and deleted scripts, regenerated
  project files, assembly definitions, recompiled package assemblies and `.editorconfig` changes are applied
  before every request.
- Writes that keep each file's encoding and byte order mark, take line endings and the final newline from
  `.editorconfig`, move and delete `.meta` files with scripts, and refuse changes prepared on an outdated
  workspace.
- Analyzers: the project's own source generators, plus bundled Microsoft.Unity.Analyzers and C# code style
  analyzers.
- Symbol addressing by name, documentation id or place in a file, with candidates for ambiguous names and
  suggestions for unknown ones.
- `unilens` command: `mcp` (stdio proxy that survives daemon restarts), `daemon` (one per project, shared by
  every session, exits when idle), `call`, `status`, `stop`, `version`, and `hook claude-post-tool-use`
  (diagnostics after an edit, as Claude Code context).
- MCP tools `workspace_status` and `reload_workspace`.
- Optional `unilens.json` (packages from sources, extra analyzers, idle timeout, asset index).
- Navigation tools: `find_symbol` (ranked by exact, case, prefix, camel humps and part of the name),
  `go_to_definition` (every part of partial types and methods, package source files for package assemblies),
  `find_references` (grouped by file, with writes, event subscriptions, object creation and uses through related
  members marked), `find_implementations`, `call_hierarchy` (incoming and outgoing trees), `symbol_info` (with
  the script GUID, serialized fields and Unity messages) and `file_outline`.
- `get_diagnostics`: compiler and analyzer diagnostics of files, projects or the solution, with `.editorconfig`
  severities and Unity's suppressors applied to compiler diagnostics too, and a check of the files that use what
  an edited file declares when its public surface changed.
- `get_diagnostics` `defines` checks code as another build target compiles it: `["UNITY_IOS", "!UNITY_ANDROID",
  "!UNITY_EDITOR"]` adds and leaves out preprocessor symbols for every project of the request, on a copy, so code
  under `#if UNITY_IOS` is compiled in a project whose build target is Android. Only the symbols change; references
  stay the editor's. A clean file says how many of its lines inactive `#if` branches hide from the compiler, and
  for each branch the fewest symbols that switch it on.
- Refactoring tools with preview: `rename_symbol` (renames a script's file with its `.meta`, adds
  `[FormerlySerializedAs]` and `[MovedFrom]`, refuses conflicts, warns about Unity messages, UnityEvent calls
  and string literals), `safe_delete` (refuses while code or assets use the symbol), `organize_usings` and
  `format_document`.
- Unity asset index, built in the background and kept current from file changes, and the tools
  `find_asset_references` (components, prefab instances and variants, asset references, UnityEvent calls,
  `[SerializeReference]` records, what an asset uses) and `find_serialized_field_usages` (stored values and
  prefab overrides, former names included). Refactorings check assets through it.
- `scripts/install.sh`: self-contained Release build installed into `~/.unilens/bin`. It prints the plugin commands
  as the recommended next step, the registration by hand as the alternative for clients without plugins, and a
  warning when it finds a registration by hand that would run next to the plugin.
- Claude Code plugin in `plugin/`, listed by the marketplace `.claude-plugin/marketplace.json` at the repository root
  (`claude plugin install unilens@unilens`): MCP server, PostToolUse hook, a skill on how to use each tool, and
  `unilens` on the `PATH` of Claude's Bash tool. Installed once for the user, it works in every Unity project with no
  setup per project. It starts Unilens through a launcher, `plugin/bin/unilens`, that runs `$UNILENS_BIN`,
  `~/.unilens/bin/unilens` or `unilens` on `PATH`, so it does not need `unilens` on the `PATH` of Claude Code, and
  without any of them serves a stand-in MCP server that says Unilens is not installed.
- Server instructions for coding agents, built per project: the project root, to which tool paths are relative, and
  when to use which tool, in under 2 KB so that Claude Code does not cut them. A server outside Unity projects sends
  none.
- `unilens mcp` looks for the project from the session's folder that Claude Code names in `CLAUDE_PROJECT_DIR`, and in
  a folder outside any Unity project serves the only Unity project in its subfolders two levels down (a repository
  with the game in a subfolder); with several, `workspace_status` lists them. `unilens call` and `unilens stop` find
  the project the same way from `--project` or the current folder.
- Git worktrees: a Unity project in a linked worktree without project files of its own (one Claude Code or Codex
  made, which Unity has not opened) loads the project files of the same project in the main checkout or another
  worktree, read from git's files without running git, with every path mapped to the worktree: the worktree's own
  `Library/` files where they exist, else the donor's; scripts the worktree lacks left out, its other scripts placed
  by Unity's rules; files of packages its `packages-lock.json` does not have left out, and packages pinned
  differently named. Every tool, the hook and the full server instructions work there, and `workspace_status` says
  where the project files come from. While no working tree has project files, the server instructions and the tools
  say that opening the project in Unity in any working tree loads it. The refactoring tools refuse any write outside
  the worktree's project root, or into another working tree of the repository nested in it (such as a donor made
  inside the worktree).
  The worktree reloads when Unity regenerates the donor's project files and switches to its own once Unity writes
  them. A session working in a worktree gets the worktree's project even when `CLAUDE_PROJECT_DIR` names the main
  checkout, and a checkout nested in a project's hidden folder (`.claude/worktrees/`) never belongs to the outer
  project, for the hook either, while a linked worktree of another repository inside the project (an embedded
  package checked out with `git worktree add`) does.
- Release archives on GitHub Releases for macOS (Apple silicon and Intel) and Linux (x64 and Arm64, glibc), with a
  `SHA256SUMS` file. The plugin downloads the build of its own version on first use, checks it against `SHA256SUMS`
  and runs `unilens version` before installing it, so plugin users need no .NET. Install the plugin with
  `claude plugin marketplace add Aleshmandr/unilens` and `claude plugin install unilens@unilens --scope user`.
- `unilens launcher` in Claude's shell shows which build the plugin runs and the state of its download;
  `unilens launcher fetch` downloads now. `UNILENS_DOWNLOAD=0` turns downloads off, `UNILENS_RELEASE_URL` names a
  mirror or a local folder, and `UNILENS_USE_RELEASE=1` skips `~/.unilens/bin` and `PATH` to use the release build.
- `scripts/package.sh` builds the release archive of a platform and installs it through the launcher with
  `scripts/check-install.sh`; `scripts/check-release.sh` checks versions, repository, tag and changelog;
  `scripts/test-launcher.sh` tests the launcher against fake releases. The GitHub workflows `ci.yml` and
  `release.yml` run them; a `vX.Y.Z` tag builds, publishes and verifies a release.
- `THIRD-PARTY-NOTICES.md`, in every release archive, with the licenses of the bundled components.
- Windows 10 and 11, on x64 and Arm64. Releases hold `unilens-<version>-win-x64.zip` and `-win-arm64.zip`, and
  `scripts\install.ps1` builds Unilens from source into `%USERPROFILE%\.unilens\bin`. The Windows builds are not
  signed and do not run while Smart App Control is on.
- Windows: the plugin runs through `plugin/bin/unilens.exe`, a launcher on .NET Framework 4.8 with the lookup,
  downloads, stand-in and `unilens launcher` of the `sh` launcher, started by Claude Code 2.1.301 or later from the
  same extensionless command. In Git Bash, MSYS2 and Cygwin, such as Claude's Bash tool, the `sh` launcher hands over
  to it.
- Windows: the daemon starts through a short-lived starter, without its client's handles and out of its job, so a
  captured `unilens call` returns at once and the daemon outlives the session that started it. A daemon that cannot
  be reached is ended as on macOS and Linux, after a check of its start time and executable.
- Windows: sockets live in `<state folder>\sockets`, so `UNILENS_HOME` places them, and are refused when their folder
  is a link or has another owner. A socket path that is too long and a state folder under `AppData`, where sockets
  fail inside the Claude desktop app, are reported with the remedy.
- Windows: one daemon per project whatever the spelling of its path (drive letter case, 8.3 short names, `\\?\`), and
  paths in tool arguments, `--project`, `CLAUDE_PROJECT_DIR` and the hook may use the Git Bash (`/c/…`), WSL
  (`/mnt/c/…`) and Cygwin (`/cygdrive/c/…`) spellings.
- Windows: Unilens no longer keeps git, Unity or an editor from saving, renaming or deleting a file it reads, and it
  loads analyzers and source generators from memory, so Unity can update packages and recompile while a daemon runs.
  A write falls back to writing in place when another program holds the file open. While a daemon runs, the project
  folder and the folders above it cannot be renamed or moved.
- Windows: redirected output of every command is UTF-8, and a written file without line breaks gets `\n`, as on
  macOS and Linux.
- Windows scripts and CI: `scripts\package.ps1`, `check-install.ps1`, `test-launcher.ps1` and
  `check-launcher-exe.ps1`. CI tests, packages and installs on Windows, and a release builds, publishes and verifies
  both Windows zips.

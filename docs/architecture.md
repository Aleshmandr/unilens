# Architecture

Unilens is a C# code intelligence server for Unity projects, built for coding agents. It loads a Unity
project into Roslyn, keeps it in memory, follows changes on disk, and answers through the Model Context
Protocol (MCP): where a symbol is declared and used, what implements an interface, which errors a file has,
how to rename or delete a symbol safely, and which scenes, prefabs and assets use a script.

It needs only the files on disk. It does not talk to the Unity editor, so it works while Unity is closed,
compiling or in Play Mode, and several open Unity editors do not matter: an instance belongs to a project
folder, not to an editor.

## Goals

- Exact answers from the compiler (Roslyn), not text search.
- One loaded project per folder, shared by every agent session working in it.
- No restart when Unity regenerates its project files, when files are added, moved or deleted, or when an
  agent edits a file.
- Errors and warnings of an edited file reach the agent right after the edit, without Unity.
- Unity knowledge the general C# servers lack: assets that use a script, serialized fields, Unity message
  methods, `.meta` files, assembly definition rules.
- Formatting and diagnostic severities configured by the standard `.editorconfig`.
- Compact text output sized for an agent's context.

## Non-goals

- An editor or IDE: no user interface, no completion, no hover popups.
- Non-Unity .NET projects. The project model is one interface (`IProjectModelLoader`), so a loader for SDK-style
  projects can be added later without touching the features.
- Shader languages. HLSL and ShaderLab may come later as a separate feature.
- Talking to the Unity editor. Unilens reads what Unity writes to disk.

## Processes

```
 Codex / Claude Code / other MCP clients     Codex / Claude Code PostToolUse hook
        │ stdio                                        │ stdin JSON
        ▼                                              ▼
 unilens mcp  (thin proxy)                  unilens hook <client>-post-tool-use
        │ local socket                                 │ local socket (MCP client)
        └──────────────────────┬───────────────────────┘
                               ▼
               unilens daemon --project <root>   (one per Unity project)
               ├─ ProjectSession: Roslyn workspace, file watcher, asset index
               └─ one MCP server per connection, all sharing the session
```

### `unilens daemon`

One long-lived process per Unity project root. It owns the loaded workspace and serves any number of
connections over a local socket. Every connection is an independent MCP server instance
(`McpServer.Create` over `StreamServerTransport`) that resolves tools against the shared `ProjectSession`.

- **Identity.** The project root is normalized (full path, symbolic links resolved, no trailing separator, real
  case on case-insensitive file systems) and hashed: the first 16 hex characters of its SHA-256 are the instance
  id. So `/tmp/Game` and `/private/tmp/Game`, or a linked folder and its target, get one daemon. On Windows the
  normal form also has the drive letter in upper case, a UNC root (`\\server\share`) in lower case, long names
  instead of 8.3 short names (`Path.GetFullPath` expands them) and no `\\?\` prefix, so `c:\users\you\gameproject`,
  `C:\Users\you\GAMEPR~1` and `\\?\C:\Users\you\GameProject` get one daemon. Substituted (`subst`) and mapped drives
  are not resolved to their targets: agents pass absolute paths on those drives as they are, and these would then lie
  outside the root. So a folder reached through such a drive and through its target gets two daemons.
- **Files.** Under the state root `~/.unilens/` (override: `UNILENS_HOME`; `%USERPROFILE%\.unilens` on Windows):
  - `instances/<id>.json`: pid, project root, Unilens version, socket path, start time, and `"stopping": true` with
    `stoppingSince` once the daemon has begun to stop (see Shutdown). Clients read it with `FileShare.ReadWrite | FileShare.Delete`. The
    daemon writes it to a temporary file and renames that over it; Windows refuses that rename while any program
    holds the file open (a client reading it, a virus scanner), so there it is tried again for about a second;
  - `instances/<id>.lock`: held exclusively while the daemon runs, so only one daemon starts per project. The
    lock, not the pid in the instance file, tells clients whether a daemon runs: a pid is reused after a crash
    or a reboot. A lock file that cannot be opened for another reason (on Windows, a file being deleted or read-only)
    is logged with the reason, and the daemon exits with code 1;
  - `logs/<id>.log`: the daemon log, rotated at start when it grows past 10 MB. When another program holds it so that
    it cannot be moved (on Windows, an editor or a viewer), the log grows on with a warning line.
  The socket is `<sockets>/<id>-<home key>.sock`. On macOS and Linux `<sockets>` lies outside the state root, because
  macOS limits socket paths to 104 bytes: it is `$XDG_RUNTIME_DIR/unilens` when that is set, otherwise
  `<temp>/unilens-<uid>`; the daemon creates it with mode 0700, and the daemon and its clients refuse it when it is a
  symbolic link or belongs to another user, who could otherwise replace the socket and read every request. On
  Windows `<sockets>` is `<state root>\sockets`: the temporary folder lies under `AppData`, where sockets fail inside
  the Claude desktop app (see The daemon on Windows), and `TMP` and `TEMP` play no part. The daemon creates the folder
  and makes the user its owner, since an elevated process would create it owned by Administrators; the daemon and its
  clients refuse it when it is a reparse point (a symbolic link or a junction) or its owner is neither the user nor
  the token's default owner. The home key (the first 8 hex characters of the SHA-256 of the state root, which on
  Windows has the normal form of Identity, so every spelling of `UNILENS_HOME` gives one name) keeps daemons of
  different state roots apart, so a development build with its own `UNILENS_HOME` never reaches or replaces the
  installed daemon's socket.
- **Problems known without the log.** Every socket path of a folder has the same length. When it is longer than the
  system allows (107 bytes of UTF-8 on Windows and Linux, 103 on macOS), the daemon logs why and exits with code 1;
  the message names the remedy, a shorter `UNILENS_HOME` on Windows and a shorter `TMPDIR` or `XDG_RUNTIME_DIR`
  elsewhere. On Windows a state root under `%LOCALAPPDATA%` or `%APPDATA%` (in the 8.3 spelling too) draws a warning
  in the daemon log. `unilens status` prints such a problem on stderr, and `unilens call`, the proxy's stderr line and
  its fallback `workspace_status` add it to their failure text (`InstancePaths.FindProblem`: the path length, an
  unsafe socket folder, the `AppData` warning).
- **Startup.** The client starts the daemon with the state root as its working directory and as an absolute
  `UNILENS_HOME`, so a relative `UNILENS_HOME` names one folder for both, and the daemon holds no project folder as
  its working directory (Windows cannot rename or delete one, which `git worktree remove` needs). On macOS and Linux
  the client starts the daemon itself, and the daemon detaches from the starting terminal (`setsid`); on Windows the
  client runs a short-lived starter (see The daemon on Windows). The daemon takes the lock, checks the length of the
  socket path and the socket folder, opens the socket (refusing to replace one that another process listens on),
  writes the instance file, and only then starts loading the workspace in the background. A daemon that finds the
  lock taken exits with code 0; one that fails exits with code 1 after writing the reason to its log (its standard
  streams go nowhere), and one whose folder holds no Unity project with code 2. The client that started it stops
  waiting at once on a failure, and on code 0 waits for the other daemon's socket, starting again when a stopping
  daemon let go of the lock. MCP `initialize` is
  answered at once; a tool called before the load ends waits for it (bounded, see Timeouts) and reports
  progress if it gives up. `workspace_status` does not wait: it reports the progress right away.
- **Server instructions.** Every MCP connection's `initialize` result carries instructions for coding agents built
  for the project (`ProjectInstructions`), anew for each connection, since Unity may write the project files while the
  daemon runs: the project root, to which tool paths are relative, that `.cs` files outside it are for grep and Read,
  and when to use which tool (compiler answers instead of grep for C# symbols, `rename_symbol` and `safe_delete`
  instead of edits by hand, asset checks before changing serialized fields, edits with the client's edit tool so that
  the hook sees them, `get_diagnostics` with `includeDependents` before finishing, loading deferred tools with one tool
  search for `unilens` with `max_results` 30, since Claude Code's tool search loads 5 by default). While the root has no
  `.sln` or `.csproj` file (a fresh clone, or a git worktree that Unity has not opened when no other working tree of
  the repository has project files to borrow; see Git worktrees), they say instead that no C# is loaded and to use
  grep and Read; in a worktree, also that opening the project in Unity in any working tree loads it. Claude Code puts them into the model's context at session start, also while it
  defers the tools themselves, and cuts them at 2,048 characters (4,096 from version 2.1.296), so the text stays
  under 2 KB with the most important rules first. A test keeps both texts under the limit and checks that every tool
  and argument they name exists.
- **Without code.** While the loaded model has no source project (no project files, or none that lists a source
  project), every tool that needs code answers `Unilens has no C# loaded for <root>: …` with the reason and what to
  do (`ProjectSession.DescribeMissingCode`) instead of finding nothing, and `workspace_status` adds the same line.
  `find_asset_references` still answers for an asset path or GUID. A file a tool cannot find is named with the
  project root when the path was relative (`… does not exist in the project root <root> (tool paths are relative to
  it).`).
- **Connections.** The first line a client sends decides what a connection is. A control line
  `{"unilens":"ping"}` or `{"unilens":"stop"}` gets one JSON reply line (pid, version, project root, load
  state) and the connection closes; `stop` then shuts the daemon down. Anything else is the first MCP message:
  the daemon replays that line into a new MCP server for the connection.
- **Shutdown.** After `idleTimeout` (default 30 minutes) with no open connection, on `unilens stop`, when its
  version is older than a client's (the client asks it to stop and starts its own), or when its socket file
  disappears (a cleaned temporary folder; checked every 5 seconds), since no client could reach it while it kept
  the lock. It writes `"stopping": true` and the time into its instance file (or deletes the file when it cannot)
  and then stops accepting connections; closing the listener removes the socket file at once, while the daemon holds
  the lock for up to a minute more, so the mark keeps clients from taking it for an orphan (see A daemon that cannot
  be reached). The mark counts for 90 seconds, longer than a stop takes; a daemon still holding the lock after that
  hangs, and is ended like an orphan. It answers no new request (they
  are not run, so they are safe to send again), and waits up to 10 seconds for the requests in flight to send their
  answers before it closes the connections, so a refactoring that is writing files reports what it wrote. It does
  not wait for a
  `subscriptions/listen` request: a client of MCP 2026-07-28 (Claude Code from 2.1.292) holds one open for
  notifications as long as it is connected, and it is answered only when the connection closes. A write that has
  started is never cut off: once the workspace holds the change, the files are written whatever happens to the
  request, and the daemon waits up to 60 seconds for it before it exits. Then it removes the instance file (when the file still
  names its own pid) and the socket, and releases the lock; the empty lock file stays for the next daemon.
- **Configuration.** `unilens.json` is read once at startup. When it changes, the daemon logs that a restart
  (`unilens stop`) is needed; the next client starts a daemon with the new settings.

### The daemon on Windows

A daemon that is its client's direct child inherits the client's handles, so a caller that reads the client's output
waits until the daemon exits (a captured `unilens call` once returned after 33 minutes). It also stays in the
client's job, and Claude Code ends a stdio server's whole process tree about 400 ms after it closes the server's
stdin, direct children included even when they left its job. So on Windows the client runs a hidden starter,
`unilens __start-daemon --project <root>`, with no inherited handle and no window, and waits up to 10 seconds for it
(`DaemonStarter`):

- The starter creates the daemon with no inherited handle and no console (`DETACHED_PROCESS`), in a process group of
  its own, and out of the job (`CREATE_BREAKAWAY_FROM_JOB`). Where the job forbids that (error 5), it creates the
  daemon again without breakaway, and the daemon stays in that job. A starter that cannot create the daemon writes
  why into the daemon log and exits with code 1.
- The starter waits 300 ms for a daemon that fails at once; no longer, since a tree kill of its client while the
  starter runs takes the daemon too. When the daemon has exited by then, the starter exits with the daemon's code
  (0, 1 or 2, see Startup); otherwise with 3.
- On 3 the client finds the daemon as the starter's child while it still holds the starter's handle (so the pid
  names that starter alone), and waits on the daemon's handle, so a daemon that fails later ends the wait at once.
  When the daemon is already gone, its code is lost, and the client goes on as for code 0: it waits while the lock
  is held and starts a daemon again once it is free. The lock cannot tell the two endings apart, since another
  daemon may let go of it at any moment; a daemon that failed costs one more start.

The daemon's parent has exited, so it belongs to no process tree that is ended later. `setsid` has no counterpart;
the daemon does nothing to detach itself.

The Claude desktop app runs every session in a container, which sets these rules (measured; see
[windows.md](windows.md) while it exists):

- The processes of a desktop session run in that session's job, which the app ends when the session is archived.
  Commands of the Bash tool, and what they start, run in an app-wide job. A daemon that breaks away from a session's
  job, or one that cannot break away from the Bash tool's job, lives in the app-wide job: through archived sessions
  and hours of idle, until the app updates. The next client then starts a new daemon. A daemon started from a terminal
  lives on after its session and its terminal. Clients of the desktop app and of terminals share one daemon,
  whichever started it.
- Nothing shared lives under `AppData`: files the app's processes create there go to the package's private
  `LocalCache` and are invisible outside, and sockets there fail. So the state root, the sockets and the downloads lie
  outside `%LOCALAPPDATA%` and `%APPDATA%`, and Unilens warns about an `UNILENS_HOME` there.
- Unilens never leaves the container through WMI or the Task Scheduler.
- Windows PowerShell 5.1 `Start-Process -Wait` puts the program in a job of its own that forbids breakaway and waits
  for every process in it, so a `unilens call` that starts a daemon returns only when the daemon exits, and that
  daemon lives no longer than the caller's session. Scripts use `-PassThru` and `WaitForExit()` instead.

### `unilens mcp`

What an MCP client starts (stdio). It finds the Unity project (see Project discovery), makes sure a daemon of
the same version runs for it (starting one detached if needed and waiting for its socket), connects, and
then copies messages both ways between stdio and the socket. It holds no Roslyn state, so it starts in
milliseconds. When a Claude Code session moves into another Unity project, the proxy moves to that project's daemon
(see Following the session's folder).

- **Project discovery** (`ProjectRootLocator.Discover`). The search starts from the folder in `CLAUDE_PROJECT_DIR`,
  which Claude Code sets for the servers it starts to the session's folder, and otherwise from the current
  directory; when the session's folder leads to no project, the current directory is tried too. The project is the
  first folder up from there with both `Assets/` and `ProjectSettings/ProjectVersion.txt`. When there is none, the
  subfolders are searched two levels down, breadth first, for a repository that holds the Unity project in a
  subfolder (`repo/UnityProject/`, `repo/client/Game/`). The search never follows symbolic links, skips hidden
  folders, folders ending in `~` and build output, caches and package stores (`Assets`, `Library`, `Temp`, `Logs`,
  `obj`, `bin`, `Build`, `Builds`, `node_modules`, `Packages`, `PackageCache`, `DerivedData`, `Pods`), does not
  descend into a project it found, and stops after 2,000 folders or 300 milliseconds. It never runs from a home
  folder, a folder above one or the root of a file system (compared without case on Windows): they never hold just
  one project, and macOS asks the user before a program reads some folders of a home. Exactly one project found by a
  search that did not stop at its limits is served; with several, none is chosen. `unilens call` and `unilens stop`
  use the same discovery from `--project` or the current directory, without `CLAUDE_PROJECT_DIR`. An empty
  `--project` (an unset variable in a script) is refused with exit code 2 rather than read as the current directory.
- **Git worktrees in discovery.** When the current directory lies in a linked git worktree of the repository that
  holds the session's folder (a session working in `.claude/worktrees/<name>/` whose `CLAUDE_PROJECT_DIR` names the
  main checkout), the search starts from the current directory, so the worktree's project is served. The search up
  from a folder (`ProjectRootLocator.Find`, also used by the hook) gives no project for a folder in a linked worktree
  of the project's own repository nested in it that is not itself a Unity project, and a folder below a project root
  inside a hidden folder or a folder ending in `~` (such as `.claude/worktrees/<name>/`) belongs to no project of that
  root. So a checkout nested in the main checkout is its own project, or none, and never the main one. A linked
  worktree of another repository inside the project (an embedded package a developer checked out with
  `git worktree add`) is part of the project, as Unity compiles it.
- **Following the session's folder.** Claude Code moves a session to another folder (`/cd`, a git worktree it
  enters) without restarting its MCP servers, so `CLAUDE_PROJECT_DIR` and the current directory keep naming the
  folder the session started in. On MCP 2026-07-28 it neither answers a server's `roots/list` request nor sends
  `notifications/roots/list_changed` (measured with Claude Code 2.1.339), but it answers an input request inside a
  call (multi round-trip requests, SEP-2322). So the proxy answers each `tools/call` of Claude Code (its `_meta` names
  the client `claude-code`, protocol 2026-07-28 or later and the `roots` capability) with `resultType:
  "input_required"` and an input request for `roots/list`. Claude Code sends the call again within a few
  milliseconds, with a new id, carrying its roots and the proxy's `requestState`; the proxy takes both out and
  forwards the call. The first root is the session's primary folder (`SessionRoots`). A call of another client, or
  the retry of an input request of the daemon's own (another `requestState`), passes unchanged, and so do all calls
  of clients on the `initialize` handshake (Claude Code before 2.1.292): they keep the project found at the start. When the folder differs from
  the last one, discovery runs from it, without the worktree rule, since this folder is where the session works:
  - a folder in the served project changes nothing;
  - a folder in another project makes the proxy move to that project's daemon before it forwards the call. It
    connects (starting the daemon, for at most 20 seconds) and replays the remembered client messages, then fails
    the requests the old daemon still had, as when a daemon goes away, and closes that connection. It tells the
    client that the tools changed (`notifications/tools/list_changed`, on 2026-07-28 through the client's
    subscription). Claude Code keeps the server instructions of the first answer for the whole session, so the next
    tool result starts with a note that names the new project and carries its instructions, and each later one with
    a line that names the project answering;
  - a folder in no single project leaves the served project as it is, and the next tool result says so once; the
    fallback server says so in its `workspace_status` instead.

  When the daemon of the new project cannot be reached, the proxy answers the tool call itself with an error that
  names the daemon's log, and never forwards it to the project the session left. It tries again at a tool call
  30 seconds after the last try.
- **Outside a Unity project** it serves a small MCP server (`FallbackServer`) with only `workspace_status`, which
  says that no Unity project was found, or lists the projects below the folder when there are several. It sends no
  server instructions, so a user-level install costs a session in another repository one idle process and one tool
  name. The fallback runs in the proxy's process behind two in-memory pipes, so the proxy can leave it for a daemon
  when the session moves into a project.
- **A daemon that cannot be started.** The first connection is bounded to 20 seconds, inside the 30 seconds Claude
  Code waits for a server. When no daemon is reached by then, or the daemon it started failed, the proxy writes one
  line on stderr and runs the same fallback server, whose `workspace_status` names the daemon's log and whose
  instructions tell the agent to use grep and Read. A tool call tries the daemon again, 30 seconds after the last
  try, and the proxy moves to it once it answers. It never exits before answering `initialize`: Claude Code
  records a plugin's stdio server that closed before answering and skips it in every project for 15 minutes, also
  after the cause is fixed.
- **Reconnection.** The proxy remembers the client's `initialize` request and `initialized` notification, its open
  `subscriptions/listen` request (MCP 2026-07-28), and the connection each request was written to. If the daemon goes away (crash, upgrade, `unilens stop`), every request
  written to it gets an error, exactly once: a request whose write failed is sent to the next daemon instead, and
  an answer that arrives from the old connection afterwards is dropped. The error of a tool call that may have
  changed files (a refactoring without `preview: true`) says that the change may already have been written and to
  check the files before running it again; any other request is to be sent again. The proxy then starts a new
  daemon, replays the remembered messages, and continues, so the client does not lose the server. The answer to
  the replayed `initialize` is dropped when the client already has one, and forwarded when the old daemon went
  away before answering; the acknowledgement of the replayed subscription is dropped when the client has one.
- **A daemon that cannot be reached.** When the instance file names a daemon that holds the lock but whose socket
  file is gone, the client ends it before it starts a new one (and `unilens stop` does the same), so the orphan does
  not keep the lock until its idle timeout. Only a process that started before its instance file was written is
  ended, never a later program that reused the pid, and never a daemon that is stopping: a stopping daemon has no
  socket file either, so the client reads the instance file again after it found the socket gone, and leaves the
  daemon alone when the file is gone, says `stopping`, or names another pid or start time. On macOS and Linux the
  client sends SIGTERM. Windows has no signals, and ending a process cuts off whatever it is doing: the orphan still
  serves the sessions it had and may be in a write. So the client first waits up to 7 seconds for it to notice that
  its socket is gone (it checks every 5) and mark itself stopping. Then it opens the process once, checks on that
  handle that it has not exited, that it was created no later than 2 seconds after the start time of the instance
  file, and that its executable is `unilens` or the client's own (the `dotnet` host of a development run), since
  Windows reuses a pid soon; then it ends that process alone (`TerminateProcess`) and waits up to 5 seconds for it,
  so the lock is free when the new daemon starts.

### `unilens hook claude-post-tool-use`

A Claude Code `PostToolUse` hook command for `Edit|Write|MultiEdit`. It reads the hook JSON from stdin as UTF-8
(whatever the console's code page on Windows), takes `tool_input.file_path`, ignores anything that is not a `.cs`
file inside a Unity project (found as in Git worktrees in discovery, so a file of a nested worktree goes to that
worktree's daemon), and asks the
project's daemon (found by the project root with links resolved; the file path is rebased onto that root) for diagnostics of that file and of the files that depend on what it declares. It never
starts a daemon (loading takes too long for a hook); without a running daemon it exits silently.

It calls the tool `get_diagnostics` with `{ "file": <absolute path>, "includeDependents": true,
"minSeverity": "warning", "timeBudgetMs": 5000 }`. When the result is not an error and its text does not
start with `No diagnostics`, it prints, with exit code 0:

```json
{ "hookSpecificOutput": { "hookEventName": "PostToolUse", "additionalContext": "Unilens diagnostics after this edit:\n..." } }
```

Claude Code adds `additionalContext` to the model's context next to the tool result. The context is cut at
8,000 characters. A clean file, a tool error, a missing daemon, a project without loaded C# (the answer starts with
`Unilens has no C# loaded`) or any failure prints nothing: the hook never fails the agent's tool call. The whole hook has a time budget of 8 seconds; `get_diagnostics` reports what it
could not check within its own budget.

### Claude Code plugin

`plugin/` packages the server, the hook and a skill as a Claude Code plugin, listed by the marketplace
`.claude-plugin/marketplace.json` at the repository root (marketplace `unilens`, plugin `unilens`). Installed once at
user scope, it makes Claude use Unilens in every Unity project without anything in the project: no registration, no
`CLAUDE.md` or `AGENTS.md` lines. Three channels tell the model when to use it, each paid only where it matters:

- the server instructions above, sent only in Unity projects (and, while no build is available, the launcher's
  short note in every session);
- the skill's description, one line in every session's skill list (about 140 tokens), whose text loads when Claude
  works on C# in a Unity project;
- the hook's diagnostics, which appear only after an edit of a `.cs` file that has errors.

The server (`.mcp.json`) and the hook (`hooks.json`, in exec form: `command` and `args`, run without a shell) both
start `${CLAUDE_PLUGIN_ROOT}/bin/unilens`, a command without an extension, so neither depends on `PATH`: Claude Code
starts plugin servers and hooks with the environment of the app or shell that started it, which seldom has
`~/.unilens/bin` on `PATH`. One configuration serves every platform:

- macOS and Linux run `bin/unilens`, a POSIX `sh` launcher, by its `#!/bin/sh` line. It needs its executable bit
  (mode 100755, which CI checks): without it, or on a home folder mounted `noexec`, the start fails and Claude Code
  skips the server for 15 minutes. The launcher replaces itself with the executable (`exec`), so the MCP bytes on
  stdin and stdout pass through untouched.
- Windows resolves the command to `bin/unilens.exe`, the Windows launcher (below). Claude Code does that from
  2.1.301, according to reports; it was checked with the CLI 2.1.337 and the desktop app's 2.1.335.
- The exec-form hook needs Claude Code 2.1.139 or later. An older version ignores `args` and runs `command` alone
  after every edit; both launchers, started with no arguments, print one usage line and exit 0, with no lookup, wait
  or download.

Claude Code also puts the plugin's `bin/` on the `PATH` of its Bash tool, so Claude can run `unilens call` for
another project. On Windows that tool runs Git Bash, where `unilens` names the `sh` launcher even with `unilens.exe`
beside it (an exact name wins). So when `uname -s` gives `MINGW*`, `MSYS*` or `CYGWIN*`, the `sh` launcher hands over
at once with `exec "<its folder>/unilens.exe" "$@"`, before anything else; Git Bash passes a JSON argument whole.
In the PowerShell tool `unilens` resolves to `unilens.exe`, but Windows PowerShell 5.1 drops the quotes inside a JSON
argument, so the skill sends Claude to the Bash tool on Windows.

**Where the executable comes from.** The launcher runs the first of: `$UNILENS_BIN` (when it is set but not the
executable, that is the error, and nothing else is tried); `~/.unilens/bin/unilens` (on Windows
`%USERPROFILE%\.unilens\bin\unilens.exe`); `unilens` on `PATH` (never a copy of the launcher, which it recognizes by
the word `__fetch-worker` in the file, so that another plugin version's `bin/` on `PATH` does not run its own
release; and a launcher started by another launcher does not search `PATH` again); the
release build of the plugin's version in the plugin's data folder; a download of that build; the newest other release
build there. A build of the user's own always wins, and while one is found nothing is downloaded, so a computer with
`scripts/install.sh` never downloads. `UNILENS_USE_RELEASE=1` skips `~/.unilens/bin` and `PATH`, to try the release path
on such a computer.

**The install.sh guard.** `scripts/install.sh` replaces `~/.unilens/bin` in steps (and `scripts/install.ps1` replaces
`%USERPROFILE%\.unilens\bin` the same way): it moves the folder to `bin.old`, copies the new build into `bin`, marks it
with `.unilens-install` and removes `bin.old`. A session that started in between would find no executable and
download 40 MB. So while `bin` or `bin.old` exists without a complete build (a
runnable `unilens`, and the mark while `bin.old` exists), the launcher polls once a second until 10 seconds after it
started; `mcp` stops at its download wait (below) when that is shorter, because both count against Claude Code's start
limit. The hook and `unilens launcher` do not wait: install.sh stops every daemon before the swap, so the hook would
find none anyway. When the build is still incomplete, the launcher names the folder that is left over, tries `PATH`
but never downloads.

**Release builds.** A release `vX.Y.Z` holds `unilens-X.Y.Z-<rid>.tar.gz` for `osx-arm64`, `osx-x64`, `linux-x64` and
`linux-arm64` (one folder `unilens-X.Y.Z-<rid>/` with the self-contained publish output, `LICENSE` and
`THIRD-PARTY-NOTICES.md`), and `SHA256SUMS`. A file's URL is `<repository>/releases/download/vX.Y.Z/<file>`, with
`repository` and `version` from `plugin/.claude-plugin/plugin.json`: the manifest is the one source of both, so a plugin
copy downloads the build of its own version, and a copy without `repository` has no release build. `UNILENS_RELEASE_URL`
replaces the base with `https://…`, `file://…` (a mirror or an offline folder) or `http://` to `127.0.0.1`, `localhost`
or `[::1]` (tests). The platform comes from `UNILENS_RID`, else from `uname`; a shell under Rosetta reports `x86_64`, so
on a Mac with `hw.optional.arm64` the launcher still takes `osx-arm64`. Linux with musl is `linux-musl-<arch>`, for
which no build is published: `getconf GNU_LIBC_VERSION` fails there, and `ldd --version` names musl or `/lib/ld-musl-*`
exists. A system whose `getconf` knows glibc is glibc even with musl's loader installed, as Debian's `musl` package
does. Other systems have no platform: the hook stays silent and `mcp` serves the stand-in. A release also holds
`unilens-X.Y.Z-<rid>.zip` for `win-x64` and `win-arm64`, with the same single folder; the Windows launcher takes
the platform from `IsWow64Process2`, since the launcher may run as emulated x64 on an Arm64 computer.

**Data layout.** The data folder is `CLAUDE_PLUGIN_DATA` (`~/.claude/plugins/data/unilens-unilens`), which Claude Code
exports to plugin servers and hooks and keeps across plugin updates. The Bash tool does not get it; there the launcher
derives it from its own path. In the plugin cache, `<plugins>/cache/<marketplace>/<plugin>/<version>/bin/unilens` gives
`<plugins>/data/<id>`, where `<id>` is `<plugin>@<marketplace>` with every character outside `[A-Za-z0-9_-]` turned into
`-`, Claude Code's rule. A marketplace added from a local folder runs the plugin from that folder; when
`.claude-plugin/marketplace.json` is in the folder above the plugin's, the names come from it and from `plugin.json`,
and the folder is `${CLAUDE_CONFIG_DIR:-~/.claude}/plugins/data/<id>`. It holds:

- `builds/unilens-X.Y.Z-<rid>/`, each with a `.unilens-download` marker (version, platform, SHA-256, URL, time). The
  marker is written before the folder is moved in, and a build counts only with it;
- `lock/`, with the line `<pid> <epoch>` in `lock/owner`, while a download runs, and `lock.break/` while a process
  removes a stale lock;
- `tmp.<pid>/` of a running download and `trash.<pid>/` of a removal;
- `last-failure`: `<epoch> <version>-<rid> <class> <reason>`;
- on Windows, `launcher\unilens.exe`: the copy of the launcher that runs the worker (see The Windows launcher),
  replaced through a file `launcher\tmp.<pid>` when it differs from the plugin's launcher.

**Worker and lock.** A download runs in a detached worker, `/bin/sh <launcher> __fetch-worker <pid>` under `nohup`,
started from a subshell that exits at once, in a session of its own (`setsid`, or perl's `POSIX::setsid` on macOS, which
has no `setsid` command), with its standard streams closed. So it outlives the process that started it and a kill of
that process's group or children, as when the Bash tool stops a command, and Claude Code never waits for it. The
starting launcher takes the lock with `mkdir` and writes its own pid as the owner; the worker, given that pid, replaces
it with its own, and exits when the lock names another process, which then downloads itself. So of several sessions that
start together one downloads and the others wait for the marker. A lock is stale when its owner's pid is dead (on
Windows, which reuses pids quickly, also when that pid now names a process created after the owner line), when the
owner line is older than 30 minutes, or when it has no owner line and is older than 2 minutes (one without an owner line
is being taken at that moment). A stale lock is removed under a second lock, `lock.break`, by one process at a time
after it has checked again that the lock is stale; then whoever creates `lock` first takes it over, also a command that
waits on it. A waiting command whose lock is gone without a failure of this version since it started (the worker was
killed) starts a new download. A worker removes the lock only while the owner line names it. Each download ends within
30 minutes, so a lock that old has no live download. Correctness does not depend on the lock: an install is the rename
of a complete, verified folder into `builds/`, and a move into the parent fails rather than nests when another worker
was first. The worker:

1. removes the leftovers of dead processes (`tmp.*`, `trash.*`, stale locks) and requires about 300 MB free;
2. downloads `SHA256SUMS`, then the archive, with curl limited to the base's protocol (`--proto`) and redirects to
   `https://` (`--proto-redir`), with retries only within the first minute, at most 2 and 25 minutes per attempt, and
   without `-q`, so the user's `~/.curlrc` (proxy, CA bundle) applies. A space in the release URL is sent as `%20`;
3. compares the archive's SHA-256 (`sha256sum`, `shasum` or `openssl`) with its line in `SHA256SUMS`;
4. tests the archive with `gzip -t`, lists it and refuses entries outside the folder `unilens-X.Y.Z-<rid>/` or with
   `..`; unpacks it through a pipe (`gzip -dc | tar -xf -`), which copies no quarantine attribute on macOS; refuses
   anything but plain files and folders; and requires the executable;
5. runs the unpacked `unilens version`, which must print the plugin's version: this catches a wrong architecture, a
   build the system refuses to run, and a home folder mounted `noexec`;
6. writes the marker, moves the folder into `builds/`, deletes `last-failure` and cleans up.

A failure is recorded as a fixed phrase, never as text from the network; the host and URL in it come from the
manifest or the environment, and every URL the launcher shows, writes into a message or the marker, or sends in the
stand-in's instructions drops the user name, password, query and fragment it may hold.

**Waiting.** Claude Code waits `MCP_TIMEOUT` (30 seconds by default) for a server to start, and the proxy takes up to 20
seconds of it for its first connection to a daemon. So `mcp` waits for a download until `MCP_TIMEOUT`/1000 − 22 seconds
after the launcher started, at least 0 and at most 60, which is 8 seconds by default, and then runs the build, the
previous build or the stand-in. Every wait is counted from the launcher's start, so the install.sh guard and the
download wait share one budget. Another command waits up to 100 seconds (Claude's Bash tool stops a command after 120
seconds by default), or as long as `mcp` when a previous build can run instead. A hook never waits and never downloads:
it runs after every edit and has a budget of its own.

**No SessionStart hook.** The MCP server starts the download itself, in every session, so no hook is needed for it.
A synchronous SessionStart hook would delay the first prompt, it would have to stay silent because its output goes
into Claude's context, and the order in which Claude Code starts plugin servers and SessionStart hooks is not
documented. One is worth adding only if a measurement shows that it starts the download earlier than the server.

**Previous build and cleanup.** While a new version downloads, the newest other verified build for the platform runs,
chosen by version number (a folder's time is when it was built, not its version), with one line on stderr. Every
release build uses the default state folder `~/.unilens`, like a build of `scripts/install.sh`, so the first session
on the new build stops the older daemon of a project and the old proxies reconnect to the new one. After an install
the worker keeps the current build and the newest other one, and removes the rest unless `ps -A -ww -o args=` shows a
process whose arguments contain the folder: the launcher execs a build by its full path, and the daemon starts from
`Environment.ProcessPath`. When `ps` fails, nothing is removed. A removal first renames the folder to `trash.<pid>`, so
no launcher sees half a build.

**Cooldown.** Automatic starts (`mcp` and other commands) start no worker while `last-failure` is younger than an
hour, names this `<version>-<rid>` and has the class `unusable`: a hash mismatch, an archive that does not unpack or
holds more than the build, no build for the platform, a build that does not run or reports another version. Another
download would fail the same way. Network failures have no cooldown, so an offline session retries at its next start;
a failure in the middle of the archive costs what was downloaded, because every try starts from the beginning. A new
plugin version is a new key and retries at once, and `unilens launcher fetch` ignores the cooldown. When the failure
means that the release build cannot run here (no build for the platform, a build that does not run or reports another
version), the messages advise a build of one's own (`UNILENS_RID=linux-musl-<arch> scripts/install.sh` on musl)
instead of another try.

**Trust.** The expected hash comes from the `SHA256SUMS` of the same release, over HTTPS. It catches truncation, a
broken proxy or CDN, and a wrong file under the right name. Authenticity rests on TLS to GitHub, on control of the
repository, and on release immutability, a required setting of the repository: once a release is published, its tag and
files cannot change, and GitHub attests them (`gh release verify-asset`). The Release workflow fails when
`gh release verify` finds no attestation of the release it published; the launcher does not check it. Users get new code
only when the plugin's version changes. Whoever can publish a release in the repository can also change the launcher, so
the launcher and the builds share one root of trust. No Developer ID signature or notarization is needed: the SDK signs
the apphost ad hoc, which Apple silicon accepts for files without a quarantine attribute, and neither curl nor the piped
unpack adds one. The Windows launcher and builds are not signed either, so Windows does not run them while Smart App
Control is on. The `curl.exe` of Windows adds no Mark of the Web, which SmartScreen checks.

**The stand-in.** Without an executable, `hook` exits 0 silently. Any other command writes one line `unilens: <problem>`
on stderr; `mcp` then serves as a stand-in MCP server written in `sh` until stdin closes, and the rest exit 127. The
stand-in answers `initialize` with the plugin's version as `serverInfo.version` and instructions for the state at that
moment (downloading, failed with the reason, or another problem) that send Claude to grep and Read meanwhile;
`tools/list` with one read-only tool, `workspace_status`, as `FallbackServer` has; `tools/call` with the state when it
is called (the megabytes so far, downloaded with a request to reconnect through `/mcp`, failed, or the problem); `ping`
with an empty result; any other request with error -32601; and a batch with one error -32600 whose id is null. It reads
the method and id only from the top level of a request, and a request whose id is not a number or a string gets no
answer, as a notification. Failing instead would make Claude Code skip the server in every project for 15 minutes (see
`unilens mcp`).

**Reserved commands.** The launcher handles `launcher` (diagnostics; it never downloads), `launcher fetch` (download
now; exit code 0, 1 or 2), `__fetch-worker` and, on Windows, `__fetch-starter` before any lookup. The executable must
never define commands with these names.

**The Windows launcher.** `bin/unilens.exe` is a port of the `sh` launcher (`src/Unilens.Launcher`) with the same
lookup, variables, budgets, lock, data folder, messages, cooldown and stand-in. It targets .NET Framework 4.8, which
Windows 10 and 11 include, so it needs nothing installed and no Git Bash. It is built deterministically with a pinned
compiler (the `Microsoft.Net.Compilers.Toolset` package, never the SDK's, which `global.json` lets roll forward) and
committed; CI rebuilds it and compares the bytes (`scripts/check-launcher-exe.ps1`). The SDK's code-style analyzers
follow the SDK's Roslyn: once that is newer than the pinned compiler, the compiler skips them with warning CS9057,
which the launcher's project does not treat as an error, so a newer SDK still builds the solution. Where it differs:

- **It runs the build as a child and waits.** Windows has no `exec`, and Claude Code ends the server or the hook when
  the launcher exits, also after it handed its standard handles to the build (measured, in the desktop app and the
  CLI). So the launcher creates the build with only its three standard handles inherited (an explicit handle list)
  and `UNILENS_LAUNCHER=1`, ignores Ctrl+C, which reaches the build too, and exits with the build's exit code. It
  stays alive for the whole session for the server and for each hook call. While it runs, `unilens.exe` in the plugin
  folder cannot be replaced or deleted, though it can be renamed. A build Windows refuses to start (such as under
  Smart App Control) gets the line `cannot start <path>: <error>`; `mcp` then serves the stand-in, the hook exits 0 and
  other commands exit 126.
- **Lookup.** `unilens.exe` on `PATH` is never this file or another launcher copy, recognized by the product name
  `Unilens launcher`. The install guard watches `%USERPROFILE%\.unilens\bin`; `mcp` waits for it at most 10 seconds and
  no longer than its download budget, the hook not at all.
- **The worker.** It runs as `__fetch-worker <pid> <plugin folder>`, started through a starter,
  `__fetch-starter <pid> <plugin folder>`, that creates it detached (no inherited handle, no console, a process group
  of its own, out of the job where the job allows it) and exits at once with 0 or the Win32 error, so the launcher
  knows whether the worker started; a failure is `cannot start the download: <reason>`. Both run from the copy
  `launcher\unilens.exe` in the data folder, since a download can outlive the session by many minutes and a program
  that runs from the plugin's folder keeps Claude Code from replacing that plugin version. When the copy is in use by
  another launcher version or cannot be made, they run from the plugin's folder.
- **Download and unpack.** `curl.exe` from `System32` (Windows 10 1803 and later), the SHA-256 in .NET, and
  `ZipArchive`. The archive must hold exactly the folder `unilens-X.Y.Z-<rid>/` of plain files and folders with
  `unilens.exe` in it: no `..`, no rooted name, no device name, no `:` stream and no link.
- **Cleanup** lists the image paths of running processes (`QueryFullProcessImageNameW`) instead of `ps`, and removes
  nothing when it cannot list them.

A marketplace added from a local folder loads the plugin in place, so changes apply at the next session or
`/reload-plugins`; a marketplace served from git loads a copy that changes only with `version` in
`plugin/.claude-plugin/plugin.json`, which is kept equal to the Unilens version. That version also names the release
the launcher downloads, so a version change reaches users only through a release: the `vX.Y.Z` tag is built,
published and verified on GitHub before `master` names the version ([development.md](development.md#making-a-release)).
`scripts/test-launcher.sh` tests the launcher's paths against fake releases, and `scripts/test-launcher.ps1` those of
the Windows launcher.

### Codex plugin

`.agents/plugins/marketplace.json` offers one entry per system shell. Install `unilens` from `plugin/`
on macOS and Linux, or `unilens-windows` from `plugin-windows/` on native Windows. Both expose the same
MCP server named `unilens`. Their `.codex-plugin/plugin.json` files select the entries under `codex/`.
This leaves Claude Code's default entry points intact. Each client has a separate download cache. Sessions
with the same project and Unilens state root share the daemon.

The MCP proxy needs the chat's working directory for project discovery. In CLI 0.159.0 a portable
plugin-relative command starts in the plugin cache. The Codex compatibility manifest preserves the chat
directory for a system command but has one command per server and no hook-style `PLUGIN_ROOT` expansion.
The macOS/Linux command uses `/bin/sh` to exec the launcher. Windows PowerShell starts the native launcher
with inherited standard handles so PowerShell's text pipeline never sees the protocol. Both resolve the
launcher from an absolute `$CODEX_HOME/plugins/cache/unilens/<entry>/<version>/` (default home `~/.codex`).
The cache layout is a Codex dependency. Check it with the real CLI after a change.

Both launchers use the same release archives as Claude Code. The Codex commands clear inherited Claude
data paths, and set `UNILENS_USE_RELEASE=1` because older local installs lack the patch hook. An explicit
`UNILENS_BIN` still takes precedence. The launcher can wait about 38 seconds of the 60-second MCP startup
budget for an initial download. Codex sessions use the project found at startup.

After review and trust, Codex sends a `PostToolUse` event for `apply_patch` to
`unilens hook codex-post-tool-use`. The C# handler reads `tool_input.command`, resolves added and
updated C# paths against the event's `cwd`, follows moves and drops deletions. It requests diagnostics
once per Unity project, including dependents. Both hook commands share the daemon client, 8-second
budget and 8,000-character context limit. Neither starts a daemon or a download.
Shell edits, deletions and incomplete checks need an explicit `get_diagnostics` call as described in the skill.

### Other commands

- `unilens status`: the daemons in `instances/`, each pinged over its socket (pid, version, state, uptime). A
  daemon that holds its lock without answering is `not answering`, or `stopping` when its instance file says so; an
  instance file whose lock is free is `stale`. A problem of the state root or the sockets (see Files) goes to stderr.
- `unilens stop [--all] [--project <path>]`: stops the daemon of the current (or given) project, or all, and
  waits until it has exited. A stale instance file is removed.
- `unilens call <tool> [<json arguments>] [--project <path>] [--timeout <seconds>]`: calls one tool through the
  daemon (starting it if needed) and prints its text; exit code 1 when the tool reports an error. A
  debugging aid and the simplest way to script Unilens.
- `unilens version`.
- `unilens __start-daemon --project <root>`: the hidden starter of The daemon on Windows.

On Windows, standard output and standard error are UTF-8 without a byte order mark when they are redirected (a pipe
or a file, as for the hook, the proxy and a captured `unilens call`), whatever the console's code page; output to a
console is left to the console. Windows PowerShell 5.1 in a console with an OEM code page decodes a native program's
output with that code page, so `[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)` is needed there to read
non-ASCII text.

## Project model (Unity)

`IProjectModelLoader` produces an immutable `ProjectModel` from disk; `UnityProjectLoader` implements it.
The workspace is built from the model, never from MSBuild: Unity writes legacy-format project files with
explicit file lists, which can be read as plain XML. This avoids MSBuild, its SDK resolution and its
failure modes.

### Reading Unity's project files

- The solution `<ProjectName>.sln` in the project root lists the current projects. Without it, every
  `*.csproj` in the root is used. Stale project files that the solution does not list are ignored.
- From each `.csproj`: `AssemblyName`, `LangVersion`, `DefineConstants`, `NoWarn`, `AllowUnsafeBlocks`,
  `Nullable`, `<Compile Include>`, `<Reference>` with `<HintPath>`, `<ProjectReference>` (by file name),
  `<Analyzer Include>` (Unity's source generators) and `<AdditionalFiles>`.
- Paths are relative to the project root; Unity may write `\` separators on any platform.

### Source projects and package projects

A project is a **package project** when every file it compiles lies under the project's `Library/` folder
(registry and git packages in `Library/PackageCache/`). Unilens references its compiled assembly
`Library/ScriptAssemblies/<AssemblyName>.dll` instead of loading its sources, which saves most of the memory.
If that assembly does not exist yet (Unity has not compiled it), the package is loaded from sources instead.
The setting `packages.loadAsSource` loads all packages from sources.

Every other project is a **source project** and Unilens loads its documents: code under `Assets/`, embedded
packages under `Packages/`, and local `file:` packages wherever they are on disk (they are code the team
edits). Unity's four predefined assemblies are always source projects, even without files.

Projects are also skipped, and `workspace_status` says why: a project the solution lists whose file is
missing, a `-testable` copy of a project that is also listed, a project with exactly the same files as another
(references to it are redirected to the one kept), a non-predefined project without files, and a package that
no source project references, directly or through other packages.

References to symbols declared in packages still resolve and can be searched for in source projects. Their
definitions point to the package assembly, with the package's source file when one can be found.

### Files Unity has not put into a project yet

A `.cs` file that no project lists (just created by an agent, or Unity has not regenerated the project files)
is assigned by Unity's own rules:

1. The nearest `.asmdef` in the file's folder or above decides, or an `.asmref` pointing to one. The assembly
   name in it selects the project.
2. Otherwise, by location: a file under `Assets/Plugins/`, `Assets/Standard Assets/` or `Assets/Pro Standard
   Assets/` goes to `Assembly-CSharp-firstpass`; a file in any `Editor` folder goes to the editor variant
   (`Assembly-CSharp-Editor` or `Assembly-CSharp-Editor-firstpass`); everything else goes to
   `Assembly-CSharp`.

When Unity later regenerates the project files, the file is already where they put it, so nothing moves.

A file the project files list goes where they say, also when it appears after the load (it was missing then, or a
branch switch brought it back): the rules above decide only for files no project file lists, as at a load. A file
whose assembly has no loaded project (an assembly definition added or renamed since Unity last wrote the project
files, which a branch switch causes often) is not loaded; the session keeps the set of such scripts up to date with
every sync (`ProjectSession.UnassignedSourceFiles`), `workspace_status` lists them under "Not loaded", the file tools
give that reason for one of them, and an answer that finds no symbol names the ones that may declare it. Only Unity
can load them for good, by writing their project files (see [unity.md](unity.md), "Stale project files").

### Git worktrees

Repositories ignore the `.sln` and `.csproj` files, so a linked worktree (`git worktree add`, which Claude Code and
Codex use for parallel sessions) has none until Unity opens the project there. When a Unity root has no project
files and lies in a linked worktree, `UnityProjectLoader` borrows those of the same project in another working tree
of the repository (`WorktreeProjectFiles`, `BorrowedFileMapping`):

- **Working trees** are read from the files git writes, without running git (`GitWorktrees`): the worktree's `.git`
  file names its administrative folder, whose `commondir` leads to the repository; the main checkout is the parent
  of a common directory named `.git` (none for a bare repository), and the other worktrees are listed in
  `<common dir>/worktrees/*/gitdir`. A worktree whose folder is gone is passed over. A main checkout, a plain clone,
  a submodule or a `--separate-git-dir` checkout never borrows.
- **The donor** is the first other working tree that holds the project at the same relative place (`Assets/` and
  `ProjectSettings/ProjectVersion.txt`) and has project files, preferring the same Unity version, then the main
  checkout, then the most recently generated files.
- **Paths are mapped.** A path under the donor's working tree goes to the same place in the worktree. A path under
  the donor's `Library/` goes to the worktree's own `Library/` file when that exists (the project was opened there
  once), else stays the donor's; compiled package assemblies are looked up the same way. Other paths (the Unity
  editor, a package outside the repository) stay. Both the given and the link-resolved spelling of the donor are
  recognized. A source file the worktree lacks is left out, never read from the donor; a referenced assembly or
  analyzer the worktree lacks falls back to the donor's. Scripts of the worktree that the borrowed files do not
  list are placed by Unity's rules (above); those whose assembly the borrowed files lack (an `.asmdef` only the
  worktree's branch has) are counted by `workspace_status` as not loaded.
- **Packages.** With a `Packages/packages-lock.json` in the worktree, the files of a package it does not lock are
  left out of every project (including files an `.asmref` of such a package adds to an assembly of `Assets/`), and a
  project left without files is skipped. A package both lock files pin differently (version or commit hash) is
  loaded as the donor has it, and `workspace_status` names it. The lock files are compared with each other, never
  with folder names: a git package with `?path=` gets a cache folder hash other than its commit.
- **The model** records the donor (`ProjectModel.Borrowed`), the folders whose project files matter
  (`ProjectFileFolders`: the donor's root while borrowing, every other working tree's root while none has any) and
  the scripts no project could take (`UnassignedSourceFiles`). The file watcher and the writes use them (see
  Workspace and changes).

The worktree's own project files always win: once Unity writes them, the next sync reloads from them.

### Options of a compilation

Only the unconditional property groups and the `Debug` one are read; a group whose condition names `Release`
is ignored. Parse options take `LangVersion`, the preprocessor symbols from `DefineConstants` and
`DocumentationMode.Parse`. Compilation options take a dynamically linked library, `AllowUnsafeBlocks`,
nullable context, warning level 4 and the `NoWarn` list (Unity writes bare numbers such as `0169`; they become
`CS0169`), plus `CS1701` and `CS1702` suppressed as the .NET SDK does. `.editorconfig` files apply through Roslyn's
analyzer configuration: every `.editorconfig` from the project root down (and above it up to `root = true`)
is added to every source project.

### Analyzers

Each source project gets:

- the analyzers and source generators its `.csproj` lists (Unity's source generators, so generated code
  exists for the compiler);
- **Microsoft.Unity.Analyzers**, bundled: Unity-specific diagnostics and suppressors (for example, Unity
  message methods are not reported as unused);
- **Microsoft.CodeAnalysis.CSharp.CodeStyle**, bundled: the `IDE` rules that `.editorconfig` code style
  settings drive. Their default severity is hidden, so they report only what the project raised;
- the extra analyzer assemblies listed in `unilens.json` (project rules).

Analyzer assemblies are loaded once per daemon and shared between projects, with one load context per folder: a
generator at a new path (a package or the editor upgraded while the daemon runs) runs its own code, not the
same-named assembly from the old path. On Windows each assembly is loaded from a copy of its bytes, read through the
shared readers (see Reads), not from its path: a load context that is not collectible keeps a file it loaded by path
mapped until the process ends, and Windows refuses to replace or delete a mapped file, so Unity could not update or
remove a package that ships an analyzer, and Unilens could not be reinstalled while a daemon runs. There
`Assembly.Location` is empty for analyzers; an analyzer that reads it gets no folder. Roslyn's own
`AnalyzerFileReference` still opens each file briefly (sharing reads only) when it first lists the analyzers. macOS
and Linux can replace and delete a mapped file, so assemblies load by path there.

## Workspace and changes

`ProjectSession` owns a Roslyn `Workspace` built from the model, plus the items below. It is a small private
subclass of `Workspace`, not `AdhocWorkspace` (sealed in Roslyn 5): it accepts every kind of change so that
`TryApplyChanges` can serve as the conflict check of writes, and only the session sets its solution.

- **Metadata reference cache.** One `MetadataReference` per assembly path and timestamp, shared by all
  projects (Unity's ~250 engine and framework assemblies appear in every project). After each model load the
  assemblies no project references any more are dropped, so an editor or package upgrade does not keep the old
  images in memory. Each image is read whole into memory through the shared readers and the file is closed, so no
  assembly file stays open or mapped. Reading while Unity writes can give a torn image: its identity then fails to
  read, and the previous reference stays until the next change. A `.xml` documentation file is read the same way,
  when a symbol's documentation is first asked for.
- **File watcher.** `FileSystemWatcher`s on `Assets/`, `Packages/` and `ProjectSettings/` (recursive), the
  project root (non-recursive, for `.sln` and `.csproj`), `Library/ScriptAssemblies/` (non-recursive) and
  `Library/` for the appearance of `ScriptAssemblies` only. A folder that does not exist yet (a fresh clone,
  `Library/` deleted) gets its watcher at the next sync after it appears, and the assemblies already in it are
  checked then. In a git worktree the folders of `ProjectModel.ProjectFileFolders` are watched too (non-recursive,
  for `.sln` and `.csproj`), and while borrowing also the donor's `Library/ScriptAssemblies/`: when Unity
  regenerates the donor's files the worktree reloads, and when it writes the worktree's own, the model switches to
  them; a folder newly watched has its files compared at once, since its events before the watch were missed. Events only mark paths dirty; nothing is applied from the watcher thread. A buffer overflow marks
  everything dirty. A folder's own Changed event is dropped: it reports the folder's metadata, which on Windows changes
  with every file created, deleted or renamed in it, and those files raise events of their own.
  - A watcher follows the folder it was created on, not its path. So a watched folder that its parent's watcher
    reports created, deleted or renamed (Unity deletes and creates `Library/ScriptAssemblies/` again) gets a new
    watcher at the next sync, which counts it as newly watched and compares its assemblies.
  - On Windows a watcher stops for good after any error but an overflow. One whose folder is gone at that moment is
    watched again once the folder exists; one that stopped on a folder that still exists (a share that refuses change
    notification) stays stopped after one warning and a full rescan, since a new one would fail the same way at every
    sync.
  - On Windows a watcher holds its folder open, and where a deleted folder lingers until its last handle closes,
    Unity could not create `Library/ScriptAssemblies/` again. So there `ScriptAssemblies` gets no watcher of its own:
    the watcher of `Library/` includes subfolders and keeps only the events of `ScriptAssemblies` and the files
    directly in it, and an overflow of it marks only the assemblies there. That also leaves `Library/` free to be
    renamed. macOS and Linux keep two non-recursive watchers, since inotify costs one watch per folder.
  - The watchers on the project root and `Assets/` keep the project folder, and every folder above it, from being
    renamed or moved on Windows while a daemon runs (`unilens stop` first); deleting them works.
- **Large batches.** A sync of at least 100 changed paths (a branch switch, a pull, a stash) also compares every
  script and assembly definition under `Assets/` and `Packages/`, every document and model file the workspace
  knows, and the scripts it could not place, with the disk. Such batches name folders as often as files, so this
  finds a script or an assembly definition the events left out; the comparison costs a scan of the scanned folders
  and a timestamp per file.
- **Sync before every request.** Each tool call first applies all dirty paths, then reads files it is about to
  answer about if their timestamp or size changed. A call that finds nothing dirty still waits while a sync or a
  write holds the session: a sync takes the dirty paths when it starts and sets its solution only when it ends, so
  a call sent next to the one applying a branch switch would otherwise answer from the files before it. Answers
  therefore never lag behind the disk, and there is no debounce delay. A path a tool names is synced only inside the project (or when it is a document of a local
  package outside it), and a folder is walked only under `Assets/` and `Packages/`, so a path such as `/` or
  `Library/` never walks a large tree while other requests wait. A sync that has started finishes even when its
  request is cancelled, and it is all or nothing: when it fails (a project file being written), the workspace and
  its bookkeeping stay as they were and the paths it took are marked dirty again for the next request.
- **Applying changes.** A changed `.cs` file replaces the document text; a new one is added (by the project
  files or Unity's rules); a deleted one is removed; a new folder is scanned for files. A changed `.csproj`,
  `.sln`, `.asmdef` or `.asmref` under `Assets/` or `Packages/` reloads the project model (reading the XML takes
  well under a second on a large project) and applies only its difference: projects, documents, references,
  defines, analyzers. So does a folder moved, copied or deleted with an assembly definition in it, which the
  file system reports as one event for the folder. The loader stamps each model file before it reads it, so a
  file Unity rewrites during a load still counts as changed afterwards. A changed assembly in
  `Library/ScriptAssemblies/` replaces that metadata reference; a package assembly that appears for the first
  time, or a referenced assembly that was missing at the load, reloads the model so the package switches from
  sources to the assembly or the reference is added. A changed `.editorconfig` replaces that analyzer
  configuration document, also when it changes together with the model. Every path is compared by timestamp
  and size, then by content, so echoed events cost nothing. The workspace is never rebuilt from scratch unless
  asked (`reload_workspace`); a reload runs on the session's lifetime, so a cancelled `reload_workspace` only
  stops waiting for it.
- **Warm-up.** After a load, every source project is compiled in the background and the errors are kept for
  `workspace_status`. A sync that reloads the model or adds, removes or changes at least 20 documents compiles them
  again (the previous run is cancelled), so the status does not report the errors of the files before a branch switch;
  after a smaller change the result is kept and marked as older than the files. The session counts the changes of its
  solution (load, sync, write) to tell.
- **Project ids.** A Roslyn project's id is derived from its name, the same in every session. Roslyn orders projects
  that do not depend on each other by their ids, and find references walks them in that order, so random ids made
  answers differ between daemons.
- **Writes.** One writer at a time (a lock) applies a new solution with `ProjectSession.ApplyChangesAsync`. A
  solution forked before the workspace last changed is rejected without writing anything (the agent runs the
  operation again), and so is a change to a file that changed on disk since the workspace read it, even when no
  request has synced it yet (the user saved it while the change was being prepared). Otherwise every changed
  document is written with its original encoding and byte order mark, with line endings from `end_of_line` (or
  the file's own dominant line ending when unset, and `\n` for a file without line breaks, never the platform's)
  and a final newline as `insert_final_newline` says (`false` removes it; unset keeps what the file had). A file
  without a byte order mark that is not valid UTF-8 (a legacy code page) is read and written as Latin-1, which
  keeps every byte the change does not touch; a character it cannot hold fails that file. A file is written to a
  temporary file next to it that then replaces it, so a failure never leaves it truncated. Windows refuses that
  replacement while another program has the file open (an editor, a scanner); after about 0.2 s of retries the file
  is then written in place, as an editor would. The written range is locked first and a shorter file cut before the
  one write, so that program's lock within the new text's range, or its mapped view of a file to shorten, fails the
  write before anything changes; a write that fails halfway keeps the new text in the temporary file, and the error
  names it. A reader at that moment gets the lock's error rather than a torn text. Moves and deletes take the `.meta` along (a script whose `.meta` cannot follow is moved
  back), and a moved script changes project when Unity's rules put it into another assembly. The workspace then
  holds exactly the written text, so the watcher event that follows is a no-op. A file that cannot be written,
  moved or deleted is reported and left as it was, on disk and in the workspace; the text of a document whose move
  was refused is never written to the move's target. While a git worktree borrows project
  files, a change that would write, create, move or delete any file (or its `.meta`) outside the worktree's project
  root, also through a symbolic link, or in another working tree of the repository nested in the root (a worktree
  made inside this one, which may be the donor, its `Library/` included), is refused as a whole before anything is
  written: the donor is never changed.
- **Reads.** Roslyn solutions are immutable, so any number of requests read the current snapshot at once.
- **Shared reads.** Every read of a project file (sources, project files, assets, `.meta` files, git files,
  `unilens.json`, package sources, assemblies and analyzers) goes through `SharedFiles`, which lets other programs read,
  write, rename and delete the file meanwhile (`FileShare.ReadWrite | FileShare.Delete`). On Windows a file that a
  process has open cannot be deleted, moved aside, replaced or rewritten unless that process shares it, and the .NET
  readers share reading only, so git, Unity or an editor would fail during a scan. With these readers deleting, moving
  aside, writing in place, `ReplaceFile` and a POSIX rename all succeed (measured); a save with `MoveFileEx` over an
  open file fails whatever the reader shares, so readers keep files open no longer than one read. A read cut short by
  a writer fails rather than give part of the file; a source file is then read again shortly.

## Unity asset index

`UnityAssetIndex` (feature `Features/Assets`) is built in the background once the workspace has loaded, and is
rebuilt after `reload_workspace` or a watcher overflow. Watcher events (created, changed, deleted, renamed files
and folders) are queued and applied before the next query. On a project with 11,000 assets it takes about
0.6 seconds alone and 2.5 seconds next to the warm-up compilation, and keeps about 11 MB.

- **Scope.** `Assets/`, `Packages/` and `ProjectSettings/`; names starting with `.` or ending in `~`,
  binary-serialized assets and code or media files are skipped. The GUIDs of package scripts are read from the
  `.meta` files in `Library/PackageCache/`, so package components such as `UnityEngine.UI.Image` are named. That
  folder is not watched: a change of `Packages/packages-lock.json` or `Library/ScriptAssemblies/` (a package update
  rewrites both) makes the next query compare the package folder names and read the GUIDs again when they changed.
- **Scan.** Each file is read in 1 MB chunks and searched for bytes, without parsing YAML: every GUID spelling
  (`guid: <32 hex>`, JSON `"guid"` and escaped JSON, `GUID:<32 hex>`), the file's own GUID in a `.meta`,
  `m_MethodName` values, AnimationEvent `functionName` values (clips and model import settings) and
  `[SerializeReference]` type records. Files are scanned in parallel.
- **Storage.** Compact per-file arrays plus reverse maps: GUID → files with counts, method name → files,
  AnimationEvent function → files, `[SerializeReference]` type → files, and GUID ↔ path. When several `.meta` files
  claim one GUID, all their paths are kept and the GUID maps to the first in ordinal order, so it maps back to the
  remaining asset when Unity gives a copy a new GUID.
- **Detailed queries** parse only the candidate files the index points to, in parallel, with a cache cleared on
  rebuild: components with their GameObject paths (through `m_Father`, and through stripped prefab-instance
  objects), prefab instances and variants that bring a script with their prefab (following `m_SourcePrefab`,
  at most 48 levels and 4,000 files), serialized values and `m_Modifications` overrides of a field, persistent
  UnityEvent calls filtered by `m_TargetAssemblyTypeName` or target script, and `[SerializeReference]` records. A
  prefab instance is named by the `m_Name` override of its source's root GameObject (for a variant, the id its root
  has in the variant), never by an override that renames a child.

The contract is `IUnityAssetIndex` in the core, so the refactorings use it without depending on how it is
built. The core registers `NullUnityAssetIndex` (state `Unavailable`, empty answers); the assets module replaces
it with `UnityAssetIndex` and registers the same instance as an `IUnilensBackgroundTask`. The daemon starts
every background task after the workspace starts loading and cancels it at shutdown. With
`"assets": {"enabled": false}` the index stays in the `Disabled` state.

## Features and tools

Each feature is a folder under `src/Unilens.Core/Features/<Feature>/` with a service that does the work on a
solution snapshot, and a tool class in `src/Unilens/Tools/<Feature>Tools.cs` that adapts it to MCP. Tools are
discovered by attribute; services register themselves through `IUnilensModule`, discovered by reflection, so
adding a feature touches no shared file.

- A tool class is `[McpServerToolType]`; each tool is an instance method with
  `[McpServerTool(Name = "snake_case")]` and `[Description]`, returning `string` or `Task<string>`. The
  constructor receives services from the daemon's container (`ProjectSession`, `SymbolResolver`,
  `IUnityAssetIndex`, the feature's own services). A new instance serves each call.
- A tool starts with `ToolSupport.PrepareAsync(session, paths, cancellationToken)`, which waits for the load and
  syncs the files the tool reads; when the result is not ready it returns `NotReadyMessage` as its answer.
- Expected conditions (unknown symbol, file outside the project) are text results built with `TextReport` and
  `SymbolResolver.FormatFailure`, never exceptions.
- Lists whose members are equal in rank (the candidates of an ambiguous name, suggestions) are ordered by the
  declarations (file and position, assembly, documentation id), never by the order of documents in a project, which
  changes when a file is removed and added again.
- `find_references` adds the uses Roslyn's single walk misses across reference profiles (`CrossProfileReferences`).
  Unity compiles runtime assemblies against `netstandard.dll` and editor assemblies against `mscorlib.dll` with a
  `netstandard` facade, so a framework member (`IReadOnlyCollection<T>.Count`) is a different symbol in each. A
  project that does not depend on the searched symbol's project found the uses of its own profile's member only when
  a project bridging both profiles was walked first. For each framework member the symbol implements or overrides (or
  the symbol itself, when it comes from an assembly), such projects are searched for their own counterpart, found by
  documentation id; symbols that implement nothing from an assembly cost nothing more.

| Feature | Tools |
|---|---|
| Workspace | `workspace_status`, `reload_workspace` |
| Navigation | `find_symbol`, `go_to_definition`, `find_references`, `find_implementations`, `call_hierarchy`, `symbol_info`, `file_outline` |
| Diagnostics | `get_diagnostics` |
| Refactoring | `rename_symbol`, `safe_delete`, `organize_usings`, `format_document` |
| Unity assets | `find_asset_references`, `find_serialized_field_usages` |

The full reference with parameters and examples is in [tools.md](tools.md).

### Addressing a symbol

Agents know names better than columns, so every symbol parameter accepts:

- a name: `GameplaySystem`, `GameplaySystem.RunTurnAsync`, `PD.TanksClash.Gameplay.GameplaySystem.RunTurnAsync`;
- a documentation comment id for an exact overload: `M:PD.Foo.Bar(System.Int32)`;
- a place in a file: `file` + `line`, with `column` or with the identifier `name` on that line; with neither,
  the symbol declared on that line (a method rather than its parameters).

`SymbolResolver` turns a `SymbolQuery` into a `SymbolResolution`: `Found`, `Ambiguous` (the candidates, which
tools list with their ids instead of guessing) or `NotFound` (a message and similar names). Names are matched
case-sensitively against source declarations first, then against referenced assemblies (package and engine
assemblies) through the containing type. A name may carry generic arity (`Pool<T>`, ``Pool`1``) and a
parameter list (`TakeDamage(int, string)`, with C# keywords or CLR names; parameter modifiers, names and default
values are accepted as `SymbolFormat` prints them, and a written `ref`, `out` or `in` must match the parameter's ref
kind); constructors are `Type.Type`,
`Type..ctor` or `Type.#ctor`. `X.X` first reads as a type `X` in a namespace `X`, and as a constructor only when
no such type exists or `kind` is `constructor`. `SymbolFormat` gives the signature, qualified name, documentation id, kind and
location of a symbol for output.

### Output conventions

- Plain text, one result per line: `Assets/Scripts/Foo.cs:42:13  <line text>`.
- Paths relative to the project root, forward slashes, 1-based lines and columns.
- Paths in arguments may be relative to the project root or absolute (`PathUtilities.ToFullPath`). On Windows they
  may also use the spellings of Git Bash, WSL and Cygwin (`/c/Users/…`, `/mnt/c/Users/…`, `/cygdrive/c/Users/…`), `\\?\`, 8.3 short names, either
  slash and any case; a path starting with a single `\` lies on the drive of the folder it is relative to, not the
  current drive. The same rule applies to `--project`, the hook's `file_path` and `cwd`, and the paths in git's
  worktree files; `CLAUDE_PROJECT_DIR` gets the Git Bash and WSL conversion. `/C:/…` and `/cygdrive/c/…` are not
  converted.
- Every list has a limit (parameter `limit`, sensible default) and ends with `… and N more` when cut.
- Errors are results, not exceptions: an unknown symbol returns a short explanation and candidates, a name that
  differs only in case first and types before members.
- Tool arguments are checked against the tool's input schema before the SDK binds them (`ToolArguments`, a call-tool
  filter): a missing required argument or one of the wrong JSON type gets an error that names it and lists the
  parameters, instead of the SDK's "An error occurred invoking". Blank strings count as absent arguments
  (`SymbolQuery.FromArguments`).

## Diagnostics

`get_diagnostics` (feature `Features/Diagnostics`) runs the compiler and the analyzers of each project on the
file's document with Roslyn's `CompilationWithAnalyzers`, with the project's analyzer options, so
`.editorconfig` severities, `NoWarn` and `#pragma` apply. One `CompilationWithAnalyzers` is cached per project
while its compilation is unchanged.

- **Suppressors on compiler diagnostics.** Diagnostic suppressors (Unity's, for example) normally see only
  analyzer diagnostics. To let them suppress compiler diagnostics too (CS8618 for a field set in `Awake`),
  Unilens adds Roslyn's internal `CSharpCompilerDiagnosticAnalyzer`, created by reflection. If a Roslyn version
  renames it, Unilens logs a warning and reports compiler diagnostics without suppressors.
- **Dependents.** `PublicSurface` reads a file's declarations from syntax only (types, member signatures,
  accessibility, constants, enum members, namespaces, global usings, the attributes that change how other files
  compile: `Obsolete`, `AttributeUsage`, `Conditional`, `[assembly: InternalsVisibleTo]`) and compares them with
  the surface cached at the last check, or with the previous solution's text for a file not checked before.
  Changed names select candidate documents in the file's project and the projects that depend on it, by the
  identifiers they contain (cached per syntax tree with the tree's type and member declarations), so removed and
  renamed declarations are caught too. The names are widened from those declarations first: an interface or
  abstract member, or a base list, adds every type deriving from the type at any depth; a changed or removed
  constructor, operator, conversion, indexer or base list adds the members whose signature names the type, so a
  file that reaches its values through `new(…)` or `var` is found. A first check widens nothing and leaves
  namespaces and friend assemblies out. Candidates are compiled for errors in parallel within the time budget:
  files left by an earlier check first, then the own project.
- **Scopes.** File scope reports per-document diagnostics; project and solution scope use the whole compilation,
  which adds the few warnings Roslyn reports only there (CS0169, CS0414, CS0649).

## Unity-aware refactoring

The refactorings (feature `Features/Refactoring`) run Roslyn's `Renamer` and syntax edits on a solution
snapshot, check the result for new compiler errors, and write it with `ProjectSession.ApplyChangesAsync`. The
change list in a result pairs tokens of the old and new text when their counts match (renames, formatting) and
falls back to a line diff otherwise. `organize_usings` and `format_document` (feature `Features/Formatting`)
use the compiler's unused-using diagnostics in every project that compiles a file and Roslyn's formatter with
the file's `.editorconfig`. Without `end_of_line`, the formatter writes the line breaks it creates or rewrites with
the platform's line ending (`\r\n` on Windows), so they are changed to the file's one line ending (`\n` when it has
none) before the change list is made; otherwise a preview would point at the line before each changed one. A file that
mixes line endings is left to the writer.


- **Renaming a type** whose file is named after it renames the file and its `.meta` together, so the GUID and
  every asset reference survive; a change of case alone is a move too (through a temporary name on a
  case-insensitive disk). Renaming a member never renames a file. A class that assets store by
  `[SerializeReference]` gets `[MovedFrom(true, sourceClassName: "Old")]` and a warning with those assets; so does
  such a class nested in the renamed type, whose stored name `Outer/Inner` changes with it.
- **Renaming a serialized field** adds `[FormerlySerializedAs("oldName")]` (or
  `[field: FormerlySerializedAs("<Old>k__BackingField")]` for an auto-property backing field) and lists the
  assets that hold its data, for a field of a `[Serializable]` type inside the scripts that hold the type. Its
  using never goes into an `#if` branch the field is not in.
- **Renaming a method** warns when assets call it by name (`m_MethodName`), when AnimationEvents call a function of
  its name (a `MonoBehaviour` method of any access; matched by name, since the clip names no class) and when it is
  a Unity message (`Update`, `OnEnable`…), which Unity finds by name; a property warns when assets call its setter
  (`set_X`).
- **Inactive `#if` branches.** The workspace compiles the editor's defines, so code under other defines
  (`UNITY_IOS`, `!UNITY_EDITOR`) is disabled text that Roslyn never binds. A rename warns about the old name there
  and safe delete refuses without `force` while that code names the symbol (both matched by name);
  `organize_usings` keeps the usings it may need.
- **Conflicts.** A rename is refused when it causes new compiler errors in the changed documents or the
  documents that mention the new name, or when an identifier that already had the new name would refer to
  something else.
- **Safe delete** refuses while code uses the symbol, and while assets use a script (even with `force`). Asset
  data of a field (of a `[Serializable]` class also its `[SerializeReference]` records and those of its subclasses),
  UnityEvent calls (of a method or a property setter), AnimationEvents calling a method's name,
  `[SerializeReference]` data, Unity messages, Unity entry points with no code reference (`[RuntimeInitializeOnLoadMethod]`, `[MenuItem]`,
  `[InitializeOnLoad]`, `AssetPostprocessor`…) and enum members whose deletion renumbers the members after them
  refuse it unless `force` is given. It deletes the `.meta` with a file left without declarations, code in
  inactive branches, global usings and extern aliases.
- **Waiting for the index.** A refactoring waits up to 30 seconds for an index that is still being built; when
  the index is off or failed, the result says that assets were not checked, and a Unity script is not deleted
  without `force`.

## Timeouts and limits

- A tool waits up to 120 seconds for the initial load, then answers with the load progress.
- `get_diagnostics` for dependents has a time budget (default 5 seconds) and reports the files it skipped; such an
  answer does not start with `No diagnostics`, so the hook shows it. It checks dependents only when the file's
  public surface changed since the last check, keeps the previous surface when the check did not finish, checks
  the files it did not reach first on the next call (also after a first check, which has no surface to keep), and
  checks dependent files that failed again on every call until they compile. In solution scope `timeBudgetMs` skips the projects after the first once it is spent.
- The asset tools wait up to 60 seconds for the asset index, the refactorings up to 30 seconds.
- The Claude Code hook has a budget of 8 seconds in all.
- Output stays well under Claude Code's default limit of 25,000 tokens; lists are cut with a note.

## Repository layout

```
src/Unilens.Core/          Roslyn, project model, workspace, features (no MCP dependency)
  Projects/                ProjectModel, IProjectModelLoader, Unity loader and assembly rules
  Workspace/               ProjectSession, watcher, references, analyzers, writer
  Symbols/                 symbol addressing (SymbolQuery, SymbolResolver) and display (SymbolFormat)
  Unity/                   Unity rules on symbols (serialized fields, messages) and .meta files
  Output/                  TextReport: compact text output of tools
  Assets/                  IUnityAssetIndex contract and the empty default
  Instances/               daemon identity and instance files
  Modules/                 IUnilensModule, IUnilensBackgroundTask, service registration
  Features/<Feature>/      feature services: Navigation, Diagnostics, Refactoring, Formatting, Assets
src/Unilens/               the `unilens` executable: commands, daemon, proxy, hook, MCP tools
src/Unilens.Launcher/      the Windows launcher (.NET Framework 4.8), built into the committed plugin/bin/unilens.exe
tests/Unilens.Core.Tests/  tests on small Unity-like fixture projects (Fixtures/, Infrastructure/FixtureProject),
                           Integration/ for services composed as the daemon composes them, and Daemon/ and Proxy/
                           for the daemon client and the stdio proxy against fake daemon sockets
plugin/                    shared launchers and Claude Code entry points
plugin/.codex-plugin/      Codex manifest selecting the entry points under plugin/codex/
plugin/codex/              Codex MCP adapter, patch hook and skill
plugin-windows/            native Windows Codex entry and a copy of the shared launcher, metadata and skill
.agents/plugins/           Codex marketplace
.claude-plugin/            Claude Code marketplace
.github/workflows/         ci.yml: tests, launcher tests, package and install, shellcheck on every push, on macOS,
                           Linux and Windows; release.yml: a vX.Y.Z tag builds, publishes and verifies the release
                           archives
.github/dependabot.yml     monthly updates of the pinned actions
scripts/install.sh         self-contained Release build installed into ~/.unilens/bin
scripts/install.ps1        the same on Windows, into %USERPROFILE%\.unilens\bin
scripts/package.sh         the release archive of one platform in dist/, installed with check-install.sh
scripts/package.ps1        the zip of one Windows platform in dist\, installed with check-install.ps1
scripts/check-install.sh   installs a release through the launcher in a scratch environment and runs it
scripts/check-install.ps1  the same with the Windows launcher
scripts/check-release.sh   versions, repository, tag and CHANGELOG section of a release; its release notes
scripts/test-launcher.sh   the sh launcher against fake releases served from 127.0.0.1
scripts/test-launcher.ps1  the Windows launcher against fake releases served from 127.0.0.1 and file://
scripts/check-launcher-exe.ps1  rebuilds the Windows launcher and compares it with plugin/bin/unilens.exe
scripts/test-codex.cs      tests the Codex plugin against a local release
THIRD-PARTY-NOTICES.md     licenses of the components in a release archive
docs/                      this documentation
```

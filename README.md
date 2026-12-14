# Unilens

Unilens is a C# code intelligence server for Unity projects, with plugins for Codex and Claude Code. It
loads a Unity project into Roslyn, the C# compiler, keeps it in memory, follows every change on disk, and
answers over the [Model Context Protocol](https://modelcontextprotocol.io) (MCP): where a symbol is declared
and used, what implements an interface, who calls a method, which errors a file has, how to rename or delete
a symbol safely, and which scenes, prefabs and assets use a script or a serialized field.

## Why

An agent that works on a Unity project with text search and whole-file reads guesses. It confuses a field with
a local of the same name, misses calls through an interface, renames a serialized field and silently loses the
data in every prefab, and learns about a compile error only when someone opens Unity. Unilens gives it what an
IDE gives a person:

- **Exact answers from the compiler.** References, implementations, call trees and diagnostics come from Roslyn
  with the project loaded the way Unity compiles it: the same assemblies, defines, `.asmdef` rules, source
  generators and analyzers.
- **One shared daemon per project.** The project loads once (a few seconds for 2,800 files) in a background
  daemon that every agent session in that folder shares. Later calls take a fraction of a second.
- **No restarts.** Edited, added, moved and deleted scripts, project files Unity regenerates, recompiled package
  assemblies and `.editorconfig` changes are applied before every answer. Unity can be closed, compiling or in
  Play Mode.
- **Diagnostics after edits.** Codex and Claude Code hooks report warnings and errors in edited C# files
  and errors they cause in other files. A clean edit adds nothing to the context.
- **Unity awareness.** Unilens reads `.meta` files and text-serialized scenes, prefabs and assets. A rename
  keeps a script's GUID, adds `[FormerlySerializedAs]` to serialized fields and warns about UnityEvents and
  AnimationEvents that call a method by name; a safe delete refuses while a prefab still uses the script.
- **Compact output.** Plain text with `path:line:col`, relative paths and limits, sized for an agent's context.

## Requirements

- macOS, Linux or Windows. Both plugins download the same self-contained .NET build for your platform
  from this repository's GitHub releases ([What the plugin downloads and runs](#what-the-plugin-downloads-and-runs)).
  Release builds exist for:
  - macOS 15 or later, on Apple silicon or Intel;
  - Linux on x64 or Arm64 with glibc 2.27 or later. There is no release build for musl (Alpine); build from source
    there with `UNILENS_RID=linux-musl-x64 scripts/install.sh` (or `linux-musl-arm64`);
  - Windows 10 (version 1903 or later) or 11, on x64 or Arm64.

  These are the limits of .NET 10, which every build carries: its
  [list of supported OS versions](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md) names
  macOS 15, 26 and 27 on Arm64 and x64, and glibc 2.27 (that of Ubuntu 18.04) for Linux on Arm64 and x64. Unilens is
  developed and tested on macOS (Apple silicon) and Windows 11 (x64).
- For Codex, use a local chat in the app or CLI with plugin and hook support (tested with CLI 0.159.0).
  The plugin uses the system shell on macOS and Linux and Windows PowerShell on native Windows.
- For Claude Code, use 2.1.139 or later for exec-form hooks. On Windows, use 2.1.301 or later to start the
  plugin's command as `unilens.exe` (checked with the CLI 2.1.337 and the desktop app's 2.1.335).
- The plugin downloads with `curl`, and checks and unpacks with `sha256sum`, `shasum` or `openssl`, `gzip` and `tar`.
  macOS has what it needs; on Linux, install `curl` if it is missing. On Windows the plugin's launcher,
  `unilens.exe`, uses the `curl.exe` and the .NET Framework 4.8 that Windows 10 (from version 1903) and 11 include;
  it needs no Git Bash.
- On Windows: the builds are not signed, so Windows does not run them while Smart App Control is on.
- To build from source: the .NET SDK named in `global.json` (11.0.100 or newer). The build is self-contained, so
  running it needs no .NET installation.
- A Unity project whose IDE package (Rider, Visual Studio or Visual Studio Code) writes the `.sln` and `.csproj`
  files: in Unity, **Preferences → External Tools → Regenerate project files**. A fresh clone has none until Unity
  opens it; until then Unilens says that no C# is loaded, and it loads the files when they appear. A git worktree
  of a project whose main checkout (or another worktree) has them works without opening Unity there: Unilens
  borrows those files, mapped to the worktree ([Git worktrees](docs/unity.md#git-worktrees)). Asset features need text serialization (Unity's default, **Project Settings → Editor → Asset
  Serialization: Force Text**).

## Install

### Codex

Add the marketplace in a terminal with the same Codex profile as the app or CLI you use.

```sh
codex plugin marketplace add Aleshmandr/unilens
```

Install **one** entry for the OS running the Codex process. Both provide the same `unilens` tools.

| Codex runs on | Install |
|---|---|
| macOS, Linux or inside WSL | `codex plugin add unilens@unilens` |
| Native Windows | `codex plugin add unilens-windows@unilens` |

For a local checkout, run `codex plugin marketplace add "$PWD"` from the repository root in place of
the first command. The marketplace contains both the skill and the MCP server. A separate
`codex mcp add` entry for `unilens` can override the plugin's server.

1. Review and trust the Unilens hook in the CLI's `/hooks` or the app's **Settings → Hooks**.
   [Codex may request a new review after an update](https://developers.openai.com/codex/hooks/).
2. Start a new local chat in the Unity project. Ask Codex to call Unilens's `workspace_status` and show
   the project root. Check the path before making changes. Start another chat when switching projects.
3. Codex receives diagnostics after `apply_patch` adds, edits or moves C# files. The hook needs a running
   project daemon and never downloads anything itself. For shell edits and deletions the
   [skill](plugin/codex/skills/unilens/SKILL.md) asks Codex to call `get_diagnostics` explicitly.

If only `workspace_status` is available, check its message. A large first download can outlast startup.
Open a new chat when it finishes. If the server failed to start, check the selected OS entry and
use an absolute path for a custom `CODEX_HOME`. Codex prefers the matching release to an older
local installation because the patch hook needs Unilens 0.2.0 or later.

### Claude Code

```bash
claude plugin marketplace add Aleshmandr/unilens
claude plugin install unilens@unilens --scope user
```

Then start a new Claude Code session, or run `/reload-plugins` in an open one. In its first session the plugin
downloads the Unilens build of its version for your platform, about 40 MB, once. When that takes longer than about 8
seconds, the session starts without the Unilens tools and the download continues in the background. Unilens's
`workspace_status` tool says when it has finished; then reconnect `plugin:unilens:unilens` in `/mcp`, or start a new
session, to get the tools.

To use a build of your own instead, see [Build from source](#build-from-source).

## Update

For Codex, run `codex plugin marketplace upgrade unilens` for a Git marketplace. Repeat the
[install command for your OS](#codex) and start a new local chat.

For Claude Code, run

```bash
claude plugin marketplace update unilens
claude plugin update unilens@unilens
```

The new version loads in the next session, or after `/reload-plugins`. By default Claude Code updates only
Anthropic's own marketplaces by itself; to have it update this one, turn on auto-update for `unilens` in `/plugin` →
Marketplaces. The first session of a new version downloads its build; until that is installed, the previous build
runs.

## What the plugin downloads and runs

- **What.** The plugin's launcher, [`plugin/bin/unilens`](plugin/bin/unilens), a readable `sh` script, downloads
  `unilens-<version>-<platform>.tar.gz` (about 40 MB) and `SHA256SUMS` from the GitHub release `v<version>` of this
  repository. `<version>` is the plugin's version, and `<platform>` is `osx-arm64`, `osx-x64`, `linux-x64` or
  `linux-arm64`. On Windows the launcher is `plugin/bin/unilens.exe`, built from
  [`src/Unilens.Launcher`](src/Unilens.Launcher), and the file is `unilens-<version>-<platform>.zip` for `win-x64` or
  `win-arm64`. The files come from `github.com`, which redirects to `release-assets.githubusercontent.com`. curl may
  use only HTTPS, also for redirects, and reads your `~/.curlrc` (a proxy, a CA bundle).
- **When.** While no build of the plugin's version is installed: when a session starts the MCP server, or when Claude
  runs `unilens` in its shell. The edit hook never downloads. A failed download starts again from the beginning at
  the next start, or, after an unusable download, at the first start an hour later. The download runs in the
  background. Claude Code waits about 8 seconds, Codex about 38 seconds and a `unilens` command in Claude's
  shell up to 100 seconds.
- **Checks.** `SHA256SUMS` is fetched first, and the archive must match its line; nothing is unpacked or run before
  that. The archive must hold one folder of plain files, and its `unilens version` must print the plugin's version.
  The build goes into `plugins/data/<id>/builds/unilens-<version>-<platform>/` under the client's
  home folder (`~/.codex` or `~/.claude`, about 100 MB per installed build). The ID is `unilens-unilens`
  or, for native Windows Codex, `unilens-windows-unilens`. The plugin keeps the
  current build and the newest previous one, and never deletes a build that a process still runs from.
- **Integrity.** This repository publishes its releases as immutable releases: GitHub then locks the tag and files
  of a release and attests them, and the Release workflow fails when `gh release verify` finds no attestation. The
  launcher does not check the attestation. The checksum comes from the same release, so it catches a broken,
  truncated or replaced download; the trust rests on HTTPS to GitHub and on this repository. To check an archive
  yourself: `gh release verify-asset v<version> unilens-<version>-<platform>.tar.gz -R Aleshmandr/unilens` (`.zip` for
  Windows).
- **What runs.** From that folder: the MCP server of each session (`unilens mcp`), one daemon per Unity
  project, which exits 30 minutes after its last session, the edit hook, and `unilens` when Claude runs it in its
  shell. The daemon loads the project's own analyzers and source generators, as Unity does.
- **Network.** Unilens itself opens no network connection: the server, the hook and `unilens call` talk to the daemon
  through a Unix domain socket, on Windows too. Only the launcher's download uses the network.
- **Opting out.** Set `UNILENS_BIN` to an absolute executable path to use your own build in either client.
  Claude Code also looks in `~/.unilens/bin` (`%USERPROFILE%\.unilens\bin` on Windows) and on `PATH`.
  Codex sets `UNILENS_USE_RELEASE=1` to skip those two locations.
  `UNILENS_DOWNLOAD=0` turns downloads off.
  `UNILENS_RELEASE_URL` replaces `https://github.com/Aleshmandr/unilens/releases/download` with a mirror (`https://`)
  or a folder (`file://`) with the same `v<version>/` layout. Set these variables in the client's environment, for example
  in the `env` object of `~/.claude/settings.json`.
- **Uninstall.** In Codex, use `codex plugin remove unilens@unilens` (native Windows
  `codex plugin remove unilens-windows@unilens`), then `codex plugin marketplace remove unilens`.
  In Claude Code, `claude plugin uninstall unilens@unilens` also deletes the plugin's data folder with its builds.
  Stop the daemons first with `unilens stop --all`, which Claude can run in its shell. `~/.unilens`, with the daemons'
  state and logs, stays; delete it by hand.

`unilens launcher` in Claude's shell shows which build runs and the state of the download, and
`unilens launcher fetch` downloads now ([details](plugin/README.md#finding-the-executable)). When a `unilens` of your
own comes earlier on `PATH`, `unilens` there is that executable, which has no `launcher` command.

## Build from source

Building needs the .NET SDK named in `global.json`. Claude Code finds the local install automatically.
In Codex, point `UNILENS_BIN` at the installed executable before starting the client.

```bash
git clone https://github.com/Aleshmandr/unilens.git Unilens
cd Unilens
scripts/install.sh
claude plugin marketplace add "$PWD"
claude plugin install unilens@unilens --scope user
```

`scripts/install.sh` publishes a self-contained Release build for this machine into `~/.unilens/bin` (set
`UNILENS_INSTALL_DIR` for another folder), stops running daemons of the previous install, and prints the commands
that connect it to Claude Code. For Codex, use the [local checkout instructions](#codex).
Run the install script again after pulling server changes. The install folder is replaced as a whole, so it must be a
folder of its own: the script refuses a folder that holds other files, such as `~/.local/bin`. To have `unilens` on
`PATH`, link it there instead (`ln -sf ~/.unilens/bin/unilens ~/.local/bin/unilens`).

The last two commands add the checkout as the marketplace, so the plugin loads from the checkout. With the plugin
already installed from GitHub, leave them out: the plugin runs `~/.unilens/bin/unilens` before any release build.

Check the install:

```bash
~/.unilens/bin/unilens version
cd /path/to/UnityProject && ~/.unilens/bin/unilens call workspace_status
```

The archive of a release also works without building: unpack it into a folder of its own and point `UNILENS_BIN`, or
a registration by hand, at its `unilens`. On macOS, an archive downloaded in a browser is quarantined, unpacking
copies the quarantine to the files, and Gatekeeper then blocks the executable, which has only an ad-hoc signature:
run `xattr -dr com.apple.quarantine <folder>` first. The plugin's own downloads are not quarantined.

### Windows

In PowerShell, with the .NET SDK named in `global.json` (Git Bash is not needed):

```powershell
git clone https://github.com/Aleshmandr/unilens.git Unilens
cd Unilens
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\install.ps1
claude plugin marketplace add "$PWD"
claude plugin install unilens@unilens --scope user
```

`scripts\install.ps1` publishes a self-contained build into `%USERPROFILE%\.unilens\bin` (set `UNILENS_INSTALL_DIR`
for another folder) and prints the commands that connect it to Claude Code, as `install.sh` does. Windows PowerShell
runs scripts only with an execution policy that allows them, hence `-ExecutionPolicy Bypass`.

- Close the Claude Code sessions that use Unilens before you run it again: Windows cannot replace the folder while a
  session runs `unilens.exe` from it. The script then names the processes and stops without changing anything.
- Close them also before `git pull` in a checkout added as the marketplace, hidden sessions of the desktop app
  included: Windows does not let git replace `plugin\bin\unilens.exe` while a session runs it, and the pull stops
  halfway (`unable to unlink old 'plugin/bin/unilens.exe'`). To recover, close the sessions, run
  `git reset --hard '@{u}'` (it discards local changes in the checkout) and run `install.ps1` again.
- The builds are not signed. When Smart App Control is on, Windows does not run them, and the script says so.

Check the install with `& "$env:USERPROFILE\.unilens\bin\unilens.exe" version`.

## Claude Code plugin

The plugin in [`plugin/`](plugin/README.md) is the recommended way to use Unilens with Claude Code. Install it once
for your user ([Install](#install)), and it works in every Unity project: no setup per project, and nothing to write
into a project's `CLAUDE.md` or `AGENTS.md`. Start a new session (or run `/reload-plugins`) after installing it. It
brings:

- **The MCP server.** Claude Code starts it in every session. In a Unity project it serves the project that contains
  the session's folder, or the only Unity project in its subfolders two levels down (a repository with the game in
  `client/Game/`), and its server instructions tell Claude when to use which tool: the compiler's answers instead of
  grep, `rename_symbol` and `safe_delete` instead of edits by hand, a diagnostics check before finishing. It also
  starts the project's daemon right away, which loads the project (a few seconds, and about 1 GB of memory for a
  large project) and stays until `daemon.idleTimeout` (30 minutes) after the last session of that project closes.
  When the session moves into another Unity project (`/cd`, a git worktree it enters), the server serves that one
  from the next tool call (Claude Code 2.1.292 or later). Outside Unity projects the server sends no instructions and has one tool, `workspace_status`, which says why it
  serves nothing. It does the same, with instructions that tell Claude to use grep and Read, when the daemon cannot
  be started. While no build is available (its download is still running or failed), the plugin's launcher serves a
  stand-in with only `workspace_status`, which says why and how far the download is, and instructions that tell
  Claude to use grep and Read meanwhile. A server that fails to start would be skipped by Claude Code for 15 minutes
  in every project.
- **Diagnostics after every edit.** A `PostToolUse` hook after Edit and Write of a `.cs` file asks the project's
  daemon for the file's errors and warnings and for errors in the files that use what it declares. When there are
  any, Claude sees them right after the edit, and so does a note when not every such file could be checked within
  the hook's time budget. When the file and the files that use it are clean, outside Unity projects and while no
  daemon runs for the project, it prints nothing. With a running daemon it takes 0.2 to 0.7 seconds.
- **A skill** with the details: which tool answers which question, how to address a symbol, how to preview a
  refactoring. Its one-line description is in every session's context; its text loads when Claude works on C# in
  a Unity project.
- **`unilens` in Claude's shell**, so Claude can look up code in another Unity project, such as a reference project
  next to this one: `unilens call find_symbol '{"query": "Player"}' --project ../OtherGame`.

The plugin's launcher runs the first of:

1. `$UNILENS_BIN`, when it is set;
2. `~/.unilens/bin/unilens`, the build of `scripts/install.sh` (`%USERPROFILE%\.unilens\bin\unilens.exe` from
   `scripts\install.ps1` on Windows; while the script replaces that folder, the launcher waits up to 10 seconds for it
   and never downloads instead);
3. `unilens` on `PATH`, other than a copy of the launcher;
4. the release build of the plugin's version in the plugin's data folder;
5. that build, downloaded now;
6. the newest other release build in the data folder, until the download has finished.

`UNILENS_USE_RELEASE=1` skips steps 2 and 3. [plugin/README.md](plugin/README.md#finding-the-executable) has the
details. For another install folder, set `UNILENS_BIN` to the executable in the environment of Claude Code, for
example in the `env` object of `~/.claude/settings.json` (for a development build, also `UNILENS_HOME` to a folder of
its own, so that it does not share daemons with the installed build). With the marketplace added from a checkout,
the plugin loads from the checkout, so `git pull` and `scripts/install.sh` update both. To turn it off in one project,
run `claude plugin disable unilens@unilens --scope local` there.

Use either the plugin or the registration by hand below, not both: with both, two servers start and the hook runs
twice. `scripts/install.sh` (and `install.ps1`) warns when it finds a registration by hand in your user configuration
(`~/.claude.json` and `~/.claude/settings.json`); it does not look into projects' `.mcp.json` and
`.claude/settings*.json` files.

### Registration by hand

For Claude Code without plugins, register the MCP server once for your user:

```bash
claude mcp add --transport stdio --scope user unilens -- ~/.unilens/bin/unilens mcp
```

For diagnostics after every edit, add a `PostToolUse` hook to `~/.claude/settings.json` (merge it into an existing
`hooks` object), with the full path to the binary:

```json
{
  "hooks": {
    "PostToolUse": [
      {
        "matcher": "Edit|Write|MultiEdit",
        "hooks": [
          { "type": "command", "command": "\"/Users/you/.unilens/bin/unilens\" hook claude-post-tool-use", "timeout": 30 }
        ]
      }
    ]
  }
}
```

On Windows, give the hook in exec form (Claude Code 2.1.139 or later), which runs the executable without a shell:

```json
{ "type": "command", "command": "C:\\Users\\you\\.unilens\\bin\\unilens.exe", "args": ["hook", "claude-post-tool-use"], "timeout": 30 }
```

`scripts\install.ps1` prints both commands with your paths. The server and the hook then work as in the plugin,
without the skill and without `unilens` in Claude's shell.

## Other MCP clients

Any MCP client that starts stdio servers can use Unilens. Start `unilens mcp` with the Unity project, a folder
inside it, or a folder with one Unity project in its subfolders two levels down as the working directory:

```json
{
  "mcpServers": {
    "unilens": { "command": "/Users/you/.unilens/bin/unilens", "args": ["mcp"] }
  }
}
```

The plugins supply hooks for Codex and Claude Code. In other clients, ask the agent to call `get_diagnostics` with
`includeDependents: true` after editing a file.

## A quick tour

| Tool | What it answers |
|---|---|
| `workspace_status`, `reload_workspace` | What is loaded; a full reload when needed |
| `find_symbol` | Declarations by name or part of it (`GSys` finds `GameplaySystem`) |
| `go_to_definition` | Where a symbol is declared, including package sources |
| `find_references` | Every use in code, grouped by file, with writes and event subscriptions marked |
| `find_implementations` | Implementations, derived types and overrides |
| `call_hierarchy` | Incoming and outgoing calls as a tree |
| `symbol_info` | Signature, docs, base types, serialized fields, script GUID |
| `file_outline` | The members of a file with their lines |
| `get_diagnostics` | Compiler and analyzer diagnostics of a file, its dependents, a project or the solution, also as another build target compiles them (`#if UNITY_IOS`) |
| `rename_symbol` | Unity-aware rename with preview |
| `safe_delete` | Delete a type or member only when neither code nor assets use it |
| `organize_usings`, `format_document` | Unused usings and formatting by `.editorconfig` |
| `find_asset_references` | Scenes, prefabs and assets that use a script, an asset or a method |
| `find_serialized_field_usages` | Assets that store a value of a serialized field, prefab overrides included |

A few calls from the command line, the same way an agent calls them:

```bash
unilens call find_references '{"symbol": "EntityHealth"}'
unilens call call_hierarchy '{"symbol": "GameplaySystem.StartGameplayAsync", "depth": 2}'
unilens call rename_symbol '{"symbol": "TankEffects.driveSound", "newName": "engineDriveSound", "preview": true}'
unilens call find_asset_references '{"target": "PD.TanksClash.Gameplay.VehicleScope"}'
```

[docs/tools.md](docs/tools.md) describes every tool with its parameters and real output.

## Configuration

Unilens needs no configuration. It follows the project's `.editorconfig` for diagnostic severities, code style
and formatting, and reads an optional `unilens.json` in the project root for its own settings (packages from
sources, extra analyzers, daemon idle timeout, asset index). See
[docs/configuration.md](docs/configuration.md).

Other commands: `unilens status` lists running daemons, `unilens stop` stops the current project's daemon
(`--all` for every one), and each daemon logs to `~/.unilens/logs/<id>.log`.

## How it works

`unilens mcp` is a thin stdio proxy. It finds the Unity project root, starts a detached daemon for it if none
runs, and forwards MCP messages over a local socket; if the daemon goes away it starts a new one and replays
the handshake, so the client keeps its server. The daemon reads Unity's project files as plain XML (no MSBuild),
builds a Roslyn workspace, watches the project folders, and builds an index of asset GUIDs in the background.
It exits after 30 minutes without connections.

- [docs/architecture.md](docs/architecture.md): the design of record.
- [docs/unity.md](docs/unity.md): how a Unity project is read, which projects are loaded from sources, and how
  changes are followed.
- [docs/development.md](docs/development.md): building, testing and debugging Unilens.

## Limitations

- Unilens sees what Unity writes to disk. It takes assemblies, defines and references from the `.sln` and
  `.csproj` files Unity's IDE package generates, so they must exist; scripts they do not list yet are placed by
  Unity's assembly rules until Unity regenerates them.
- In a git worktree Unity has not opened, the borrowed project files describe the other working tree's branch: an
  assembly only the worktree's branch has (a new `.asmdef`) is not loaded until Unity writes the worktree's own
  files, defines and references are the other branch's, and a package pinned at another version there is loaded as
  that branch has it (`workspace_status` names such packages). The refactoring tools write only inside the worktree.
- Registry and git packages are referenced as the assemblies Unity compiled into `Library/ScriptAssemblies`, not
  loaded as code, unless `packages.loadAsSource` is set. Their symbols resolve and can be searched for, but
  references inside package code are not found.
- Binary-serialized assets are not indexed, and neither are references made by code (`Resources.Load`,
  Addressables keys, names in strings).
- Diagnostics of a single file leave out the few warnings the compiler reports only for a whole assembly
  (CS0169, CS0414, CS0649); project scope includes them.
- The dependents check after an edit finds candidate files by name and has a time budget (5 seconds by
  default). It does not follow breakage further than the files that name a changed declaration.
- No automatic code fixes yet (`fix_diagnostics`).
- On Windows, while a daemon runs for a project, the project folder and the folders above it cannot be renamed or
  moved: run `unilens stop` first. Unity can still update packages and recompile meanwhile.
- One daemon per project uses about 1 GB of memory on a project with 2,800 files.

## License

[MIT](LICENSE)

# Unilens plugin for Claude Code

This folder is a Claude Code plugin that connects Claude to [Unilens](../README.md), a Roslyn-based C# code
intelligence server for Unity projects. Installed once at user scope, it works in every Unity project, with nothing
to set up per project and nothing to write into a project's `CLAUDE.md` or `AGENTS.md`.

| File | What it does |
|---|---|
| `.claude-plugin/plugin.json` | The plugin manifest. Its `version` names the Unilens release the launcher downloads, and its `repository` the GitHub repository that publishes it. |
| `bin/unilens` | A POSIX `sh` launcher (mode 755, first line `#!/bin/sh`) that finds or downloads the Unilens executable and replaces itself with it (`exec`). Under Git Bash, MSYS2 and Cygwin it hands over to `bin/unilens.exe` at once. |
| `bin/unilens.exe` | The launcher on Windows, the same in C# on .NET Framework 4.8, built from [`src/Unilens.Launcher`](../src/Unilens.Launcher). It runs the executable as its child and waits for it. |
| `.mcp.json` | Registers the MCP server `unilens`: `"command": "${CLAUDE_PLUGIN_ROOT}/bin/unilens"` without an extension, `"args": ["mcp"]`. macOS and Linux run `bin/unilens` by its `#!/bin/sh` line; Windows runs `bin/unilens.exe`. |
| `hooks/hooks.json` | A `PostToolUse` hook on `Edit`, `Write` and `MultiEdit` in exec form (`command` and `args`, no shell) that runs the same command with `hook claude-post-tool-use`: compiler errors of an edited `.cs` file reach Claude right after the edit. |
| `skills/unilens/SKILL.md` | A skill with the details: which tool answers which question, how to address symbols, how to preview refactorings, how to look up another Unity project. |

The marketplace that lists the plugin is `.claude-plugin/marketplace.json` at the repository root (marketplace
`unilens`, plugin `unilens`).

## Install

```bash
claude plugin marketplace add Aleshmandr/unilens
claude plugin install unilens@unilens --scope user
```

Start a new session, or run `/reload-plugins` in an open one. Local sessions of the Claude desktop app read the same
user settings, so the plugin is there too. The plugin needs no .NET: in its first session it downloads the Unilens
build of its version for your platform ([What the plugin downloads and runs](#what-the-plugin-downloads-and-runs)).
Release builds exist for macOS 15 or later (Apple silicon and Intel), for Linux on x64 and Arm64 with glibc 2.27
or later, and for Windows 10 and 11 on x64 and Arm64. The Windows builds are not signed, so Windows does
not run them while Smart App Control is on.

The plugin needs Claude Code 2.1.139 or later, which runs a hook in exec form. On Windows it needs 2.1.301 or later,
which starts the extensionless command of `.mcp.json` and `hooks.json` as `bin/unilens.exe`; it was checked with the
CLI 2.1.337 and the desktop app's 2.1.335. An older version ignores the hook's `args` and runs the launcher without
arguments after every edit; the launcher then prints one usage line and exits 0.

To update, run `claude plugin marketplace update unilens` and `claude plugin update unilens@unilens`, then start a new
session. By default Claude Code updates only Anthropic's own marketplaces by itself; auto-update for `unilens` can be
turned on in `/plugin` → Marketplaces.

To use a build of your own, run `scripts/install.sh` in a checkout of the repository (`scripts\install.ps1` on
Windows): it builds Unilens into `~/.unilens/bin`, which the launcher runs before any release build. Run it again
after every pull: the server, its instructions, project discovery and the hook are in the executable, not in this
folder, so a plugin newer than the installed executable describes tools the executable may not have. To load the
plugin from the checkout as well, add the checkout as the marketplace instead of GitHub:

```bash
claude plugin marketplace add /path/to/Unilens
claude plugin install unilens@unilens --scope user
```

Do not combine the plugin with a registration by hand (`claude mcp add … unilens` and a `unilens hook` entry in
`~/.claude/settings.json`): with both, two servers start and the hook runs twice. Remove those first.
`scripts/install.sh` says when it finds them in `~/.claude.json` or `~/.claude/settings.json`; it does not look into
a project's `.mcp.json` or `.claude/settings*.json`.

## What the plugin downloads and runs

- **What.** The launcher, [`bin/unilens`](bin/unilens), a readable `sh` script, downloads
  `unilens-<version>-<platform>.tar.gz` (about 40 MB) and `SHA256SUMS` from the GitHub release `v<version>` of the
  repository in `plugin.json`, https://github.com/Aleshmandr/unilens. `<version>` is the plugin's version, and
  `<platform>` is `osx-arm64`, `osx-x64`, `linux-x64` or `linux-arm64`. On Windows, [`bin/unilens.exe`](bin/unilens.exe)
  downloads `unilens-<version>-<platform>.zip` for `win-x64` or `win-arm64` with the `curl.exe` of Windows. The files
  come from `github.com`, which redirects to `release-assets.githubusercontent.com`. curl may use only HTTPS, also for
  redirects, and reads your `~/.curlrc` (a proxy, a CA bundle).
- **When.** While no build of the plugin's version is installed: when a session starts the MCP server, or when Claude
  runs `unilens` in its shell. The edit hook never downloads. A failed download starts again from the beginning at
  the next start, or, after an unusable download, at the first start an hour later. The download runs in the
  background; a session waits for it about 8 seconds, a `unilens` command in Claude's shell up to 100 seconds.
- **Checks.** `SHA256SUMS` is fetched first, and the archive must match its line; nothing is unpacked or run before
  that. The archive must hold one folder of plain files, and its `unilens version` must print the plugin's version.
  The build then goes into the plugin's data folder,
  `~/.claude/plugins/data/unilens-unilens/builds/unilens-<version>-<platform>/` (about 100 MB). The plugin keeps the
  current build and the newest previous one, and never deletes a build that a process still runs from.
- **Integrity.** The repository publishes its releases as immutable releases: GitHub then locks the tag and files of
  a release and attests them, and the Release workflow fails when `gh release verify` finds no attestation. The
  launcher does not check the attestation. The checksum comes from the same release, so it catches a broken,
  truncated or replaced download; the trust rests on HTTPS to GitHub and on the repository. To check an archive
  yourself: `gh release verify-asset v<version> unilens-<version>-<platform>.tar.gz -R Aleshmandr/unilens` (`.zip` for
  Windows).
- **What runs.** From that folder: the MCP server of every Claude Code session (`unilens mcp`), one daemon per Unity
  project, which exits 30 minutes after its last session, the edit hook, and `unilens` when Claude runs it in its
  shell. The daemon loads the project's own analyzers and source generators, as Unity does.
- **Network.** Unilens itself opens no network connection: the server, the hook and `unilens call` talk to the daemon
  through a Unix domain socket, on Windows too. Only the launcher's download uses the network.
- **Opting out.** A build of your own takes precedence, and while one is found nothing is downloaded: `UNILENS_BIN`,
  `~/.unilens/bin` from `scripts/install.sh` (`%USERPROFILE%\.unilens\bin` from `scripts\install.ps1`), or `unilens`
  on `PATH`. `UNILENS_DOWNLOAD=0` turns downloads off.
  `UNILENS_RELEASE_URL` replaces `https://github.com/Aleshmandr/unilens/releases/download` with a mirror (`https://`)
  or a folder (`file://`) with the same `v<version>/` layout. Set them in the environment of Claude Code, for example
  in the `env` object of `~/.claude/settings.json`.
- **Uninstall.** `claude plugin uninstall unilens@unilens` also deletes the plugin's data folder with its builds.
  Stop the daemons first with `unilens stop --all`, which Claude can run in its shell. `~/.unilens`, with the daemons'
  state and logs, stays; delete it by hand.

## Finding the executable

The launcher runs the first of:

1. `$UNILENS_BIN`, when it is set. It must be the executable; anything else is an error, not a reason to look further.
2. `~/.unilens/bin/unilens`, where `scripts/install.sh` installs (`%USERPROFILE%\.unilens\bin\unilens.exe` from
   `scripts\install.ps1` on Windows). The script moves that folder to `bin.old`, copies
   the new build into `bin`, marks it with `.unilens-install` and removes `bin.old`. While either folder exists without
   a complete build, the launcher waits for it until 10 seconds after it started, the MCP server no longer than it
   would wait for a download (the hook and `unilens launcher` do not wait). When the build is still incomplete, it
   tries `PATH` but downloads nothing.
3. `unilens` on `PATH`, never a copy of the launcher, such as the `bin/unilens` of another plugin version: a file
   that contains the word `__fetch-worker` is a launcher, and on Windows a `unilens.exe` whose product name is
   `Unilens launcher`.
4. The release build of the plugin's version in the data folder, `builds/unilens-<version>-<platform>/`, which the
   download marks with `.unilens-download`.
5. A download of that build, unless a hook runs, downloads are turned off, or a cooldown applies (below).
6. The newest other release build in the data folder, by version number, until the download has finished. The
   launcher then writes `unilens: running Unilens A until Unilens B is installed` on standard error, or
   `unilens: running Unilens A; Unilens B is not downloaded, because UNILENS_DOWNLOAD=0`.

`UNILENS_USE_RELEASE=1` skips steps 2 and 3, to try the release path on a computer that has a build of its own.

**The data folder** is `CLAUDE_PLUGIN_DATA`, which Claude Code sets for the MCP server and the hook:
`~/.claude/plugins/data/unilens-unilens`, kept across plugin updates. Claude's Bash tool does not set it; there the
launcher derives the folder from its own path. In the plugin cache,
`<plugins>/cache/unilens/unilens/<version>/bin/unilens` gives `<plugins>/data/unilens-unilens`. In a marketplace added
from a local folder, such as this checkout, the plugin runs from that folder; when `.claude-plugin/marketplace.json`
is next to the plugin's folder, the launcher takes the plugin's and the marketplace's names from the two manifests:
`~/.claude/plugins/data/<plugin>-<marketplace>`, under `CLAUDE_CONFIG_DIR` instead of `~/.claude` when that is set.
Run from anywhere else without `CLAUDE_PLUGIN_DATA`, it has no data folder and no release build. The folder holds
`builds/`, while a download runs `lock/` and `tmp.<pid>/`, and after a failed one `last-failure`.

**The platform** comes from `uname`: Darwin gives `osx`, Linux `linux`, `arm64` or `aarch64` gives `arm64`, `x86_64`
or `amd64` gives `x64`. Linux is `linux-musl`, for which no release build is published, when
`getconf GNU_LIBC_VERSION` fails and `ldd --version` names musl or `/lib/ld-musl-*` exists; a glibc system with
Debian's `musl` package installed stays `linux`. A shell under Rosetta still gets `osx-arm64`. On Windows,
`bin/unilens.exe` takes `win-x64` or `win-arm64` from the native processor (`IsWow64Process2`), since it may itself run
as emulated x64 on Arm64. Other systems have no release build: the hook stays silent, and the server serves the
stand-in below.

**The download** runs in a worker process detached in a session of its own, so neither a session that stops waiting nor
a kill of the command's process group stops it. The worker holds the folder `lock` in the data folder, so sessions that
start together download once; a lock whose owner has died, or is older than 30 minutes, is taken over, also by a command
that waits on it, and the download starts again from the beginning. The worker needs about 300 MB free there. It fetches
`SHA256SUMS` and the archive with curl (retries only within the first minute; an attempt takes at most 2 minutes for
`SHA256SUMS` and 25 for the archive, so it ends before its lock counts as old; it gives up when slower than 1 KB/s for a
minute), checks the hash, tests and lists the archive, unpacks it through a pipe, refuses anything but one folder
`unilens-<version>-<platform>/` of plain files and folders with the executable in it, runs `unilens version`, writes the
marker and moves the build into `builds/`. Then it removes the builds other than this one and the newest previous one,
unless `ps` shows a process running from them; without `ps` it removes nothing.

**How long a command waits** for the download, counted from the launcher's start:

- the MCP server (`unilens mcp`) waits `MCP_TIMEOUT`/1000 − 22 seconds, at least 0 and at most 60, which is 8 seconds
  with Claude Code's default `MCP_TIMEOUT` of 30,000 ms: Claude Code waits `MCP_TIMEOUT` for a server to start, and the
  server needs up to 20 seconds of it to reach its daemon;
- any other command waits up to 100 seconds (the default time limit of Claude's Bash tool is 120 seconds), or as
  long as the server when a previous release build can run instead;
- the hook never waits and never downloads.

**Failures** are recorded in `last-failure` with a fixed phrase as the reason; no text from the network reaches a
message, and a release URL is shown without the user name, password, query and fragment it may hold. A network
failure (offline, a refused connection, an HTTP error, a version not published yet, a TLS error) is tried again at the
next start. A download that turned out unusable (a hash that does not match, an archive that does not unpack or holds
more than the build, no build for the platform, a build that does not run or reports another version) is not
downloaded again automatically for an hour; a new plugin version, or `unilens launcher fetch`, tries at once. Every
try downloads the files again from the beginning. When the build cannot run here (no build for the platform, or one
that does not run or reports another version), the messages point to a build of your own instead of another try.

**Without an executable**, a hook exits 0 and says nothing, so it never stands in the way of an edit. Any other
command writes one line `unilens: <problem>` on standard error; `mcp` then serves as a stand-in MCP server, and every
other command exits 127. The stand-in answers `initialize` with instructions that say why Unilens has no tools in
this session (its build is downloading, could not be installed and why, or another problem) and tell Claude to use
grep and Read meanwhile. `tools/list` gets one tool, `workspace_status`, whose answer is the state when it is called:
still downloading (with the megabytes received so far), downloaded (reconnect `plugin:unilens:unilens` in `/mcp` or
start a new session), failed with the reason, or the problem. `ping` gets an empty result, any other request an
error, and a batch one error. The launcher does not simply fail, because Claude Code skips a plugin's server in every
project for 15 minutes after it once closed before answering, even when the cause is gone in the meantime.

**`unilens launcher`** prints the plugin's version and folder, the platform, the executable that runs and its source
(`UNILENS_BIN`, `~/.unilens/bin`, `PATH`, `release build`, `previous release build` or `none`), the release URL, the
data folder, the state of this version's release build (installed, downloading, failed with its age and reason, or
not downloaded) and the problem, if any. It never downloads. **`unilens launcher fetch`** downloads now, also within
the hour after an unusable download, and waits up to 100 seconds. Its exit code is 0 when the build is installed, 1
when the download failed or is still running (it continues in the background), and 2 when no release build applies
here: a build of your own runs, the platform has none, downloads are turned off, there is no data folder, or the
release URL is not valid. In Claude's shell `unilens` is the launcher, so both work there; the Unilens executable
has no command of that name. When a folder of yours that comes earlier on `PATH` holds a `unilens`, such as
`~/.unilens/bin` or a link to it, `unilens` there is your executable: run the launcher by its path instead, for
example `sh ~/.claude/plugins/cache/unilens/unilens/<version>/bin/unilens launcher`.

| Variable | Effect |
|---|---|
| `UNILENS_BIN` | The executable to run (on Windows an `.exe`, such as `unilens.exe`); nothing else is tried. |
| `UNILENS_USE_RELEASE=1` | Skips `~/.unilens/bin` and `PATH`. |
| `UNILENS_DOWNLOAD=0` | Never download. An installed release build, or a previous one, still runs. |
| `UNILENS_RELEASE_URL` | Replaces `<repository>/releases/download`: `https://…`, `file://…` (a folder with `v<version>/` in it), or `http://` to `127.0.0.1`, `localhost` or `[::1]`. Redirects may lead only to `https://`. Messages show it without a user name, password, query or fragment. |
| `UNILENS_RID` | The platform of the release build, instead of the detected one, for example `osx-x64` for the Intel build under Rosetta, or `linux-x64` where the detection takes glibc for musl. |
| `CLAUDE_PLUGIN_DATA` | Set by Claude Code for the server and the hook: the data folder. |
| `MCP_TIMEOUT` | Claude Code's start limit for a server, in milliseconds. When the launcher sees it, the server's wait follows from it; unset, the wait is 8 seconds. |

Set `UNILENS_BIN` for another install folder or a development build in the environment of Claude Code, for example in
the `env` object of `~/.claude/settings.json`; for a development build, also set `UNILENS_HOME` to a folder of its own,
so that it neither talks to nor replaces the installed build's daemons. A release build uses the default
`~/.unilens`, like a build of `scripts/install.sh`: one daemon per project, and a client of a newer version replaces
the daemon of an older one.

The configuration starts the launcher by its full path, `${CLAUDE_PLUGIN_ROOT}/bin/unilens`, so it does not depend on
`PATH` (the desktop app and the CLI often lack `~/.unilens/bin` there). On macOS and Linux it depends on the launcher's
executable bit instead: `bin/unilens` must keep mode 100755 in git, and a home folder mounted `noexec` keeps it from
starting, so that Claude Code skips the server for 15 minutes. Claude Code also puts the plugin's `bin/` folder on the
`PATH` of Claude's Bash tool, after the user's own folders, so Claude can run
`unilens call <tool> '<json>' --project <path>` in any session.

On Windows the Bash tool runs Git Bash, where `unilens` is the `sh` launcher even with `unilens.exe` next to it. When
`uname -s` gives `MINGW*`, `MSYS*` or `CYGWIN*`, the `sh` launcher therefore runs
`exec "<its folder>/unilens.exe" "$@"` before anything else; Git Bash passes a JSON argument whole, and Unilens reads
`--project /c/…` as `C:\…`. Use the Bash tool for `unilens call` on Windows: Windows PowerShell 5.1 drops the quotes
inside a JSON argument. Run with no arguments, both launchers print one usage line and exit 0, with no lookup, wait or
download.

**On Windows** `bin/unilens.exe` follows the steps above with `%USERPROFILE%\.unilens` and the data folder under
`%USERPROFILE%\.claude`, with these differences:

- Windows has no `exec`, and Claude Code ends the server or the hook when the launcher exits. So the launcher runs the
  executable as its child with its own standard handles, waits for it and exits with its exit code. It stays alive
  for the whole session for the server and for each hook call. While it runs, `bin/unilens.exe` cannot be replaced or
  deleted: close the sessions before `git pull` in a checkout used as the marketplace.
- The download worker runs from a copy of the launcher in the data folder, `launcher\unilens.exe`, so a download that
  outlives the session does not hold the plugin's folder. A short-lived starter (`__fetch-starter`) starts it detached.
- It downloads with the `curl.exe` of Windows (Windows 10 1803 and later), checks the SHA-256 itself and unpacks the
  zip itself; the zip must hold one folder of plain files with `unilens.exe` in it.
- It removes old builds unless a running process has its executable in them, and nothing when it cannot list the
  processes.
- When Windows refuses to start the build (Smart App Control, for example), it says so: `unilens: cannot start
  <path>: <error>`. The server then serves the stand-in, the hook exits 0, and other commands exit 126.

## What happens in a project

- The MCP server starts in every session. It looks for the project from the session's folder (`CLAUDE_PROJECT_DIR`;
  the current folder for other clients): the Unity project that contains it, or else the only Unity project in its
  subfolders two levels down. It never searches below a home folder.
- In a Unity project, the server starts a background daemon for it as soon as the session starts, whether or not
  Claude calls a tool. The daemon loads the project once (a few seconds, and about 1 GB of memory for a large
  project), serves every Claude session in that project and exits 30 minutes after the last one closes. The server's
  instructions, which Claude Code puts into Claude's context, name the project root and say when to use which tool;
  for C# outside the root, such as other folders of the repository, they send Claude to grep and Read.
- A fresh clone has no `.sln` or `.csproj` files until Unity opens it. There the instructions say that no C# is
  loaded, the code tools answer the same instead of finding nothing, and the hook stays silent. Once Unity writes
  the files, the daemon loads them by itself; a new session gets the full instructions.
- A git worktree (such as one Claude Code makes in `.claude/worktrees/`) has none either, but needs no Unity: the
  daemon of the worktree borrows the project files of the main checkout or another worktree, mapped to the worktree,
  and the refactoring tools write only inside it. A session working in the worktree gets the worktree's project
  even when it was started from the main checkout. The main checkout's daemon ignores worktrees inside it.
- When the session moves to another folder (`/cd`, a git worktree it enters) in Claude Code 2.1.292 or later, the next
  tool call is answered by the Unity project of that folder: the server starts its daemon when none runs, and the result starts with a note that
  names the project and carries its instructions. A folder in no single project keeps the project served before.
- When the daemon cannot be started or reached within 20 seconds, the server stays connected with only
  `workspace_status`, which names the daemon's log, and instructions that send Claude to grep and Read. A tool call
  tries again 30 seconds after the last try; reconnecting the server with `/mcp` tries at once.
- Outside a Unity project, or with several projects below the session's folder, the server sends no instructions and
  serves only `workspace_status`, which says that no project was found or lists the projects. Such a session pays one
  small idle process, one tool name and the skill's one-line description. Once the session moves into a Unity
  project, the server serves it (Claude Code 2.1.292 or later).
- The hook checks the project of the edited file, found from the file. It never starts a daemon: while none runs for
  that project, it stays silent.
- To turn the plugin off in one project, run `claude plugin disable unilens@unilens --scope local` in it; this writes
  `.claude/settings.local.json` there.

## Changing the plugin

A marketplace added from a local folder, such as this checkout, loads the plugin from the folder itself: a change
takes effect in the next session or after `/reload-plugins`, without reinstalling. Claude Code still records a copy
under `~/.claude/plugins/cache/` at install, and a marketplace served from git loads that copy: there a change reaches
users only when `version` in `.claude-plugin/plugin.json` changes. Keep that version equal to the Unilens version in
`Directory.Build.props`. It also names the release the launcher downloads, so a version change ships only through a
release ([Packaging and releases](../docs/development.md#packaging-and-releases)): the tag first, `master` after a
green Release run. A new install takes the plugin files of `master` with the version they name, so a change in
`plugin/` that needs a newer executable goes into the release commit, together with the version change.

Test a change of the launcher with `scripts/test-launcher.sh /bin/sh` and `scripts/test-launcher.sh /bin/dash`; keep
`bin/unilens` at mode 100755 with `#!/bin/sh` as its first line, which CI checks. After a change of
`src/Unilens.Launcher`, rebuild `bin/unilens.exe` with `scripts\check-launcher-exe.ps1 -Update`, test it with
`scripts\test-launcher.ps1` and commit it with the source. Check the manifests with
`claude plugin validate ./plugin --strict` and `claude plugin validate . --strict` from the repository root.
[docs/development.md](../docs/development.md#the-claude-code-plugin) describes how to try the plugin without touching
your own Claude Code configuration.

# Development

How to build, test, run and debug Unilens, and how to add a feature. Read [architecture.md](architecture.md)
first: it is the design of record. The coding conventions are in [AGENTS.md](../AGENTS.md).

## Build and test

```bash
dotnet build Unilens.slnx
dotnet test Unilens.slnx
```

- The SDK is pinned by `global.json` (11.0.100 or newer, rolling forward to later major versions). The
  projects target .NET 10 and roll forward to newer runtimes.
- Warnings are errors, and `.editorconfig` code style is enforced in the build.
- Package versions live only in `Directory.Packages.props`.
- Tests use xunit v3 on Microsoft.Testing.Platform. The whole suite runs in under 10 seconds. To run part of
  it:

```bash
dotnet test --project tests/Unilens.Core.Tests -- --filter-class "Unilens.Tests.Features.Navigation.SymbolSearchTests"
dotnet test --project tests/Unilens.Core.Tests -- --filter-method "*Rename*"
```

### Fixtures

Tests run against small Unity-like projects in `tests/Unilens.Core.Tests/Fixtures/`: an `Assets/` folder,
`ProjectSettings/ProjectVersion.txt`, generated-style `.sln` and `.csproj` files, `.meta` files and YAML
assets. `FixtureProject.Create(name)` copies one to a temporary folder, compiles the `UnityEngine` and
`UnityEditor` stubs from `Fixtures/Stubs/` and every `Library/PackageCache` package into assemblies, and
deletes the copy when disposed. The framework references come from `Basic.Reference.Assemblies.NetStandard21`,
so no Unity installation is needed.

| Fixture | Used for |
|---|---|
| `BasicProject` | The foundation: project loading, workspace, symbol addressing, plus the integration tests |
| `NavigationProject` | Partial types, inheritance chains, linked files, a package with sources |
| `DiagnosticsProject` | Severities from `.editorconfig`, suppressors, dependents across two assemblies |
| `RefactoringProject` | Rename, safe delete, organize usings and formatting |
| `AssetsProject` | Scenes, prefabs, variants, overrides, `[SerializeReference]`, uss and shadergraph |

Rules:

- Tests change only the temporary copy. Add files to a fixture rather than edit existing ones: other tests pin
  counts (for example, `Assembly-CSharp` of `BasicProject` has 6 documents).
- Fixture files keep their bytes exactly (`.gitattributes` marks them `-text`): line endings and byte order
  marks are under test.
- Folders whose names start with `.` are not copied to the test output by MSBuild, so a fixture cannot contain
  one.

`tests/Unilens.Core.Tests/Integration/` composes the services as the daemon does (`AddUnilens` with every
module, background tasks started) for behaviour that crosses features, such as refactorings over the real asset
index.

### Timeouts

Tests that can hang (on pipes, sockets, processes or the file watcher) carry an xunit timeout from
`Infrastructure/TestTimeouts.cs`: `Connection` (60 seconds) for servers, the proxy and the daemon client, `Watcher`
(5 minutes) for a fixture that loads and a watcher that must see a change. A test past its timeout fails alone and the
run goes on. The analyzer rule xUnit1069 is an error here: a test with a timeout must pass
`TestContext.Current.CancellationToken` on, or it cannot be stopped. CI also bounds the whole run on Windows with
`dotnet test Unilens.slnx --timeout 20m`, so a hang outside a timed test ends the run with a report instead of at the
job's limit.

### Windows

The same commands build and test on Windows, in PowerShell or Git Bash. `Unilens.slnx` includes the Windows launcher,
`src/Unilens.Launcher` (.NET Framework 4.8 from reference assemblies, so it builds on every platform).

- **Inside the Claude desktop app**, set `TMP` and `TEMP` to a folder outside `AppData` before `dotnet test` or a
  script: the tests put sockets under the temporary folder, and sockets under `AppData` fail in the app's container.
  A terminal outside the app needs nothing.
- **Symbolic links** need Developer Mode or an elevated process. Tests that link to a folder by an absolute path make a
  junction instead when they cannot make a link (`Infrastructure/FileLinks.cs`); Unilens resolves both the same way.
  `PathUtilitiesTests.ResolvesSymbolicLinksAlongAPath` needs relative and chained links, so it is skipped with the
  reason there. GitHub's Windows runners are elevated and use real links.
- **PowerShell and daemons.** A command that may start a daemon (`unilens call`, `unilens mcp`, a script that runs
  them) must not run under Windows PowerShell 5.1 `Start-Process -Wait`, which then waits for the daemon too (see
  [architecture.md](architecture.md#the-daemon-on-windows)). Use `$p = Start-Process -PassThru …`, read `$p.Handle`
  once so that `$p.ExitCode` is kept, and `$p.WaitForExit()`. Calling it directly, also with its output captured
  (`$x = & unilens call …`), returns as soon as the command ends.

## Run from source

```bash
dotnet run --project src/Unilens -- version
dotnet run --project src/Unilens -- call workspace_status --project /path/to/UnityProject
```

Or build once and run the apphost directly, which starts faster:

```bash
dotnet build src/Unilens
src/Unilens/bin/Debug/net10.0/unilens call find_symbol '{"query": "GSys"}' --project /path/to/UnityProject
```

- When .NET is installed by Homebrew, the apphost does not find the runtime on its own: set
  `DOTNET_ROOT=$(brew --prefix dotnet)/libexec`. The self-contained build from `scripts/install.sh` does not need
  it.
- Use a separate state folder for a development build, so it neither talks to nor stops the daemon of the
  installed Unilens (a client reuses a running daemon of the same version; the socket name carries a key of the
  state folder, so the two never share a socket):

```bash
export UNILENS_HOME=/tmp/unilens-dev
```

- On Windows the apphost is `src\Unilens\bin\Debug\net10.0\unilens.exe`, and in PowerShell the state folder is
  `$env:UNILENS_HOME = "$env:USERPROFILE\unilens-dev"`. Keep it short, since the sockets lie in it and a socket path
  may have at most 107 bytes, and outside `AppData` when the desktop app runs Unilens (it warns otherwise).
- After rebuilding, stop the old daemon (`unilens stop`) so the next call starts one from the new build.

To try a build in Claude Code, run the plugin against it in a separate Claude Code configuration, as described in
[The Claude Code plugin](#the-claude-code-plugin), or register it under another name, with the same environment:

```bash
claude mcp add --transport stdio unilens-dev --env UNILENS_HOME=/tmp/unilens-dev --env DOTNET_ROOT=$DOTNET_ROOT \
  -- /path/to/Unilens/src/Unilens/bin/Debug/net10.0/unilens mcp
```

## The Codex plugin

The [Codex plugin](architecture.md#codex-plugin) uses the system shell and the shared C# executable.
`dotnet test Unilens.slnx` includes the patch parser tests. Packaging for the host also checks the native
marketplace entry against the archive in `dist/`. On Apple silicon, the second command reruns just that check.

```sh
scripts/package.sh osx-arm64
dotnet run --file scripts/test-codex.cs -- osx-arm64
```

On Windows x64 use `scripts\package.ps1 -Rid win-x64` and `dotnet run --file scripts/test-codex.cs -- win-x64`.
The integration test creates a local release, an isolated profile and a copy of NavigationProject. It checks
a cold hook, the actual MCP command, the downloaded checksum, two C# errors in one patch, and a clean edit.
It does not require Codex credentials.

To check the client's own installation and hook protocol, start a separate shell in the repository root.
Use a temporary profile and an absolute path for `CODEX_HOME`. These commands exercise the published
release named by this checkout.

```sh
export CODEX_HOME="$(mktemp -d)"
export UNILENS_HOME="$CODEX_HOME/state" UNILENS_USE_RELEASE=1
unset UNILENS_BIN
codex plugin marketplace add "$PWD"
codex plugin add unilens@unilens
cd /path/to/disposable/UnityProject
codex
```

Review the installed Unilens command in `/hooks` and trust it for this test. Check `workspace_status` and
`find_symbol`. Ask Codex to use `apply_patch` to remove a semicolon in a method body, check for CS1002 in
the hook response, then restore it. A clean patch should be silent. The app has the same review in
**Settings → Hooks**. Codex copies even a local plugin, so repeat `codex plugin add unilens@unilens`
after editing its files and open a new chat. Use `codex plugin add unilens-windows@unilens` on Windows.
Use `UNILENS_BIN` for an unpublished local executable.

## The Claude Code plugin

`plugin/` is the plugin and `.claude-plugin/marketplace.json` the marketplace that lists it. Check both after every
change:

```bash
claude plugin validate ./plugin --strict
claude plugin validate . --strict
```

The validator checks the manifests, the skill's front matter, `hooks/hooks.json` and `.mcp.json`, but accepts unknown
keys inside hook and server entries, so read a change to those against the Claude Code documentation.
Claude Code 2.1.339 warns about `bin/` for publication to claude.ai. This makes the strict plugin check fail
on the existing launchers. Compare its output against the base branch and also run `claude plugin validate ./plugin`.

Try the plugin in a Claude Code configuration of its own, so that neither your settings nor your installed plugins
change. `CLAUDE_CONFIG_DIR` points Claude Code at another folder for everything it stores; a new folder needs
`/login` once before a session can talk to the model, but the plugin commands and `claude mcp list` work without it.
Run a development build through the plugin with `UNILENS_BIN`, and give it its own state folder:

```bash
export CLAUDE_CONFIG_DIR=/tmp/claude-unilens-dev
export UNILENS_BIN=$PWD/src/Unilens/bin/Debug/net10.0/unilens UNILENS_HOME=/tmp/unilens-dev
export DOTNET_ROOT=$(brew --prefix dotnet)/libexec
claude plugin marketplace add "$PWD"
claude plugin install unilens@unilens --scope user
cd /path/to/UnityProject
claude mcp list                    # plugin:unilens:unilens: …/plugin/bin/unilens mcp - ✔ Connected
claude --debug-file /tmp/claude-unilens-dev.log
```

- The marketplace is this checkout, so the plugin loads from `plugin/` in place: an edit applies in the next session
  or after `/reload-plugins`, without reinstalling or a version change.
- Claude Code skips a stdio server that closed before answering `initialize` less than 15 minutes earlier, in every
  project. To try again at once, delete `$CLAUDE_CONFIG_DIR/mcp-needs-auth-cache.json`. The launcher and `unilens mcp`
  therefore never close early: with `UNILENS_BIN=/nonexistent`, `claude mcp list` still shows the server connected,
  and that file is not written.
- In the debug log, `Read hooks.json for plugin unilens` shows the hook loaded and `MCP server "plugin:unilens:unilens":
  Successfully connected` the server. The transcript under `$CLAUDE_CONFIG_DIR/projects/` holds what the model gets:
  an `mcp_instructions_delta` attachment with the server instructions, a `deferred_tools_delta` with the tools
  (`mcp__plugin_unilens_unilens__<tool>`) and a `skill_listing` with the skill's description.
- `claude --plugin-dir ./plugin` loads the plugin for one session without installing it, in a configuration where
  it is not installed already (two plugins named `unilens` would conflict).
- `claude plugin details unilens@unilens` estimates what the plugin adds to every session's context.

To try the release path, the download that plugin users get, in such a configuration, skip your own build with
`UNILENS_USE_RELEASE=1` and serve the archive of `scripts/package.sh` from a folder with `UNILENS_RELEASE_URL`
(`file://`, or `http://127.0.0.1:<port>` with `python3 -m http.server --bind 127.0.0.1` to watch the requests). Here
for version 0.1.0 on Apple silicon:

```bash
scripts/package.sh                 # dist/unilens-<version>-<rid>.tar.gz
mkdir -p /tmp/unilens-www/v0.1.0 && cp dist/unilens-0.1.0-osx-arm64.tar.gz /tmp/unilens-www/v0.1.0/
(cd /tmp/unilens-www/v0.1.0 && shasum -a 256 unilens-0.1.0-osx-arm64.tar.gz > SHA256SUMS)
unset UNILENS_BIN                  # it would come first
export CLAUDE_CONFIG_DIR=/tmp/claude-unilens-release UNILENS_HOME=/tmp/unilens-release
export UNILENS_USE_RELEASE=1 UNILENS_RELEASE_URL=file:///tmp/unilens-www
claude plugin marketplace add "$PWD"
claude plugin install unilens@unilens --scope user
cd /path/to/UnityProject
claude mcp list                    # ✔ Connected: the downloaded build, or the stand-in while it downloads
```

The build goes into `$CLAUDE_CONFIG_DIR/plugins/data/unilens-unilens/builds/`; delete that folder to download again.
`UNILENS_HOME` keeps its daemons apart from those of your own build, which has the same version.

`scripts/test-launcher.sh` tests the launcher. Run it after every change of `plugin/bin/unilens`, under both shells
the launcher must work in: `/bin/sh` is bash 3.2 in sh mode on macOS and dash on Ubuntu.

```bash
scripts/test-launcher.sh /bin/sh
scripts/test-launcher.sh /bin/dash
```

It builds fake release archives with python3, serves them with a small python3 HTTP server on 127.0.0.1 (which can
also redirect to `http://`), and puts `uname`, `ps`, `getconf` and `ldd` stand-ins first on `PATH` where a case needs
another platform or process list. Every launcher run gets `env -i` with a
scratch HOME, data folder, `UNILENS_HOME` and `TMPDIR`, so your `~/.unilens`, your daemons and your Claude Code
configuration are never read. The cases cover the MCP path and its wait, the hook, failed downloads and the cooldown,
archives with `..` paths, links or a second folder, the release URLs the launcher accepts, redirects and credentials
in them, the stand-in during a slow download and the ids it answers, concurrent starts, the lock and its takeover
from a killed worker, a worker that outlives a kill of its process group, upgrades with the fallback and the cleanup,
the lookup order, the data folder in Claude's Bash tool and in a marketplace folder, platforms, `unilens launcher`,
no arguments, and the hand-over to `unilens.exe` under Git Bash, MSYS2 and Cygwin (by a `uname` stand-in, with a path
of backslashes and a launcher found on `PATH`). It prints one PASS or FAIL line per case and exits with 1 when one
failed; a shell takes about two minutes. It needs python3, curl, tar and gzip, and no .NET.

`plugin/bin/unilens.exe`, the Windows launcher, is built from `src/Unilens.Launcher` and committed, so that the plugin
needs no build. Its build is deterministic with a pinned compiler, so after every change of the launcher's source:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\check-launcher-exe.ps1 -Update
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test-launcher.ps1
```

and commit `plugin/bin/unilens.exe` with the source. `check-launcher-exe.ps1` rebuilds the launcher in Release
(`--no-incremental`), prints the SDK and the compiler it used and compares the bytes with the committed file; without
`-Update` it exits with 1 on a difference, as CI runs it. `test-launcher.ps1 [-Launcher <exe>]` is the Windows
counterpart of `test-launcher.sh`, with the cases that apply on Windows: the lookup order, downloads from a fake release
on 127.0.0.1 and from a `file://` folder, failed downloads and the cooldown, the stand-in, the hook, the lock, the
detached worker, upgrades, fallback and cleanup, the data folder, the platform, `unilens launcher`, no arguments, and
the hand-over of arguments, exit code and standard streams to the build. Its fake builds and release server are small
C# programs compiled with the .NET Framework's own `csc.exe`, and every run gets a scratch `USERPROFILE`, data folder,
`UNILENS_HOME` and `TEMP`. It takes about two minutes, needs `curl.exe` in `System32`, and with `TEST_VERBOSE=1` prints
the files of a failing case. `-Launcher` tests a fresh build before it is copied into `plugin/bin/`.

For a quick look at the stand-in, send it an `initialize` request:

```bash
printf '%s\n' '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}' |
  UNILENS_BIN=/nonexistent /bin/sh plugin/bin/unilens mcp
```

An MCP session through it is the raw session of [Debugging](#debugging) with `/bin/sh plugin/bin/unilens mcp` in
place of `unilens mcp`; set `CLAUDE_PROJECT_DIR` to the folder a Claude Code session would start in.
`/bin/sh plugin/bin/unilens launcher` shows which build the plugin runs on this computer. On Windows the same commands
are `plugin\bin\unilens.exe mcp` and `plugin\bin\unilens.exe launcher`.

## Debugging

- **`unilens call <tool> '<json>'`** calls one tool through the project's daemon (starting it if needed) and
  prints the text, exactly what an agent sees. The exit code is 1 when the tool reports an error. Use
  `--project` outside the project folder and `--timeout <seconds>` for long calls.
- **Logs.** Each daemon writes `~/.unilens/logs/<id>.log` (under `UNILENS_HOME` when set), rotated at start when
  it grows past 10 MB. `unilens status` shows the id of each running daemon. Set `UNILENS_LOG_LEVEL=Debug` (or
  `Trace`) in the environment of the client that starts the daemon for more detail; stop the daemon first so it
  restarts with the new level. A daemon that cannot start writes why to its log, and `unilens call` and
  `unilens mcp` print the log's path.
- **`workspace_status`** shows what was loaded, what was skipped and why, the warm-up compilation result and the
  asset index state.
- **A raw MCP session.** `unilens mcp` speaks newline-delimited JSON-RPC on stdio, so a session can be piped in
  by a script: `initialize`, the `notifications/initialized` notification, then `tools/list` or `tools/call`.
- **The hook.** Pipe a PostToolUse payload into it:

```bash
echo '{"cwd": "/path/to/UnityProject", "tool_name": "Edit", "tool_input": {"file_path": "/path/to/UnityProject/Assets/Scripts/Player.cs"}}' \
  | unilens hook claude-post-tool-use
```

  It prints nothing when the file is clean or no daemon runs, and a `hookSpecificOutput` JSON object otherwise.
- **A daemon in the debugger.** Start `unilens daemon --project /path/to/UnityProject` from the IDE with the same
  `UNILENS_HOME` as the client; clients connect to the running daemon instead of starting one.

## Packaging and releases

### Install from source

`scripts/install.sh` publishes `src/Unilens` self-contained in Release for the current runtime identifier
(`osx-arm64`, `osx-x64`, `linux-arm64` or `linux-x64`; override with `UNILENS_RID`) and installs it into
`~/.unilens/bin` (override with `UNILENS_INSTALL_DIR`). It replaces the install folder as a whole and marks it with
a `.unilens-install` file; it refuses a folder that is not empty and has neither that mark nor an earlier install
(`unilens` next to `analyzers/`), so it does not delete the other files of a shared folder unless that folder also
holds `unilens` and `analyzers/`. By hand:

```bash
dotnet publish src/Unilens -c Release -r osx-arm64 --self-contained -o out/osx-arm64
```

On Windows, `scripts\install.ps1` does the same for `win-x64` or `win-arm64` (by `IsWow64Process2`; override with
`UNILENS_RID`) into `%USERPROFILE%\.unilens\bin` (override with `UNILENS_INSTALL_DIR`). It accepts only a missing or
empty folder, or one with `.unilens-install`: no Windows install predates the mark. A copy stopped halfway, which
has no mark yet, is accepted while the `.old` folder of the install it replaced has one.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\install.ps1
```

- It publishes into a staging folder and runs the new `unilens version`; when Windows refuses to run it, it says
  whether Smart App Control is the cause.
- It runs `unilens stop --all` with the new build, deletes a `bin.old` left by an earlier install, renames `bin` to
  `bin.old` (5 tries), copies the build, writes `.unilens-install` last and deletes `bin.old`, its marker last.
- Windows refuses to rename the folder while a `unilens.exe` runs from it, while a process has its working directory
  in it, or while a file in it is open, even with delete sharing (measured). That is how it finds running sessions: it
  names the processes, asks to close the Claude Code sessions that use Unilens and exits with 1 without changing
  anything.
- A copy that fails is deleted and `bin.old` moved back. A `bin.old` still in use after the copy stays, with its
  marker, for the next install.
- Then it prints the commands that add the plugin and, for a registration by hand, the server and the exec-form hook.

The bundled analyzers (Microsoft.Unity.Analyzers and the C# code style analyzers) are copied into an
`analyzers/` folder next to the executable; Unilens loads them from there. The output is a folder, not a
single file: keep it together. Do not trim it: Roslyn loads parts of itself by reflection. It keeps only English
resources and no XML documentation files (`SatelliteResourceLanguages` and `PublishDocumentationFiles` in
`Directory.Build.props`).

### Versions

The version is `<Version>` in `Directory.Build.props`. A client stops a running daemon whose version is older
than its own and starts its own, so bump the version with every release. Record user-visible changes in
`CHANGELOG.md` under `Unreleased`, and move them under a version heading when releasing.

Keep every manifest version and `UNILENS_PLUGIN_VERSION` in both Codex MCP configurations equal to the
server version. Codex uses this value to find its installed copy. Claude Code loads a local plugin in place
and replaces a Git marketplace copy when its version changes. Both launchers use the Claude manifest's
`repository` and `version` to download from `<repository>/releases/download/v<version>/`.

Versions are `X.Y.Z` without a pre-release suffix: the daemon compares suffixes as plain text (`BuildInfo.Compare`),
so `beta.10` would sort before `beta.9`. `scripts/check-release.sh` refuses them.

### Release scripts

`scripts/package.sh [RID]` builds the archive users download, for this computer's platform or the one given
(`osx-arm64`, `osx-x64`, `linux-x64` or `linux-arm64`):

- it publishes as `scripts/install.sh` does, with `-p:ContinuousIntegrationBuild=true`, so the binaries and PDBs name
  source files as `/_/…` instead of by their path on this computer. Without a commit Source Link finds no source root,
  so the script then maps the paths itself (`-p:PathMap`); it warns when `unilens.dll` or `Unilens.Core.dll` still
  names the repository folder;
- it prints the SDK and the .NET runtime the build carries (for example
  `Bundled runtime: Microsoft.NETCore.App 10.0.15`);
- it adds `LICENSE` and `THIRD-PARTY-NOTICES.md`, sets every mode to 755 or 644, and writes
  `dist/unilens-<version>-<rid>.tar.gz`: one folder `unilens-<version>-<rid>/`, in ustar format, owned by 0, without
  extended attributes or AppleDouble files, compressed without a timestamp;
- it prints the archive's SHA-256, its size and the unpacked size;
- when this computer can run the build (its own platform, or `osx-x64` on an Apple silicon Mac with Rosetta), it makes
  a `file://` release of the archive and a `SHA256SUMS` and installs it with `scripts/check-install.sh`. Otherwise it
  prints `Not checked: this machine runs <platform>`; on a Mac the Linux archives are built but not checked.

`scripts/check-install.sh [RELEASE_URL]` installs a release the way users get it and runs the installed build. It
runs the launcher with `env -i` and a HOME, plugin data folder, `UNILENS_HOME` and project folder of its own (only
`TMPDIR` passes through), so a build of yours is not found and your daemons are never touched. It checks that
`unilens launcher fetch` installs the build, that `unilens version` prints the plugin's version, that on macOS the
executable is signed and not quarantined, that `unilens mcp` answers `initialize` as that version and not as the
stand-in, and that `unilens call workspace_status` answers from a daemon for a copy of the `BasicProject` fixture.
Without an argument it downloads from the repository in `plugin.json`, as the release workflow does after publishing.
`UNILENS_RID=osx-x64` checks the Intel build under Rosetta. Keep `TMPDIR` short: the daemon's socket lies below it,
and a socket path may have at most 104 bytes.

`scripts/check-release.sh [vX.Y.Z] [--notes FILE]` checks that a release can be made from this commit:

- `<Version>` is `X.Y.Z` and matches all plugin manifests and both Codex MCP cache versions;
- every manifest gives the same GitHub repository and it matches the workflow repository on GitHub Actions;
- both plugin folders carry identical copies of the Windows launcher, its Claude manifest and the Codex skill;
- with a tag, also: the tag is `v<Version>`, `CHANGELOG.md` has a section `## [X.Y.Z] - YYYY-MM-DD` that is not
  empty, and `HEAD` contains `origin/master` when that ref exists, so that `master` can later fast-forward to the tag;
- `--notes FILE` writes the release notes: that section, or `[Unreleased]` without a tag, and how to install the
  plugin and verify an archive.

It prints `version=X.Y.Z` on standard output, each problem as an `::error::` line on standard error, and exits with 1
on a problem and 2 on wrong arguments.

`scripts/test-launcher.sh [SHELL]` tests the launcher against fake releases ([The Claude Code
plugin](#the-claude-code-plugin)).

Windows has its own scripts in PowerShell. They must work in Windows PowerShell 5.1 and PowerShell 7, and are ASCII
only (CI checks it), because Windows PowerShell 5.1 reads a script without a byte order mark in the computer's ANSI
code page. Its default execution policy on client editions blocks scripts, so start them as
`powershell -NoProfile -ExecutionPolicy Bypass -File scripts\<name>.ps1 …`. They start processes through
`CreateProcess` with an explicit handle list, never `Start-Process -Wait` (see [Windows](#windows)).

`scripts\package.ps1 [-Rid win-x64|win-arm64]` is the counterpart of `package.sh`:

- it writes `dist\unilens-<version>-<rid>.zip`: one folder `unilens-<version>-<rid>/` with `unilens.exe`, the rest of
  the self-contained publish (`analyzers\` included), `LICENSE` and `THIRD-PARTY-NOTICES.md`; entries sorted, `/` as
  separator, every time 1980-02-01 00:00;
- the zip is the same for the same commit and the same PowerShell, but Windows PowerShell 5.1 and PowerShell 7 give
  different bytes, since the deflate comes from the .NET that runs the script; releases use the runner's `pwsh`;
- it prints the archive's line of `SHA256SUMS`;
- when this computer can run the build (its own processor, or `win-x64` on Windows 11 on Arm64), it makes a `file://`
  release and installs it with `scripts\check-install.ps1`.

A `win-x64` build has 245 files, 101 MB unpacked, 42 MB zipped; `win-arm64` 110 MB and 41 MB.

`scripts\check-install.ps1 [<release-url>] [-Launcher <exe>]` is the counterpart of `check-install.sh`, through
`plugin\bin\unilens.exe` (or the launcher given, to test a fresh build). It runs the launcher with a minimal
environment and its own `USERPROFILE`, plugin data folder, `UNILENS_HOME`, `TMP` and `TEMP` in a work folder under
`TMP`, with `UNILENS_USE_RELEASE=1`. It checks that `unilens launcher fetch` installs the build and releases the lock,
that `unilens version` prints the plugin's version, that `unilens mcp` answers `initialize` as that version and not as
the stand-in, `unilens call workspace_status` and `unilens status`, that the hook reports a broken edit and then its
fix, and that `unilens stop --all` leaves no process. `UNILENS_RID` selects the build. Inside the Claude desktop app,
`TMP` must lie outside `AppData` (see [Windows](#windows)).

### Workflows

CI and Release both run the native Codex check through `scripts/package.sh` or `scripts/package.ps1` on every build runner.
Each platform produces one archive for both clients.

- `.github/workflows/ci.yml` runs on every push to a branch and on pull requests. On `macos-26` (Apple silicon) and
  `ubuntu-24.04` (x64): `check-release.sh`, the launcher tests (`/bin/sh` and `/bin/dash` on macOS, `/bin/sh`, which is
  dash, on Ubuntu), `dotnet test`, and `package.sh` with its install check. On `windows-2025`, in `pwsh`: the build,
  `dotnet test Unilens.slnx --timeout 20m`, `test-launcher.ps1`, `check-launcher-exe.ps1` and
  `package.ps1 -Rid win-x64` with its install check; the same for `win-arm64` on `windows-11-arm`. A last job runs
  `shellcheck` on the launcher and the scripts, checks that `plugin/bin/unilens` has mode 100755 in git and
  `#!/bin/sh` as its first line (Claude Code runs it directly), and that `scripts/*.ps1` are ASCII.
- `.github/workflows/release.yml` runs on a pushed `v*` tag:
  1. `check`: `check-release.sh <tag> --notes`.
  2. `build`, on four runners: `osx-arm64` on `macos-26`, `osx-x64` on `macos-26-intel`, `linux-x64` on
     `ubuntu-24.04` and `linux-arm64` on `ubuntu-24.04-arm`. Each runs the launcher tests, `dotnet test` and
     `package.sh <rid>` with its install check, because CI may not have run on a commit that is pushed only as a tag.
     `build-windows` does the same for `win-x64` on `windows-2025` and `win-arm64` on `windows-11-arm`, in `pwsh`:
     `test-launcher.ps1`, `check-launcher-exe.ps1`, `dotnet test --timeout 20m` and `package.ps1 -Rid <rid>`. The
     Windows builds are not signed.
  3. `publish`: writes `SHA256SUMS` of the archives (the `.tar.gz` and `.zip` files), refuses an archive of another
     version, refuses to publish when the tag no longer names the commit the run built, and creates the release with
     `gh release create --verify-tag`, which makes a draft, uploads the files and then publishes it. Then
     `gh release verify` must find GitHub's attestation of the release, which exists only when release immutability
     is on; it tries for about a minute. It is the only job that can write to the repository, and it checks out
     nothing.
  4. `verify`, on the same four runners: `check-install.sh` without an argument, so the launcher of the tag downloads
     the published release from GitHub, checks it and runs it. `verify-windows` does the same with `check-install.ps1`
     on the two Windows runners.
- `.github/dependabot.yml` proposes updates of the actions once a month.

Every action is pinned to a full commit SHA, every job states its own permissions, and checkouts keep no
credentials. The workflows use no secret: `publish` uses the workflow's own token.

An archive carries the .NET runtime patch that the SDK building it knows (`package.sh` prints it). In the workflows
`actions/setup-dotnet` installs the newest SDK of the major version in `global.json` (`dotnet-version: '11.0.x'`;
it does not install the version of a `global.json` with `rollForward: latestMajor`, so a runner image without that
SDK would fail), and `global.json` (`allowPrerelease: false`) takes the newest installed one that is not a preview.
When `global.json` moves to a new major version, change `dotnet-version` in `ci.yml` and `release.yml` with it. A
.NET security fix reaches users only with a new Unilens release built after it.

### One-time setup on GitHub

1. Create https://github.com/Aleshmandr/unilens as a **public** repository, with nothing in it. It must be public: the
   launcher downloads releases without credentials.
2. Settings → Releases → **Enable release immutability**. This is required: the launcher trusts the `SHA256SUMS` of a
   release because nobody can replace the files of a published release or move its tag. It applies only to releases
   published after it is turned on, so turn it on before the first release; `publish` fails without it.
3. Recommended: a tag ruleset for `v*` that lets only administrators create, update and delete such tags;
   Settings → Actions → General → Workflow permissions: **Read repository contents**; a passkey as the account's
   second factor.

### Making a release

The tag goes to GitHub first, and `master` follows only after the Release run is green. Users get a version from
`plugin.json` on `master`, so `master` never names a version that cannot be downloaded.

1. Set `<Version>` in `Directory.Build.props` to X.Y.Z. In both `plugin/` and `plugin-windows/`, set
   `version` in `.claude-plugin/plugin.json` and `.codex-plugin/plugin.json` and `UNILENS_PLUGIN_VERSION`
   in `codex/mcp.json` to the same value. In
   `CHANGELOG.md`, rename `## [Unreleased]` to `## [X.Y.Z] - YYYY-MM-DD` and put an empty `## [Unreleased]` above
   it. Commit as "Unilens X.Y.Z".
2. Check locally: `scripts/check-release.sh vX.Y.Z && scripts/package.sh`. On an Apple silicon Mac with Rosetta,
   `scripts/package.sh osx-x64` also installs and runs the Intel build. On Windows, `scripts\package.ps1` builds and
   installs the zip of this computer.
3. Tag, and push only the tag: `git tag -a vX.Y.Z -m "Unilens X.Y.Z" && git push origin vX.Y.Z`. The push uploads
   the commit; `master` on GitHub does not move.
4. Watch Actions → Release: check, build ×4, build-windows ×2, publish, verify ×4, verify-windows ×2. When it is
   green, run `git push origin master`,
   which fast-forwards. Users get X.Y.Z from then on.

The first release, 0.1.0, is the exception: `master` went to GitHub before it, because the workflows must be there
for a dry run. Until 0.1.0 is published, an install gets the stand-in, which says that 0.1.0 is not published yet.
In step 4, `master` is then pushed with the release commit.

A dry run: Actions → Release → Run workflow, on any branch; the button appears once the workflow is on `master`
on GitHub. It runs `check` without a tag (versions, repository, notes from `[Unreleased]`), `build` on the four
runners and `build-windows` on the two, install checks included, and skips `publish` and the verify jobs: nothing is
published. Run it before the first
release and after a change of the workflows.

When a run fails:

- **Before `publish`**, no release exists and the tag can still move. Cancel the run if it still runs: its `publish`
  would refuse the moved tag anyway. Fix the cause in a new commit, then
  `git tag -fa vX.Y.Z -m "Unilens X.Y.Z" && git push -f origin vX.Y.Z`, and push `master` only when the new run is green
  (step 4).
- **In `publish`**, `gh release create` may leave a draft release. Delete the draft under Releases and re-run the
  failed jobs; the archives of `build` are kept for 3 days. When the release was published but `gh release verify`
  found no attestation, release immutability was off, and the release can still change: turn immutability on, delete
  the release and its tag (`gh release delete vX.Y.Z --cleanup-tag`), and push the tag again.
- **In `verify`**, the release is published and immutable. If the cause was the runner or the network, re-run
  `verify`. Otherwise do not push `master`: fix the cause and release X.Y.Z+1. Users never get X.Y.Z, because
  `plugin.json` on `master` still names the previous version.

## Project layout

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
  Features/
    Navigation/            find_symbol, go_to_definition, find_references, find_implementations, call_hierarchy, symbol_info, file_outline
    Diagnostics/           get_diagnostics and the dependents check
    Refactoring/           rename_symbol, safe_delete
    Formatting/            organize_usings, format_document
    Assets/                the asset index, find_asset_references, find_serialized_field_usages
src/Unilens/               the `unilens` executable
  Commands/                mcp, call, status, stop, hook
  Daemon/                  daemon server and client
  Proxy/                   the stdio proxy
  Tools/                   MCP tool adapters, one class per feature
src/Unilens.Launcher/      the Windows launcher (net48), built into the committed plugin/bin/unilens.exe
tests/Unilens.Core.Tests/  tests: Features/<Feature>/, Integration/, Fixtures/, Infrastructure/FixtureProject
plugin/                    shared launchers and Claude Code entry points
plugin/.codex-plugin/      Codex plugin manifest
plugin/codex/              Codex MCP adapter, patch hook and skill
plugin-windows/            native Windows Codex entry and the shared launcher, metadata and skill
.agents/plugins/           Codex marketplace
.claude-plugin/            Claude Code marketplace
scripts/test-codex.cs      Codex plugin tests and local archive check
.github/workflows/         ci.yml (every push) and release.yml (a vX.Y.Z tag)
scripts/install.sh         self-contained build and install
scripts/install.ps1        the same on Windows
scripts/package.sh         release archive of one platform, checked with check-install.sh
scripts/package.ps1        the zip of one Windows platform, checked with check-install.ps1
scripts/check-install.sh   installs a release through the launcher and runs it
scripts/check-install.ps1  the same through the Windows launcher
scripts/check-release.sh   versions, repository, tag and changelog; release notes
scripts/test-launcher.sh   the launcher against fake releases
scripts/test-launcher.ps1  the Windows launcher against fake releases
scripts/check-launcher-exe.ps1  rebuilds the Windows launcher and compares it with the committed one (-Update copies)
docs/                      documentation
```

## Adding a feature

1. Create `src/Unilens.Core/Features/<Feature>/` (namespace `Unilens.Features.<Feature>`) with a service that
   does the work on a `Solution` snapshot and takes a `CancellationToken`. Services receive `ProjectSession`,
   `SymbolResolver`, `IUnityAssetIndex` or other services through their constructor.
2. Register the services in one `IUnilensModule` in that folder. Modules are found by reflection; do not add
   registrations to shared files. A feature that works in the background registers an
   `IUnilensBackgroundTask`.
3. Add `src/Unilens/Tools/<Feature>Tools.cs`: an `[McpServerToolType] internal sealed class` whose methods carry
   `[McpServerTool(Name = "snake_case", ReadOnly/Destructive/Idempotent as fitting)]` and `[Description]` (on
   parameters too). Each tool starts with
   `ReadySolution ready = await ToolSupport.PrepareAsync(_session, [files it reads], ct)` and returns
   `ready.NotReadyMessage` when not ready. Tools are discovered by attribute.
4. Return text built with `TextReport`; return `SymbolResolver.FormatFailure` for an unknown or ambiguous
   symbol. Never throw for expected conditions. Write files only through `ProjectSession.ApplyChangesAsync`.
5. Add tests under `tests/Unilens.Core.Tests/Features/<Feature>/` against a fixture, a new one if the existing
   ones lack what you need.
6. Document the tools in [tools.md](tools.md), add them to the table in [architecture.md](architecture.md) and to
   the server instructions (`src/Unilens/Daemon/ProjectInstructions.cs`, within their length limit) or the plugin
   skill when agents should know when to use them, and add a line to `CHANGELOG.md`.

Namespaces: a feature folder named like a core folder (`Features/Assets` and `Assets/`) makes a short name such
as `Assets.X` ambiguous inside `Unilens.Features.*`. Import the core namespace with `using Unilens.Assets;`
instead of qualifying partially.

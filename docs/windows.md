# Native Windows: the plan

Unilens runs on macOS and Linux. This is the plan for native Windows (x64 and Arm64): the server, the Claude Code
plugin, the release builds and the install from source. It was written on macOS on 2026-12-06, from reading the code
and the documentation of Claude Code, .NET and Windows. Nothing in it has run on Windows yet. Each finding says how
sure it is: **confirmed** (seen in the code or stated by the documentation), **likely** (follows from them, or from
reports), **unverified** (a guess to test).

Each step of the work updates [architecture.md](architecture.md), [development.md](development.md) and `CHANGELOG.md`
(under `Unreleased`) in its own change, as [AGENTS.md](../AGENTS.md) requires. The last step updates the
[README](../README.md), [plugin/README.md](../plugin/README.md) and the skill, and deletes this file.

## Rules for this work

These are the owner's rules. When one gets in the way, ask him instead of working around it.

- Commit and push only when he says so. He often commits and pushes himself, through the Fork client, and the default
  branch is `master`. A push that changes `.github/workflows/*` needs a token with the `workflow` scope; when a push
  from the terminal is refused for that reason, he pushes from Fork.
- End each step of the order of work with `dotnet build` and `dotnet test` green on this machine (apart from the
  expected failures under Tests below), `git diff --stat` and a short report, and ask him to commit it. Do not start
  the next step on top of uncommitted work. After he pushes, follow CI with `gh run watch` when `gh` is installed and
  signed in; otherwise ask him for the result.
- Code, documentation, `CHANGELOG.md` and commit messages are in English, as the repository is.
- Never push a `v*` tag or publish a release without his word. A dry run (Actions → Release → Run workflow on
  `master`) builds every platform and publishes nothing. Ask before you start one.
- Install no software (an SDK, Git for Windows, PowerShell 7, `gh`, Process Explorer, a Unity version) without asking.
  Never uninstall anything, and never change a security setting such as Smart App Control: turning it off cannot be
  undone without reinstalling Windows.
- macOS and Linux are the shipped platforms; keep them working. `plugin/.mcp.json`, `plugin/hooks/hooks.json`, the
  launcher `plugin/bin/unilens`, the scripts and the workflows are shared by every platform. The launcher tests
  (`scripts/test-launcher.sh`) and shellcheck run on macOS and Linux only, in `ci.yml` and in the build job of
  `release.yml`. Ask the owner to try a change of a shared entry point on his Mac.
- Keep his setup untouched while you experiment:
  - run development builds published outside the clone, with their own state folder (`UNILENS_HOME`);
  - load a plugin under test in a scratch `CLAUDE_CONFIG_DIR`, or for one session with `claude --plugin-dir` where
    Unilens is not installed (two plugins named `unilens` conflict);
  - ask before you install anything into his real Claude Code configuration or into `%USERPROFILE%\.unilens`, and
    remove it afterwards.
- Never change files in his Unity projects. Use the test fixtures, or a copy of a project.
- [architecture.md](architecture.md) is the design of record: propose a change to it before you build one.
- Say plainly what you checked on Windows and what you did not.

## Step 1: survey the machine

Find out, and report to the owner:

- **Windows.** `cmd /c ver`, and `CurrentBuild`, `DisplayVersion` and `EditionID` under
  `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion` (its `ProductName` says Windows 10 also on 11; build 22000 or
  later is 11). Every build carries .NET 10, so its
  [list of supported OS versions](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md) is the
  floor: Windows 11 24H2 or later (23H2 only in Enterprise and Education), and Windows 10 only in its LTSC and IoT
  editions. AF_UNIX sockets alone need Windows 10 1803.
- **Architecture.** `(Get-CimInstance Win32_Processor).Architecture`: 9 is x64, 12 is Arm64. An emulated x64 process
  sees x64 in `PROCESSOR_ARCHITECTURE` and `uname -m`. Also note Git's own build: `git version --build-options`.
- **Claude Code.** The CLI in a terminal, the desktop app's Code tab, or both; `claude --version`. Whether it found Git
  Bash: without it Claude Code registers no Bash tool, only the PowerShell tool. Note `where.exe git` and any
  `CLAUDE_CODE_GIT_BASH_PATH`. `sh.exe` on `PATH` is not the test: Git for Windows puts only `git.exe` there by
  default. Shell-form hooks run in Git Bash when Claude Code finds it, and in PowerShell otherwise.
- **Unilens already there?** `enabledPlugins` in `%USERPROFILE%\.claude\settings.json`, and whether
  `%USERPROFILE%\.unilens` or `%USERPROFILE%\.claude\plugins\data\unilens-unilens` exist.
- **Tools.** `dotnet --list-sdks` (the build needs 11.0.100 or newer) and `dotnet --list-runtimes`; `pwsh` next to
  Windows PowerShell 5.1; `gh` and whether it is signed in.
- **Smart App Control.** `VerifiedAndReputablePolicyState` under `HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy`
  (0 off, 1 on, 2 evaluation), or `citool.exe -lp`. When on, it blocks executables and DLLs that have neither a
  trusted signature nor cloud reputation, as they load; evaluation blocks nothing but can switch itself on. If it is
  on or in evaluation, report that and wait for the owner before step 2: it may block the programs built here. Also
  note Settings → Apps → Advanced app settings → "Choose where to get apps": anything but "Anywhere" lets SmartScreen
  check programs started from a command line too (likely).
- **Developer Mode** (`AllowDevelopmentWithoutDevLicense` under
  `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock`): symbolic links need it, or administrator rights.
- **Code pages.** `chcp`, and `ACP` and `OEMCP` under `HKLM\SYSTEM\CurrentControlSet\Control\Nls\CodePage`. With UTF-8
  (65001) the encoding bugs below do not show.
- Whether the user name, and so `%TEMP%` and `%USERPROFILE%`, has non-ASCII letters.
- Which Unity project (a copy) can serve for a test with the real Unity editor.

## Step 2: experiments before the design

Each experiment answers a question that decides a design choice below. Record the Claude Code version for each:
Windows behaviour changed between versions.

**A failed server start.** When a plugin's MCP server closes before it answers `initialize`, Claude Code skips it for 15
minutes in every session. To try again at once, delete `mcp-needs-auth-cache.json` in the Claude Code configuration
folder, reconnect it through `/mcp`, or rename the server. Its log is under
`%LOCALAPPDATA%\claude-cli-nodejs\Cache\<project>\mcp-logs-<server>\` (reported, likely); `claude --debug-file <file>`
also shows it.

**The development build.** Publish it the way releases are built, into a new numbered folder outside the clone each
time: `dotnet publish src/Unilens -c Release -r win-<arch> --self-contained -o <scratch>\builds\<n>`. Without
`--self-contained` it runs on the SDK's .NET 11 runtime, not the .NET 10 that users get. A running `unilens.exe` locks
its folder until every session that uses it has ended and its daemon has stopped (`unilens stop`).

**The probe plugin.** A throwaway plugin `unilens-probe` (not `unilens`, which may be installed) in a scratch folder
whose path has a space and a Cyrillic letter, as a real `C:\Users\<name>\…` path may: `.claude-plugin\plugin.json`
with `{"name": "unilens-probe", "version": "0.0.1"}`, `.mcp.json`, `hooks\hooks.json` and `bin\`. Each `.cmd` in it:

```bat
@echo off
set "UNILENS_HOME=%LOCALAPPDATA%\unilens-dev"
>>"%TEMP%\unilens-probe.log" (echo %DATE% %TIME% %~nx0 %* & set CLAUDE_ & set MCP_TIMEOUT & set UNILENS_)
"<build>\unilens.exe" %*
exit /b %ERRORLEVEL%
```

Without `@echo off` cmd echoes its commands into the MCP stream; never write to stdout from a `.cmd`. Use the same
`UNILENS_HOME` for `unilens status` and `unilens stop`. Server starts can be checked without a model: list the probe in a
`marketplace.json` next to it, add and install it under a scratch `CLAUDE_CONFIG_DIR`, and run `claude mcp list` in a
fixture copy ([development.md](development.md#the-claude-code-plugin) has the recipe; plugin commands and
`claude mcp list` work there without `/login`). The hook and the two-session tests need real sessions: ask the owner to
log in once in the scratch configuration, or to start `claude --plugin-dir <probe>` in his own terminal.

1. **How Claude Code starts a plugin's server and hook here.** Give every variant its own server in one probe
   `.mcp.json`, so one run reports them all and the expected failure of the first hides nothing. Put an extensionless
   `sh` script at the exact command path in every case, as `plugin/bin/unilens` will be there:
   - `"command": "/bin/sh"` with the script, as now; the research expects it to fail;
   - `"command": "${CLAUDE_PLUGIN_ROOT}/bin/a"` with `bin/a` and `bin/a.cmd`; `bin/b` with `bin/b.exe` (copy the whole
     publish folder and rename the apphost); `bin/c` with both `c.cmd` and `c.exe`, to see which wins. One report says
     that Claude Code resolves a name without an extension like `PATHEXT` does: `.exe`, then `.cmd`;
   - a `.cmd` that hands over to `powershell.exe -NoProfile -ExecutionPolicy Bypass -File x.ps1`. Check that the MCP
     bytes pass through both ways unchanged (non-ASCII text in a tool result, no byte order mark, no added `\r`).
     Record the cold and the warm start time, `Get-ExecutionPolicy -List`, and
     `$ExecutionContext.SessionState.LanguageMode` with Smart App Control in its current state;
   - the hook in shell form as now (`/bin/sh "${CLAUDE_PLUGIN_ROOT}/bin/unilens" hook claude-post-tool-use`), logging
     `$BASH_VERSION` or `$PSVersionTable` to see which shell ran it; and in exec form (`"args": [...]`) pointing at an
     `.exe`;
   - from Claude's Bash tool, and from its PowerShell tool, which file the name of a script in the plugin's `bin\`
     runs, and whether JSON with `<`, `>` and `"` in an argument arrives intact.

   Log `CLAUDE_PLUGIN_ROOT`, `CLAUDE_PLUGIN_DATA`, `CLAUDE_PROJECT_DIR` and `MCP_TIMEOUT` as each process receives them.
   The documentation says that most substituted paths use forward slashes (`C:/Users/…`), and that exec-form hooks
   and hooks run through PowerShell keep backslashes. What the exported variables hold is not documented. Code on
   Windows must accept `C:/…`, `C:\…` and, from Git Bash, `/c/…`.
2. **Whether the shared daemon survives its session.** Claude Code on Windows closes a server's stdin, and ends the
   server's process tree when it still runs 300 ms later (confirmed; since 2.1.296, and at once before). The daemon is
   a direct child of the proxy today (`DaemonClient.StartDaemon`), and the proxy reads stdin only after its first
   connection to a daemon, which can take 20 seconds (`StdioProxy.RunAsync`). Try, with `unilens status` after each:
   - two sessions on one project; close one; the daemon lives and the other session still answers;
   - with no daemon running, close a session 1–2 seconds after it started;
   - `/mcp` → Reconnect while a daemon is starting;
   - a cold `unilens call` from the Bash tool, stopped while it waits.

   Being in a job object decides nothing by itself: terminals and the desktop app put processes in jobs. A job holds
   the daemon only if the daemon dies with its session although the proxy that started it has already exited. To read
   it anyway, in PowerShell:
   `Add-Type -Namespace W -Name K -MemberDefinition '[DllImport("kernel32.dll")] public static extern bool IsProcessInJob(IntPtr p, IntPtr j, out bool r);'; $r = $false; [W.K]::IsProcessInJob((Get-Process -Id <pid>).Handle, [IntPtr]::Zero, [ref]$r) | Out-Null; $r`.

   If the owner uses the desktop app, repeat it there. That needs the probe in his real configuration (ask first, and
   uninstall it afterwards). User reports say that the app's MSIX container keeps every process it starts
   (unverified). Start a daemon from a desktop session, then from a terminal run `unilens status` and `unilens call`,
   and look for the `.sock` file under `%LOCALAPPDATA%\Packages`: the container may redirect writes under `AppData`,
   which holds `%TEMP%`.
3. **Inherited handles.** .NET 10 `Process.Start` on Windows calls `CreateProcess` with `bInheritHandles` set to TRUE
   (confirmed in the runtime source), so the daemon may hold its starter's pipes. Put a `unilens.json` with
   `{ "daemon": { "idleTimeout": "90s" } }` into a fixture copy and, with no daemon running, time
   `unilens call workspace_status --project <copy> | more` (`Measure-Command` in PowerShell, `time` in Git Bash). It
   passes when it ends within a few seconds while `unilens status` still lists the daemon. Ending only when the daemon
   exits, after about 90 seconds, is the bug.
4. **AF_UNIX sockets.** Twice: with the usual `%TEMP%`, and with `TMP` and `TEMP` set, in the shell that runs the
   clients, to a new folder with Cyrillic letters whose socket path comes close to the limit of 107 bytes of UTF-8
   (confirmed in the .NET source). `Path.GetTempPath()` reads `TMP` first, and the daemon inherits it. One report has
   `bind` succeed and `connect` fail for a non-ASCII path (unverified). It passes when `unilens status` still shows
   the daemon answering 15 seconds after it started, its log has no line `The socket … was removed` (the daemon checks
   the socket file every 5 seconds, and the file is a reparse point on Windows), and after `Stop-Process -Force` the
   next `unilens call` starts a daemon on the same path. Of `dotnet test`, the socket tests (`DaemonClientTests` and
   the proxy tests) must pass.

## Step 3: decisions to propose

Bring these to the owner with what the experiments showed. Wait for his answers before building.

1. **Entry points.** `.mcp.json` and `hooks.json` have no field that picks a command by operating system (confirmed),
   so one file must work everywhere. Three ways in reach the launcher, and each needs an answer:
   - **The MCP server** (`.mcp.json`). The options, with the Claude Code version each needs (reported):
     - an extensionless `"command": "${CLAUDE_PLUGIN_ROOT}/bin/unilens"`, resolved on Windows to `bin/unilens.exe` or
       `.cmd` beside the `sh` launcher (reported from 2.1.301), and on macOS and Linux run directly. That relies on the
       launcher's executable bit and `#!/bin/sh` line, which the current design avoids on purpose (architecture.md,
       "Claude Code plugin"), and on a home folder that is not mounted `noexec`;
     - a small native launcher `.exe` in `plugin/bin/`, for example a C# console program on .NET Framework 4.8, which
       every Windows 10 and 11 has. It is small, needs no PowerShell, also serves an exec-form hook, and is a binary
       in the repository that needs signing where Smart App Control is on;
     - an `.mcpb` bundle with `platform_overrides`, listed in `mcpServers` from 2.1.324. It is the only option that
       keeps `/bin/sh` on macOS and Linux, but whether Claude Code honours `platform_overrides` is not documented, and
       it does not cover the hook.
   - **The hook** (`hooks.json`). No shell-form command works in both Git Bash and PowerShell: a quoted path alone is
     not run in PowerShell, and `/bin/sh` does not exist there. Exec form (2.1.139 and later) needs a real `.exe` on
     Windows. A version before 2.1.139 ignores `args` and runs `command` alone in a shell, so the launcher would run
     with no command on every edit: make it print its usage then, without waiting or downloading. Requiring Git for
     Windows for the hook is a possible answer; it is the owner's choice.
   - **`unilens` from Claude's Bash and PowerShell tools.** Claude Code puts the plugin's `bin\` on their `PATH`, and the
     skill tells Claude to run `unilens call … --project`, or `sh "${CLAUDE_PLUGIN_ROOT}/bin/unilens"` when that
     fails. Git Bash runs the extensionless `sh` launcher by its shebang, before any `.cmd` or `.exe` beside it, and
     today it finds no platform there and exits with 127. Either the `sh` launcher gets one narrow branch for MINGW,
     MSYS and Cygwin that converts its own path (`cygpath -w`) and hands over to the Windows entry point with the same
     arguments (which also serves a Git Bash hook), or Windows reaches the twin another way. From the PowerShell tool
     the name resolves to a `.cmd`, which runs through `cmd.exe /d /s /c` and reads `< > & | % ^` in the JSON again;
     Windows PowerShell 5.1 also drops embedded double quotes from native arguments. Decide how `call` receives JSON
     safely there: a real `.exe` on `PATH`, or the arguments on stdin.

   A PowerShell launcher must also fit the start budget. `mcp` waits for a download until `MCP_TIMEOUT`/1000 − 22
   seconds after the launcher started, which leaves about 2 seconds beyond the proxy's 20-second first connection.
   The start of cmd and PowerShell, scanned by Defender and AMSI, and the first run of a freshly unpacked build come on
   top. So the twin counts its waits from its process's creation time. Every edit pays PowerShell's start unless the
   hook is an `.exe`. An execution policy set by Group Policy overrides `-ExecutionPolicy Bypass`. Where Smart App
   Control or WDAC is on, unsigned scripts run in ConstrainedLanguage mode, where calls such as
   `[Console]::OpenStandardInput()` fail (likely). The stand-in would then fail before `initialize`, the case it exists
   to prevent.

   Whatever the entry point, the Windows launcher keeps what the `sh` launcher does (architecture.md, "Claude Code
   plugin"):
   - answer `initialize` in every case, and serve the stand-in while a build downloads, writing UTF-8 without a byte
     order mark and with `\n`, past the console code page;
   - the lookup order and the variables `UNILENS_BIN`, `UNILENS_USE_RELEASE`, `UNILENS_DOWNLOAD`, `UNILENS_RELEASE_URL`,
     `UNILENS_RID`, and `UNILENS_LAUNCHER` set for the executable;
   - the data folder derived without `CLAUDE_PLUGIN_DATA`, as in the Bash tool (from `CLAUDE_CONFIG_DIR` and the
     plugin cache path);
   - the reserved commands `launcher`, `launcher fetch` and `__fetch-worker`, and the `MCP_TIMEOUT` budget;
   - a download worker started like the daemon (decision 2): through a starter, with no inherited handles. A child of
     the stand-in would end with its tree when the session closes;
   - the lock and its stale-lock rules, the cooldown and the previous build;
   - the cleanup of old builds without `ps`: rename a build folder to `trash.<pid>` first, and delete it only when the
     rename worked. A folder that holds a running `.exe` or a loaded DLL cannot be renamed (likely), while deleting its
     contents would remove what is not loaded and leave the marker and the locked `unilens.exe`, which the lookup then
     takes for a complete build.
2. **Starting the daemon detached.** On macOS and Linux the daemon detaches with `setsid`
   (`DaemonServer.DetachFromTerminal`), which Windows skips. Recommended: a short-lived starter in every case, not a
   direct start from the proxy. A proxy that is still connecting does not see its stdin close (experiment 2), and the
   same holds while it reconnects to a new daemon and for a stopped `unilens call`. The starter starts the daemon
   through `CreateProcessW` with no inherited handles (or an explicit handle list), `DETACHED_PROCESS` and
   `CREATE_NEW_PROCESS_GROUP`. It keeps the client's contract: the client reads `HasExited` and `ExitCode` of the
   process it started, where 0 means another daemon holds the lock and 1 means it failed (architecture.md, "Startup").
   So the starter keeps the daemon's handle, exits with the daemon's own code when it ends within a short window, and
   otherwise exits with a distinct "started" code once the daemon holds the lock and has written its instance file. A
   pid alone is not enough: a daemon that finds the lock taken is gone before the client can open it.
   - Stay on .NET 10 for this. .NET 11's `ProcessStartInfo.StartDetached` adds only `DETACHED_PROCESS`, which does not
     take the daemon out of the starting process's tree, so a starter is needed either way; its `InheritedHandles` is
     the handle list. .NET 11 is supported as long as .NET 10 (both until 2028-11-14), but the target framework is
     shared, so moving changes the runtime shipped to macOS and Linux and the OS floor the README takes from .NET 10.
   - Do not set `CREATE_BREAKAWAY_FROM_JOB` unless experiment 2 shows a job holds the daemon: `CreateProcess` fails with
     it in a job that does not allow breakaway, so try it and fall back. If the desktop app's container holds the
     daemon, create the starter with `PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY` set to
     `PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_ENABLE_PROCESS_TREE`, so that its children start outside the container.
     Users report that WMI `Win32_Process.Create` also escapes it; a process started that way does not get the caller's
     environment, so pass `UNILENS_HOME` and the temporary folder. Both are unverified under the desktop app.
   - Start the daemon with the state folder as its working directory, not the project root (`DaemonClient.cs` sets
     `WorkingDirectory = Identity.ProjectRoot`). On Windows a working directory blocks renaming or deleting that
     folder, for example `git worktree remove`. The daemon gets the root from `--project`; check that nothing in it
     reads the current directory.
3. **The socket.** Keep AF_UNIX if experiment 4 passes both times and the desktop app does not redirect the socket
   folder. Otherwise move the socket folder out of `AppData` (for example under the state root, within 107 bytes), or
   use named pipes (`PipeOptions.CurrentUserOnly`, one server through `FILE_FLAG_FIRST_PIPE_INSTANCE`), which have no
   length limit, no encoding question and no file to redirect. A pipe has no file, so the shutdown rule "the socket file
   disappeared" (architecture.md, "Shutdown") needs a replacement.
4. **Stopping a daemon that does not answer.** On macOS and Linux a client sends SIGTERM only to an orphan: the daemon
   did not answer, its socket file is gone, it holds the lock, and it started before its instance file was written
   (`IsProcessOf`). Windows skips that (`DaemonClient.cs:228`), and the signal is a libc P/Invoke (`:305`). Proposal:
   in exactly that case, `Process.GetProcessById(pid).Kill()`. Never kill a daemon that answered a stop: it may still
   be finishing its requests and a write it has started, for up to 10 + 3 + 60 seconds (`DaemonServer.cs:36-39`).
5. **Install from source.** A `scripts/install.ps1` like `install.sh`: publish `win-x64` or `win-arm64` and replace
   `%USERPROFILE%\.unilens\bin`. On Windows a running `.exe` or a loaded DLL can be renamed but not overwritten or
   deleted (confirmed), and a folder that holds one most likely cannot be renamed. Stopping the daemons does not free
   the folder: the proxies run from it, and a proxy whose daemon stopped starts a new one from its own executable at
   once (`StdioProxy` reconnects; `StartDaemon` uses `Environment.ProcessPath`). So either install into versioned
   folders and switch a pointer that the launcher reads, or make the proxy refuse to start a daemon while an install
   runs (the `.unilens-install` mark or `bin.old`, as the launcher checks) and ask the user to close the sessions.
6. **Signing.** Needed now if Smart App Control is on, and soon if it is in evaluation. Azure Artifact Signing starts
   at $9.99 a month, but its public-trust certificates are sold only to organizations in some countries (the US,
   Canada, the EU, the UK and a few others) and to individual developers in the US or Canada, after an identity check of
   1 to 30 business days. Check that the owner qualifies; otherwise price a code-signing certificate from a CA.
7. **The first release.** 0.1.0 is not published yet. Ask whether it waits for Windows. If 0.1.0 ships for macOS and
   Linux first, Windows starts with a later version, and a Windows install of 0.1.0 must show the stand-in's message
   that this platform has no build.

## What breaks today

From the audit; line numbers are as of commit `061e251`.

### Plugin entry points

- `plugin/.mcp.json` starts `/bin/sh` with the launcher. Native Windows has no such program, so the server fails
  before `initialize` and is skipped for 15 minutes (likely). The stand-in never runs.
- `plugin/hooks/hooks.json` runs `/bin/sh "${CLAUDE_PLUGIN_ROOT}/bin/unilens" hook claude-post-tool-use` in shell
  form. In Git Bash it reaches the launcher, which finds no platform and exits silently (likely). Without Git Bash it
  runs in PowerShell, where `/bin/sh` is not a command, and every edit shows a non-blocking hook error (likely).
  `tool_input.file_path` arrives with backslashes.
- In Claude's Bash tool, `unilens` runs the `sh` launcher, which exits with 127 (see decision 1).

### The launcher (`plugin/bin/unilens`)

POSIX `sh`. What fails in it on Windows (confirmed by reading):

- `case $0 in /*` takes `C:/…` for a relative path and prepends `$(pwd)`; the same happens to `CLAUDE_PLUGIN_DATA`;
- `detect_rid` knows no MINGW, MSYS or Cygwin, so no platform;
- the worker needs `setsid` or perl, and cleanup needs `ps -A -ww -o args=`, which MSYS `ps` does not support;
- the unpack knows `tar.gz` only.

For a Windows launcher:

- Detect Arm64 from the operating system, not from the process (see Step 1). `RuntimeInformation.OSArchitecture`
  (since .NET 7, so in pwsh 7) and `IsWow64Process2` report the real one (confirmed).
- curl.exe and `Invoke-WebRequest` add no Mark of the Web, and SmartScreen checks files that carry it when they are
  started through ShellExecute (likely; see Step 1 for the exception). So download with them and start the build
  through `CreateProcess`; never send users to download the zip in a browser.
- Windows PowerShell 5.1 aliases `curl` to `Invoke-WebRequest`; call `curl.exe`. `Get-FileHash` prints upper-case
  hex. Under Git Bash, GNU `tar` takes `C:` for a remote host without `--force-local`; System32 has bsdtar `tar.exe`
  (confirmed).
- Antivirus can hold a newly extracted file for a moment: retry the rename of a downloaded build (likely).
- Keep running programs out of `CLAUDE_PLUGIN_ROOT`: a file in use there blocks Claude Code from replacing that plugin
  version (confirmed in its troubleshooting page). Builds already live in `CLAUDE_PLUGIN_DATA`.

### Daemon start, stop and lifetime

- **Detach** (`src/Unilens/Daemon/DaemonClient.cs` `StartDaemon`; `DaemonServer.cs` `DetachFromTerminal`): see
  decision 2 and experiments 2 and 3. `unilens call` starts a daemon the same way.
- **Stop** (`DaemonClient.cs:228`, `:305`): see decision 4. An orphan whose socket file is gone stops itself within 5
  seconds (`DaemonServer.cs` `WatchSocketAsync`), if `File.Exists` sees the socket (experiment 4). A hung daemon keeps
  its lock indefinitely on Windows: nothing signals it, and its idle stop needs no open connection.
- **Instance file** (`src/Unilens.Core/Instances/DaemonInstance.cs`): it is written as `path.tmp` and then moved over
  the old file. Clients poll that file with `File.ReadAllText`, which does not allow deletion, and antivirus may hold
  it. Then the move throws and the daemon exits with code 1 (likely). Read it with `FileShare.ReadWrite |
  FileShare.Delete`, and retry the move.
- **Log rotation** (`src/Unilens/Daemon/FileLoggerProvider.cs:19-22`): once the log is over 10 MB, it is moved to
  `.1` outside any try (`DaemonServer.cs:57`, before the try at `:64`). While an editor or `Get-Content -Wait` holds
  it, every daemon start then fails with code 1 and nothing in the log (likely). Catch the failure, and keep appending.
- **Lock** (`src/Unilens/Daemon/DaemonServer.cs:179` `TryAcquireLock`): it catches `IOException` only. An
  `UnauthorizedAccessException`, for example from a lock file that something else is deleting, escapes before the log
  exists (`:52`), so the daemon exits with code 1 and no log line (likely, rare). Catch both and log a reason.

### Files, locks and encodings

- **Analyzer DLLs stay locked** (`src/Unilens.Core/Workspace/AnalyzerCatalog.cs`: `LoadFromAssemblyPath` in a
  context that is not collectible). This holds the Unity editor's source generators, analyzers in
  `Library/PackageCache` and `Assets`, and the bundled ones in `.unilens\bin\analyzers`. While a daemon runs, Unity
  cannot update or remove those packages and Unilens cannot be reinstalled (likely). Load from a copy, or with
  `LoadFromStream` from bytes read with `FileShare.ReadWrite | FileShare.Delete`.
- **Readers that block saves.** `File.ReadAllText`, `ReadAllBytes` and `ReadLines` do not allow deletion. Unity, IDEs
  and git save by writing a temporary file and renaming it over the original, which Windows refuses while Unilens
  reads it. Scenes and prefabs are read in parallel, so a save in Unity can collide with a scan (likely). Affected:
  `TextFiles.cs`, `AssetUsageFinder.cs`, `UnityScriptLocator.cs`, `AssetReferenceService.cs`,
  `PackageSourceLocator.cs`, `ProjectFileReaders.cs` (`ReadLines` at about line 174), `GitWorktrees.cs`,
  `WorktreeProjectFiles.cs`, `UnityProjectLoader.cs`, `UnilensConfiguration.cs` and `DaemonInstance.cs`. Several
  readers already pass `FileShare.ReadWrite | FileShare.Delete` (`UnityMetaFiles.cs`, `UnityAssemblyRules.cs`,
  `AssetContentScanner.cs`, `WorktreeProjectFiles.cs`, `ProjectFileReaders.cs`). Use one shared helper for all.
- **Atomic writes** (`src/Unilens.Core/Workspace/TextFiles.cs:268`): the Windows fallback to a rewrite in place catches
  `IOException` only. Replacing a file that another program holds open usually fails with access denied, which .NET
  reports as `UnauthorizedAccessException`, so the rename or format fails (likely). Add it to the `when` filter. The
  temporary file is already removed in `finally`.
- **Watched folders stay locked.** File watchers hold the folders they watch, and the daemon's working directory holds
  the project root (see decision 2). So a worktree cannot be removed while its daemon runs (likely). Document it, and
  make stopping easy.
- **Directory change events** (`src/Unilens.Core/Workspace/ProjectFileWatcher.cs`, `ProjectSession.Sync.cs`): on
  Windows a file created or deleted in a folder also raises Changed for the folder, which triggers a recursive rescan
  of it on every save (likely). Ignore Changed on folders, or rescan only for `.asmdef`/`.asmref` changes.
- **Hook input** (`src/Unilens/Commands/ClientCommands.cs:230`, `Console.In.ReadToEndAsync`): `Console.In` decodes
  with the console's code page (OEM, such as 866), while Claude Code sends UTF-8. A non-ASCII path is garbled, and the
  hook silently finds no project (confirmed in the runtime source). Read `Console.OpenStandardInput()` through a
  `StreamReader` with `new UTF8Encoding(false)`, as `StdioProxy` does.
- **Console output** of `call`, `status` and the proxy's stderr lines uses the OEM code page. When output is
  redirected, write UTF-8 bytes to `OpenStandardOutput`/`OpenStandardError`, as the hook's output already does. Do not
  set `Console.OutputEncoding`: it changes the code page of the whole console.
- **Line endings** (`TextFiles.GetFormat`, about line 212): the ending comes from `.editorconfig`, then the existing
  file, then the new text, and only then `Environment.NewLine`, which is `\r\n` on Windows. Written files are
  normalized to one ending. Use `\n` for that last fallback. Texts from the Roslyn formatter in previews may still hold
  `\r\n` on Windows; check the tests that compare them (unverified).

### Paths

- **One project, several daemons** (`src/Unilens.Core/PathUtilities.cs` `GetRealCase`): the drive letter's case is
  not normalized, and 8.3 short names (`C:\Users\RUNNER~1\…`, the GitHub runner's `%TEMP%`) are not expanded. The
  same project can then hash to different instance ids (likely). Canonicalize with `GetFinalPathNameByHandle`, or
  upper-case the drive and expand with `GetLongPathName`.
- **Home folder guard** (`src/Unilens.Core/Projects/ProjectRootLocator.cs:166-167`): compares with
  `StringComparison.Ordinal`, so `c:\users\x` does not match `C:\Users\x`, and the search may run from a home
  folder (confirmed). Use `OrdinalIgnoreCase` where paths are case-insensitive, as the rest of the path code does.
- **MSYS paths** (`ProjectSession.cs` `ToRelativePath`/`ToAbsolutePath`, `GitWorktrees.cs`): `Path.IsPathRooted` takes
  `/c/Users/…` from an agent in Git Bash as a rooted path on the current drive (likely). Convert `/c/…` and
  `/mnt/c/…` when the result exists, or answer with a clear message; prefer `Path.IsPathFullyQualified`.
- **Home** (`DaemonInstance.cs`, `scripts/install.sh`, the launcher): the C# code uses `%USERPROFILE%`, the scripts
  `$HOME`, which Git Bash may set elsewhere. Use one rule on Windows, `%USERPROFILE%\.unilens` or `UNILENS_HOME`.
- **Long paths**: .NET passes no application name to `CreateProcess`, so the executable's path must stay under 260
  characters (confirmed). A build is at most 62 characters below its folder (measured), so
  `%USERPROFILE%\.claude\plugins\data\unilens-unilens\builds\unilens-X.Y.Z-win-x64\` fits.

### Sockets

- AF_UNIX stream sockets work on Windows 10 1803 and later, and in .NET (confirmed). Unilens uses none of what Windows
  lacks (`SCM_RIGHTS`, autobind, `socketpair`).
- The socket folder is `%TEMP%\unilens` (`DaemonInstance.cs` `DefaultSocketDirectory`). It is created without an ACL,
  and `CheckSocketDirectory` returns true on Windows without any check (confirmed). `%TEMP%` is private to the user
  by default, so the risk is low. Check that the owner is the current user and that the folder is no reparse point,
  or create it with an ACL for the current user only.
- See experiment 4 and decision 3 for the path limit, non-ASCII paths and the reparse-point socket file.

### Scripts, CI and releases

- `.github/workflows/ci.yml` has no Windows leg. Besides `dotnet test`, every leg of its test job runs
  `scripts/check-release.sh`, a loop over `scripts/test-launcher.sh` and `scripts/package.sh`, written for `sh`. A
  Windows leg needs `if: runner.os != 'Windows'` on those or Windows versions of them. The `run` shell on Windows
  runners is pwsh unless a step says `shell: bash` (Git Bash).
- `.github/workflows/release.yml` builds `osx-arm64`, `osx-x64`, `linux-x64` and `linux-arm64` (confirmed). Its build
  job runs the launcher tests and `scripts/package.sh "$RID"` and uploads `dist/*.tar.gz` (`:79-96`). The publish job
  lists and name-checks `unilens-*.tar.gz`, sums them (`:124-133`) and releases them (`:145`); the verify job runs on
  the four. Add `win-x64` on `windows-2025` and `win-arm64` on `windows-11-arm` (free for public repositories, as this
  one is), pack `unilens-X.Y.Z-win-<arch>.zip`, take `.zip` into each of those steps and into
  `scripts/check-release.sh`, and add Windows verify jobs.
- The SDK step names `dotnet-version: '11.0.x'`; keep that on Windows. With only `global-json-file`, setup-dotnet reads
  `rollForward: latestMajor` as any SDK and installs only the LTS one (confirmed by a failed run). The windows-2025 and
  windows-11-arm images include SDK 11.0.100 (confirmed by their image lists).
- `scripts/package.sh` (no Windows platform, `-x unilens`, `chmod`, `tar.gz` only) and `scripts/check-install.sh`
  (`env -i`, which on Windows removes `SystemRoot` that Winsock needs, plus `ps -o`, `mkfifo` and `codesign`) need
  Windows versions or Windows branches.
- `scripts/test-launcher.sh` stays a macOS and Linux test; the Windows launcher needs its own test with the same
  cases.
- `dotnet publish src/Unilens -c Release -r win-x64 --self-contained` builds on macOS (239 files, 101 MB, `unilens.exe`
  and `analyzers\`; confirmed). `win-arm64` has not been built yet.

### Tests

- `tests/Unilens.Core.Tests/Instances/DaemonInstanceTests.cs:98` asserts that the socket folder is not
  `%TEMP%\unilens`, which is the Windows default, so it fails there (confirmed).
- Symbolic link tests (`DaemonInstanceTests`, `PathUtilitiesTests`, `ProjectRootLocatorTests`,
  `WorktreeSessionTests`) need Developer Mode or administrator rights. GitHub's Windows runners run as administrator.
  Skip them when a link cannot be created, or use junctions for folders.
- `DaemonClientTests` skips its orphan and stop tests on Windows and starts `sleep`, which Windows lacks.
- `scripts/check-install.sh` covers the daemon start, `call` and `stop --all` end to end, through the launcher from a
  release archive, in every CI leg, release build and verify job; its Windows version brings that for free. The hook,
  `status`, and `mcp` inside a project have no end-to-end test; a Windows smoke test should add them.

## Order of work

1. Survey, experiments and the decisions above. Stop for the owner's answers.
2. A Windows leg in `ci.yml` (`windows-2025`, and `windows-11-arm` once x64 is green): build and test. Fix the
   failing tests.
3. The small fixes, each reproduced on Windows first when it can be: hook input and console output encodings, atomic
   write fallback, shared readers, log rotation, instance file, lock, home folder guard, path identity, directory
   events.
4. The daemon on Windows: detached start, working directory, stop fallback, socket folder check.
5. Windows packaging: the zip, its `SHA256SUMS` line, the Windows check-install.
6. Entry points and the Windows launcher, as decided. Test the download against `UNILENS_RELEASE_URL=file:///…` or
   `http://127.0.0.1:<port>` serving the zip from step 5 ([development.md](development.md#the-claude-code-plugin)
   shows the release path on macOS).
7. `release.yml`: build and verify `win-x64` and `win-arm64`. Then a dry run, with the owner's go.
8. Install from source on Windows.
9. Analyzer loading without file locks.
10. The README's requirements (Windows versions, the minimum Claude Code version), plugin/README.md,
    `plugin/skills/unilens/SKILL.md` (a PowerShell example and the fallback command), and the launcher's advice that
    names `install.sh`. Then delete this file.
11. The release, when and as the owner decides (decision 7). Run the acceptance items that need a published release
    after `master` names it.

## Acceptance on the Windows machine

Before a release, in a scratch `CLAUDE_CONFIG_DIR` (the owner logs in once) with the marketplace added from the clone,
`UNILENS_HOME` set, and `UNILENS_USE_RELEASE=1` with `UNILENS_RELEASE_URL=file:///…` serving the Windows zip and its
`SHA256SUMS`; in the CLI and, if he uses it, the desktop app:

- With no build yet, the first session serves the stand-in and downloads; after `/mcp` reconnects, the real server
  answers; the next session starts the build at once. Offline, the first session serves the stand-in, and the next
  one with the network downloads. A version without a Windows zip serves the stand-in with that message.
- In a copy of a Unity project: `find_symbol`, `get_diagnostics`, `find_asset_references`, and `rename_symbol` with
  and without `preview`.
- The hook: an edit that breaks a `.cs` file brings diagnostics; a clean edit is silent and adds no more than an
  agreed number of milliseconds. No hook error appears on any edit. For a machine without Git Bash, ask the owner how
  to try it; never uninstall Git.
- From Claude's Bash tool and its PowerShell tool: `unilens call find_symbol '{"query": "List<int>"}' --project <copy>`
  answers and leaves no stray file, and `unilens launcher fetch` works.
- Two sessions on one project share one daemon (`unilens status`), also a CLI session with a desktop session; closing
  one keeps the daemon and the other session working; with `"idleTimeout": "2m"` in the copy's `unilens.json` it
  exits after two idle minutes.
- With no daemon running, `unilens call workspace_status | more` returns right after printing.
- `unilens stop` stops a daemon; an orphan whose socket file is gone is stopped too.
- A `.cs` file whose path has Cyrillic letters, through the hook and the tools, and everything above with `TMP`,
  `TEMP` and `UNILENS_HOME` set to Cyrillic folders.
- Unity open on the same copy: saving scripts, scenes and prefabs while Unilens scans gives no sharing violation in
  Unity's console; changing the version of a package that ships an analyzer or a source generator resolves without
  errors.
- `git worktree remove` while that worktree's daemon runs behaves as documented.
- A reinstall from source while a session runs.
- In the desktop app, no console window appears for the server, the hook, the daemon or the download worker.
- No errors in the MCP log or the daemon log.

After the owner publishes a release with Windows builds, with his go, in his real configuration: a clean install from
the GitHub marketplace, and a plugin update while a session runs.

On every platform: the release verify jobs pass for both Windows architectures, including the one this machine lacks;
on macOS and Linux the plugin, installed from the GitHub marketplace and from a local folder, serves its tools and the
hook reports diagnostics; `scripts/test-launcher.sh` and shellcheck pass; and the owner has checked his Mac.

## Sources

- Claude Code documentation: [MCP](https://code.claude.com/docs/en/mcp) (plugin servers, how a stdio server is
  stopped, the 15-minute skip), [hooks](https://code.claude.com/docs/en/hooks) (shell and exec form on Windows, the
  `shell` field, the Bash tool without Git Bash), [plugin components](https://code.claude.com/docs/en/plugins/components),
  [plugin reference](https://code.claude.com/docs/en/plugins/manifest-reference) (variables and path separators),
  [plugin troubleshooting](https://code.claude.com/docs/en/plugins/troubleshooting),
  [setup on Windows](https://code.claude.com/docs/en/setup), [environment variables](https://code.claude.com/docs/en/env-vars).
- Reports in [anthropics/claude-code](https://github.com/anthropics/claude-code/issues): 106087 (command resolution
  and the `.cmd` beside a script), 91526 (`.cmd` run through `cmd.exe /d /s /c`), 91581 and 105676 (failed server
  starts and logs), 102907 (`taskkill /T /F` for a process tree), 53247 (the desktop app's container).
- .NET: `Process.Windows.cs` in dotnet/runtime release/10.0 (inherited handles); `SafeProcessHandle.Windows.cs` in
  release/11.0 (`StartDetached`); [process API changes in .NET 11](https://devblogs.microsoft.com/dotnet/process-api-improvements-in-dotnet-11/);
  `UnixDomainSocketEndPoint.Windows.cs` (108-byte `sun_path`); `ConsolePal.Windows.cs` (console encodings);
  the [support policy](https://dotnet.microsoft.com/platform/support/policy/dotnet-core) and the
  [supported OS versions of .NET 10](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md).
- Windows: [process creation flags](https://learn.microsoft.com/windows/win32/procthread/process-creation-flags),
  [job objects](https://learn.microsoft.com/windows/win32/procthread/job-objects),
  [`UpdateProcThreadAttribute`](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute)
  (the desktop app policy), [AF_UNIX on Windows](https://devblogs.microsoft.com/commandline/af_unix-comes-to-windows/),
  [Smart App Control](https://learn.microsoft.com/windows/apps/develop/smart-app-control/test-your-app-with-smart-app-control),
  [Artifact Signing](https://learn.microsoft.com/azure/artifact-signing/quickstart),
  [GitHub-hosted runners](https://docs.github.com/actions/reference/runners/github-hosted-runners).

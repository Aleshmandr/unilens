# Native Windows: the plan

Unilens runs on macOS and Linux. This is the plan for native Windows (x64 and Arm64): the server, the Claude Code
plugin, the release builds and the install from source. It was written on macOS on 2026-12-06 from the code and the
documentation of Claude Code, .NET and Windows. On 2026-12-07 a Windows machine was surveyed and a first round of
experiments ran on it, the owner answered the questions they raised, and a second round of experiments followed; this
file records them. The work happens on the branch `windows`.

Each finding says how sure it is: **measured** (seen on the Windows machine; the tag says where, see below),
**confirmed** (seen in the code or stated by the documentation), **likely** (follows from them, or from reports),
**unverified** (a guess to test).

Each step of the work updates [architecture.md](architecture.md), [development.md](development.md) and `CHANGELOG.md`
(under `Unreleased`) in its own change, as [AGENTS.md](../AGENTS.md) requires. The entry points (step 8 of the order of
work) also update the [README](../README.md), [plugin/README.md](../plugin/README.md) and the skill. This file is
deleted when Windows ships.

## Rules for this work

These are the owner's rules. When one gets in the way, ask him instead of working around it.

- All Windows work happens on the branch `windows`, started from `master`. Commit and push only when he says so. He
  often commits and pushes himself, through the Fork client. A push that changes `.github/workflows/*` needs a token
  with the `workflow` scope; when a push from the terminal is refused for that reason, he pushes from Fork.
- End each step of the order of work with `dotnet build` and `dotnet test` green on this machine (apart from the
  expected failures under Tests below), `git diff --stat` and a short report, and ask him to commit it. Do not start
  the next step on top of uncommitted work. After he pushes, follow CI with `gh run watch` when `gh` is installed and
  signed in; otherwise ask him for the result.
- Code, documentation, `CHANGELOG.md` and commit messages are in English, as the repository is.
- Never push a `v*` tag or publish a release without his word. A dry run (Actions → Release → Run workflow, on the
  branch `windows` for the Windows builds) builds every platform and publishes nothing. Ask before you start one.
- Install no software (an SDK, a runtime, Git for Windows, PowerShell 7, `gh`, Process Explorer, a Unity version)
  without asking. Never uninstall anything, and never change a security setting such as Smart App Control: turning it
  off cannot be undone without reinstalling Windows.
- macOS and Linux are the shipped platforms; keep them working. `plugin/.mcp.json`, `plugin/hooks/hooks.json`, the
  launcher `plugin/bin/unilens`, the scripts and the workflows are shared by every platform. The launcher tests
  (`scripts/test-launcher.sh`) and shellcheck run on macOS and Linux only, in `ci.yml` and in the build job of
  `release.yml`. The owner checks a change of a shared entry point on his Mac himself, in a separate copy.
- Keep his setup untouched while you experiment:
  - run development builds published outside the clone, each into a new numbered folder: a running `unilens.exe`
    locks its folder until every session that uses it has ended and its daemon has stopped (`unilens stop`);
  - in every check set `UNILENS_HOME` and either `UNILENS_BIN` or `UNILENS_USE_RELEASE=1`, not only
    `CLAUDE_CONFIG_DIR`: otherwise the launcher takes `%USERPROFILE%\.unilens\bin` and the real state folder. Under
    the desktop app `UNILENS_HOME` and `TMP` must lie outside `AppData` (see the container below), so a folder under
    `%LOCALAPPDATA%` does not serve;
  - load a plugin under test in a scratch `CLAUDE_CONFIG_DIR`, or for one session with `claude --plugin-dir` where
    Unilens is not installed (two plugins named `unilens` conflict);
  - ask before you install anything into his real Claude Code configuration or into `%USERPROFILE%\.unilens`, and
    remove it afterwards.
- Never change files in his Unity projects. Use the test fixtures, or a copy of a project. The exception is his project
  `Last-Round` (Unity 6000.0.77f1), which the checks with Unity may use directly; nothing is committed there.
- [architecture.md](architecture.md) is the design of record: propose a change to it before you build one.
- Say plainly what you checked on Windows and what you did not. Tag every measured finding with the Windows build,
  the runtime and where it ran (inside the desktop app's container or outside it). The machine is an Insider build
  below the .NET 10 floor, so do not generalize from it.

## The machine

- Windows 11 Enterprise 22H2, build 22624.1755 (Insider Beta channel), x64 (Intel). Below the floor of .NET 10's
  [supported OS versions](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md) (Windows 11
  24H2, or 23H2 in Enterprise and Education); .NET 10 runs on it anyway.
- Smart App Control off (`VerifiedAndReputablePolicyState` 0). SmartScreen for apps off; "Choose where to get apps" is
  not set (anywhere). Defender real-time protection on. Developer Mode off and the user is not an administrator, so
  symbolic links cannot be created. `LongPathsEnabled` 1.
- Code pages: ACP 1251, OEMCP 866, no UTF-8 option. The consoles of Claude's tools use 65001; the processes Claude Code
  starts for servers and hooks get 866.
- User name in ASCII. `TEMP` and `TMP` in the desktop app's environment are in the 8.3 form
  (`C:\Users\ALEXAN~1\AppData\Local\Temp`); `Path.GetTempPath()` of .NET 10 returns the long form.
- Git for Windows 2.43.0 (x86_64); Claude Code finds Git Bash. `bash.exe` first on `PATH` is WSL's.
- Claude Code: the desktop app 6.28899.6 (MSIX package `Claude_pzs8sxrjxfjjc`) with Claude Code 2.1.330, both the Bash
  and the PowerShell tool. The owner installed the CLI 2.1.337 (`%USERPROFILE%\.local\bin\claude.exe`) after the first
  round of experiments; it is not signed in yet, so the second round used it only for `claude mcp list`. Windows
  Terminal 1.25. Windows PowerShell 5.1 only (FullLanguage; execution policy RemoteSigned for the current user, no Group
  Policy). No `pwsh`, no `gh`.
- .NET SDKs 6.0.401, 9.0.301 and 11.0.100; runtimes 3.1, 6, 8, 9 and 11.0.0. No .NET 10 runtime, so `dotnet test` runs
  the net10.0 tests on .NET 11 (roll forward); the owner keeps it that way (decision 10). .NET Framework 4.8.1.
- Unity editors 2019.2.0b6, 2022.3.62f2 and 6000.0.77f1.

## What the experiments showed (first round)

Every measurement is on build 22624.1755. Tags name the runtime of the program measured and where it ran:

- **.NET 10.0.15**: a self-contained `win-x64` publish of Unilens (commit `a56eeb6`), or a self-contained net10.0
  socket probe;
- **Fx 4.8.1**: a probe on .NET Framework 4.8.1 built with the in-box `csc`, or Windows PowerShell 5.1;
- **.NET 11.0.0**: `dotnet test`;
- **CC 2.1.330**: the behaviour of Claude Code itself;
- **inside**: started from the desktop app's Code tab (a session, its tools, servers, hooks and their children);
  **outside**: started through WMI `Win32_Process.Create`, which stood in for a terminal. WMI was a test device only:
  the product never leaves the container that way (decision 3). Later rounds use the CLI in a real terminal.

### The desktop app's container

- Every process of a session runs in the app's MSIX container, although it has no package identity
  (`GetCurrentPackageFullName` fails). New files and folders written under `%LOCALAPPDATA%` and `%APPDATA%` land in
  `%LOCALAPPDATA%\Packages\Claude_pzs8sxrjxfjjc\LocalCache\{Local,Roaming}\…` and are invisible outside; writes to
  `%TEMP%` are not redirected. Claude Code's own MCP logs live there too. [22624 · Fx 4.8.1 · inside and outside]
- AF_UNIX sockets under `AppData`, `%TEMP%` included (Unilens's default socket folder `%TEMP%\unilens`): `bind`
  creates the file, `connect` fails with WSAEINVAL, and nothing inside can delete the file (ERROR_CANT_ACCESS_FILE,
  1920); outside the same paths work, and outside can delete it. [22624 · .NET 10.0.15 · inside and outside] Other
  users report that `%TEMP%` works on build 26100, so this may belong to this Insider build; the rule "no sockets
  under `AppData`" stays anyway.
- End to end: a desktop session's Unilens with the default socket folder answered "could not start or reach its
  daemon" after 20 seconds; with `TMP` outside `AppData` it served every tool. A daemon killed inside leaves a socket
  file that no process inside can remove, and every later start inside fails ("Cannot listen on …") until something
  outside deletes it. [22624 · .NET 10.0.15 · inside]
- In folders outside `AppData` (under `C:\Users\<name>\`) sockets work inside and outside, and a socket created inside
  was used from outside. [22624 · .NET 10.0.15 socket probe · inside and outside] Not shown with Unilens: in the one
  attempt the desktop daemon had already died with its session, so the client outside started its own. That is the
  decisive experiment C below.
- Named pipes work across the boundary both ways: a server inside answered a client outside, and the reverse.
  [22624 · Fx 4.8.1 · inside and outside]
- Jobs: the app puts each session's processes in a job with flags 0x800 (`BREAKAWAY_OK` only), nested in an app-wide
  job with flags 0. Claude Code puts every stdio server and exec-form hook that it starts from an `.exe` into a job of
  its own with flags 0x3C00 (`KILL_ON_JOB_CLOSE`, `SILENT_BREAKAWAY_OK`, `BREAKAWAY_OK`,
  `DIE_ON_UNHANDLED_EXCEPTION`); one started through `cmd.exe` is not. A server's children leave that job silently but
  stay in the session's job. Commands of the PowerShell tool run in the session's job, commands of the Bash tool in the
  app-wide job. [22624 · Fx 4.8.1 · CC 2.1.330 · inside]
- `CREATE_BREAKAWAY_FROM_JOB` moves a child from the session's job to the app-wide job, but not out of the container
  (it still sees the virtualized `AppData`). In the app-wide job (the Bash tool, or a starter itself created with the
  flag) it fails with ERROR_ACCESS_DENIED (5), so a fallback without it is required. [22624 · Fx 4.8.1 · inside]
- `PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY`: 0x04 (`BREAKAWAY_OVERRIDE`, which means "start inside") changed nothing,
  as expected. 0x01 (`ENABLE_PROCESS_TREE`), which acts on the children of the process it is set on, was set on a
  starter: the starter's child stayed in the session's job and saw the virtualized `AppData`.
  [22624 · Fx 4.8.1 · inside] To be redone with the checks of decision 3 (experiment D).
- Session lifetime: archiving a session ends its `claude.exe` and servers at once, and within about 1 to 4 seconds
  the app kills every process left in the session's job. That took both Unilens daemons the session had started (no
  shutdown line in their logs). [22624 · .NET 10.0.15 · CC 2.1.330 · inside] A daemon that another session still used
  would die the same way, and that session's proxy would reconnect and start a new one (likely; no second session
  shared a daemon in these runs, see experiment B). Daemons in the app-wide job (started with
  `CREATE_BREAKAWAY_FROM_JOB`, from a server or from the PowerShell tool, or from the Bash tool) were still alive 31
  seconds after the archive. [22624 · Fx 4.8.1 · inside] Quitting or updating the app, a normal close and an idle
  hidden session were not tried (experiment B).

### Experiment 1: how Claude Code starts a plugin's server and hook

All [22624 · CC 2.1.330 · inside]. Server starts were also checked outside, with `claude mcp list` of the desktop
app's own `claude.exe` 2.1.330 in a scratch configuration started through WMI, and they behaved the same. Hooks and
Claude's tools were not run outside (that `claude.exe` was not logged in).

- `"command": "/bin/sh"` never starts: `CONNECTION_CLOSED`, and the server is written to `mcp-needs-auth-cache.json`
  and skipped for 15 minutes in every session.
- An extensionless `"command": "${CLAUDE_PLUGIN_ROOT}/bin/a"` beside `a.cmd` runs the `.cmd` as
  `cmd.exe /d /s /c "…\bin\a ^"mcp^" …"`; beside `b.exe` (a renamed copy of the whole Unilens publish) it runs the
  `.exe`, and the real server worked through it; with both, the `.exe` wins. The `.exe` gets the extensionless path as
  `argv[0]`.
- A `.cmd` handing over to `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File` works, ready about
  0.5 s after it was created (warm; a cold start after a reboot was not measured). A .NET Framework exe answered
  `initialize` 0.1 to 0.2 s after it was created.
- MCP messages arrive as UTF-8 without a byte order mark, with `\n` and non-ASCII text as raw UTF-8; non-ASCII results
  came back intact through `.cmd`, `.exe` and PowerShell.
- Claude Code 2.1.292 and later send `server/discover` (MCP 2026-07-28) first. A server that answers it gets no
  `initialize` and must hold `subscriptions/listen`; one that answers with an error (the probe, and the launcher's
  stand-in) gets `initialize` instead. That is normal.
- Servers and exec-form hooks get `CLAUDE_PLUGIN_ROOT`, `CLAUDE_PLUGIN_DATA` and `CLAUDE_PROJECT_DIR` with
  backslashes; shell-form hooks run by Git Bash get them with forward slashes, and `MSYSTEM=MINGW64`. `MCP_TIMEOUT` is
  not set; `TEMP` and `TMP` are in the 8.3 form. A server's working directory is the project folder. No console window
  appears for servers or hooks.
- Stopping a server (session end, `claude mcp list`): stdin closed, then the process tree killed 390 to 420 ms later
  if it still runs. The kill takes the server's direct children even outside its job (detached, broken away); a
  grandchild whose parent, a short-lived starter, has already exited survives. A `unilens mcp` proxy that is already
  connected exits by itself at end of input, so its daemon (a direct child) survives.
- Hooks, from a plugin folder whose path has a space and Cyrillic letters. The project and the edited files had ASCII
  paths, so a hook in a project with a non-ASCII path is still to test:
  - shell form as today (`/bin/sh "${CLAUDE_PLUGIN_ROOT}/bin/unilens" hook …`) runs through Git Bash
    (`bash.exe -c …`, then Git's `sh.exe`), 0.3 to 0.4 s slower to reach the program than exec form (three edits);
  - with `"shell": "powershell"` it runs as `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass
    -Command`; Claude Code rewrites `${CLAUDE_PROJECT_DIR}`, `${CLAUDE_PLUGIN_ROOT}` and `${CLAUDE_PLUGIN_DATA}` (only
    these) to `${env:…}`. A quoted path alone, without `&`, does not run;
  - exec form (`"command"` with `"args"`) runs an `.exe` directly, and for an extensionless name with an `.exe` beside
    it runs the `.exe`. Fastest; in a 0x3C00 job;
  - hook input is UTF-8 without a byte order mark, with backslash paths.
- The plugin's `bin\` is on the `PATH` of the Bash and the PowerShell tool, near its end, so an earlier `unilens` wins.
  `CLAUDE_PLUGIN_ROOT` and `CLAUDE_PLUGIN_DATA` are not set there. Git Bash runs the extensionless `sh` script (an
  exact name wins), and `'{"query": "List<int>", "q": "x\"y"}'` arrived intact. Windows PowerShell 5.1 resolves by
  `PATHEXT` (`.ps1` before `.cmd`): through a `.cmd` the JSON failed (`cmd` read `<` as a redirection); through an
  `.exe` it lost its embedded quotes.

### Experiment 2: whether the daemon survives its session

Besides the desktop results above, Claude Code's stop was emulated with `taskkill /T /F` 300 ms after closing stdin.
[22624 · .NET 10.0.15 · inside and outside] A proxy stopped 150 ms after it started took its daemon with it (2 of 2),
at 500 ms in 1 of 2; stopped after 1 to 2.5 s it had connected, exited at end of input, and the daemon lived. A cold
`unilens call` killed while it waited: daemon dead at 150 ms and 500 ms (2 of 2 each), alive at 1 s. `/mcp`
Reconnect and a stopped `unilens call` in the Bash tool were emulated this way, not done in the interface.

### Experiment 3: inherited handles

With `{"daemon": {"idleTimeout": "90s"}}`, a cold `unilens call workspace_status --project <copy> | more` took 113 s
through `cmd`, inside and outside; a PowerShell pipeline hung the same way. The daemon inherits the caller's stdout
pipe (`Process.Start` passes `bInheritHandles` TRUE). [22624 · .NET 10.0.15 · inside and outside] So a cold
`unilens call` from Claude's tools would hang until the daemon's idle timeout or the tool's own. .NET 11 inherits
handles the same way.

### Experiment 4: AF_UNIX socket paths

Outside, with the default `%TEMP%` and with `TMP` and `TEMP` set to a Cyrillic folder whose socket path is 106 bytes
of UTF-8: a cold `unilens call` answered in 1.6 s, the daemon still answered 17 s after it started (past three of
its 5-second checks of its socket file), its log has no "socket … was removed" line, and after
`Stop-Process -Force` the next `unilens call` started a daemon on the same path (the stale file is deleted). Inside,
with the Cyrillic folder outside `AppData`, the same; inside with the default `%TEMP%` it fails (above).
[22624 · .NET 10.0.15 · inside and outside] After each `unilens call`, the daemon logged a WARN with a stack trace,
`StreamServerTransport: transport message reading failed`, from SocketException 10054: the connection was reset
rather than closed. A `call` sends no `subscriptions/listen`, so this is not the WARN of the corrections below.
[22624 · .NET 10.0.15 · inside and outside] Whether macOS logs it was not checked. `status` and `call` output
redirected to a file is in the OEM code page (866), so Cyrillic paths are garbled. [22624 · .NET 10.0.15 · outside]

### Tests

`dotnet test` inside, at `3db8bf9`: 606 tests, 8 failed, 1 skipped. [22624 · .NET 11.0.0 · inside] Expected: the four
symbolic link tests and `DaemonInstanceTests.KeepsSocketPathsShortAndPrivate` (see Tests below). Three
`StdioProxyTests` time out: their AF_UNIX listener is under `%TEMP%`, and the cleanup then fails on the `.sock` file.
With `TMP` outside
`AppData`, two of them pass and `AnswersEveryRequestSentWhileReconnectingExactlyOnce` hangs. The likely cause is the
test itself, a mechanism that also reproduces on macOS: it writes 300 requests without reading the proxy's output,
the buffer of an anonymous pipe on Windows is 4 KB, and the proxy writes the errors to stdout while it holds
`_connectionLock` (`StdioProxy.cs`). To confirm by reading the output in parallel, and fix in the test (step 3).
Every run inside leaves in `%TEMP%` a `ulp-*` folder per failed proxy test, whose socket file nothing inside can
delete, and several `unilens-*` folders, which can be deleted once the test process has exited (files still open at
cleanup; cause not looked at). [22624 · .NET 11.0.0 · inside]

### Corrections to the first report

The owner's corrections; the findings above already read this way.

- The daemon already binds its socket and writes its instance file before it loads the workspace
  (`DaemonServer.RunLockedAsync`, before `session.StartLoading()`), about 130 ms after it starts. Nothing needs to move
  earlier. Here the bind came about 0.4 s after the daemon's first log line, with a freshly published build.
  [22624 · .NET 10.0.15 · outside]
- The WARN with a stack trace that the daemon logs when Claude Code's connection closes comes from the cancelled
  `subscriptions/listen` request. It happens on macOS too; it is not a Windows matter. (The reset WARN after a
  `unilens call`, under experiment 4, is another one.)
- Claude Code from 2.1.292 moves to MCP 2026-07-28 when a server answers `server/discover`; the stand-in's error answer
  makes it fall back to `initialize`, which is normal.
- Claude Code rewrites `${VAR}` to `${env:VAR}` for `CLAUDE_PROJECT_DIR`, `CLAUDE_PLUGIN_ROOT` and
  `CLAUDE_PLUGIN_DATA` only.
- "AF_UNIX under `AppData` does not work" was seen on build 22624 and is not general; the rule stays.
- The app may also close a hidden idle session, so the rule is "a process does not outlive its session".

## What the experiments showed (second round)

Step 2, on 2026-12-07, on build 22624.1755 with the desktop app 6.28899.6 (Claude Code 2.1.330) and the CLI 2.1.337.
Unilens is a self-contained `win-x64` publish of the branch with decision 2's first commit (.NET 10.0.15); the probe
runs on .NET Framework 4.8.1 and starts processes only with `CreateProcess`. Tags as in the first round, and:

- **CC 2.1.337**: the CLI. It is not signed in, so a CLI "session" here is `claude mcp list`, which starts every
  server, connects it (`server/discover`, or `initialize` for a server that answers that with an error) and stops it;
- **outside**: Windows Terminal, opened by a `.cmd` that `explorer.exe` hands to an Explorer outside the container
  (started through COM): not in a job, and it does not see the container's files. Like WMI in the first round, a test
  device only.

### A: the launcher hands over its stdio and exits: fails

- A launcher that started `unilens.exe mcp` with its three standard handles in `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` and
  exited 0.1 s later never connected: Claude Code reported `CONNECT_TIMEOUT` after 30 s, and nothing at the exit. The
  build behind it ran (it started the project's daemon) and was gone later. The same launcher waiting for the build
  connected and served the tools. [22624 · Fx 4.8.1 · CC 2.1.330 · inside]
- In the CLI the same server failed at once with `CONNECTION_CLOSED`, and the CLI wrote it into
  `mcp-needs-auth-cache.json`, the 15-minute skip. [22624 · Fx 4.8.1 · CC 2.1.337 · outside]
- An exec-form hook through that launcher: the program it started (the probe in hook mode, standing in for the build)
  read the hook input and wrote its result a second later, and Claude Code did not deliver it; the same program as the
  hook's own command was delivered. Claude Code takes
  the launcher's exit for the end of the hook. [22624 · Fx 4.8.1 · CC 2.1.330 · inside]
- So `unilens.exe` must run until the build exits: for the server, the whole session; for the hook, each call. What a
  running launcher costs in its plugin folder (a marketplace from a local folder runs the plugin in place, as a clone
  used as a marketplace does): the `.exe` cannot be replaced (in use) or deleted (access denied), but it and its folder
  can be renamed. `git checkout` of a commit that changes a running `.exe` (Git for Windows 2.43) printed `error: unable
  to unlink old 'probe2.exe': Invalid argument`, exited 0, moved `HEAD` and left the old file, shown as modified.
  [22624 · Fx 4.8.1 · inside] So a `git pull` in such a clone while a session runs moves `HEAD` but keeps the old
  launcher, with one error line and exit code 0; the old file stays after the session ends, shown as modified, until it
  is restored (`git checkout -- plugin/bin/unilens.exe`). Claude Code's own update cannot replace that plugin version
  either (confirmed in its troubleshooting page).

### B: how long a daemon lives: partly done

- Where a daemon lands: in the desktop app a server runs in Claude Code's job 0x3C00, a starter it creates in the
  session's job (0x800), and a daemon the starter creates with `CREATE_BREAKAWAY_FROM_JOB` in the app-wide job (0),
  inside the container. [22624 · Fx 4.8.1 · CC 2.1.330 · inside] In the CLI in Windows Terminal the server runs in a
  job 0x3C00, and the starter and the daemon in no job, outside the container; the breakaway flag succeeds there.
  [22624 · Fx 4.8.1 · CC 2.1.337 · outside]
- CLI: the daemon lived on after `claude mcp list` ended and its Windows Terminal window closed. [outside, as above]
- Desktop, a hidden session (never shown on screen) idle for about 15.7 minutes: it still ran, with its servers and
  daemons. [22624 · Fx 4.8.1 and .NET 10.0.15 · CC 2.1.330 · inside]
- Archiving was measured in the first round (daemons in the app-wide job lived); it was not repeated, since the app
  lets a session start another one only on the user's words.
- Not done yet: a normal close, quitting the app, an app update, VS Code's terminal, an idle hidden session over
  hours, and CLI sessions with a model. The desktop session is left running with two daemons in the app-wide job, each
  writing a heartbeat every second, for those cases. Also still running: the Unilens daemon started outside in C, which
  serves that session (socket in `%USERPROFILE%\.unilens\unilens`), and two probe daemons the CLI started;
  `%USERPROFILE%\.unilens` is removed once they stop.

### C: AF_UNIX across the container's boundary: passes

- The socket was in `%USERPROFILE%\.unilens\unilens\`, set through `TMP`, so one folder deeper than decision 4's
  default.
- A daemon started from a desktop session (inside, in the session's job) was reached from Windows Terminal by
  `unilens status`, by `unilens call workspace_status` (0.4 s) and by the servers of `claude mcp list`; no second
  daemon started. [22624 · .NET 10.0.15 · CC 2.1.337 · inside to outside]
- A daemon started from Windows Terminal (no job, outside) served the desktop session's two Unilens servers, which
  reconnected to it and answered `workspace_status`; no daemon started inside. The two proxies were suspended while
  the daemons changed, so that they could not start one inside first (a test device). [22624 · .NET 10.0.15 ·
  CC 2.1.330 · outside to inside]
- `unilens stop` from Windows Terminal of the first direction's daemon, with the desktop session's two Unilens servers
  connected (their proxies suspended), took 0.3 s (the fix in `3db8bf9`); it logs the `subscriptions/listen` WARN of
  each connection. [22624 · .NET 10.0.15 · CC 2.1.330 · inside to outside]

### D: `DESKTOP_APP_POLICY` 0x01 on the starter: no way out

- 0x01 on a starter created from the PowerShell tool, from the Bash tool, or from a server in a desktop session. The
  daemon, the starter's child, has no package (`GetCurrentPackageFullName` 15700), sees the container's files, and a
  new file it writes under `%LOCALAPPDATA%` lands in `LocalCache`: the same as without the attribute.
  [22624 · Fx 4.8.1 · inside]

### Tests outside the container

- `dotnet test` in Windows Terminal (outside, default `%TEMP%`, `--timeout 5m`): 605 of 607 tests reported, 5 failed
  (the four symbolic link tests and `KeepsSocketPathsShortAndPrivate`), and the run was aborted at its timeout with two
  tests unreported; the output does not name them. [22624 · .NET 11.0.0 · outside] No proxy test failed there, so
  their 10-second failures inside come from the container (sockets under `%TEMP%`; the first round saw two of them
  pass inside with `TMP` outside `AppData`), and tests hang outside too.
- Each proxy test alone, outside: all three passed in 2 s. `AnswersEveryRequestSentWhileReconnectingExactlyOnce` alone,
  8 runs outside: 4 passed in 2 s and 4 hung until a 60-second timeout. [22624 · .NET 11.0.0 · outside] Inside, with
  `TMP` outside `AppData`: 3 passed, 5 hung. [22624 · .NET 11.0.0 · inside] A hang that depends on timing, as the
  owner's explanation predicts; step 3 confirms it and fixes the test.

## Decisions

The owner's answers of 2026-12-07.

1. **Entry points: a launcher `.exe` and the extensionless command.** `plugin/bin/unilens.exe`, a C# console program on
   .NET Framework, beside the `sh` launcher; `.mcp.json` names `${CLAUDE_PLUGIN_ROOT}/bin/unilens` without an extension
   (Windows resolves the `.exe`, macOS and Linux run the script by its `#!/bin/sh` line); the hook in exec form with
   the same `.exe`. This is step 8 of the order of work, followed only by `scripts/install.ps1`, and it lands in the
   commit of the Windows release. Conditions:
   - First measure (experiment A) whether Claude Code keeps the server connected when the `.exe` hands its stdio to
     the build (an explicit handle list) and exits. If it does not, the `.exe` runs for the whole session from
     `CLAUDE_PLUGIN_ROOT`, where a running file blocks Claude Code from replacing that plugin version and blocks
     `git pull` in a clone used as a marketplace; describe that. Result: it does not, in the desktop app or the CLI, and
     not for the hook either; `git pull` is not blocked but leaves the old launcher in place. The costs are under the
     second round, experiment A.
   - Arm64: an AnyCPU .NET Framework exe can run as emulated x64 on Windows on Arm. Choose the build with
     `IsWow64Process2`, not `OSArchitecture` or `PROCESSOR_ARCHITECTURE`.
   - The launcher is built deterministically, with no commit hash (`IncludeSourceRevisionInInformationalVersion=false`,
     the pinned SDK, `PathMap`). CI rebuilds it and compares the bytes. The owner commits the `.exe`. It is not
     signed.
   - CI checks that `plugin/bin/unilens` has mode 100755 and `#!/bin/sh` as its first line, and the launcher tests
     also run it directly, as Claude Code will. On macOS a launcher without the executable bit puts the server into
     the 15-minute skip, and the stand-in does not run either. The same happens with a home folder mounted `noexec`,
     where today's `/bin/sh <launcher>` still serves the stand-in. This reverses the reason architecture.md ("Claude
     Code plugin") gives for `/bin/sh`; step 8 changes that text.
   - The minimum Claude Code version on Windows: check an older one with `claude mcp list` in a scratch configuration,
     or state 2.1.330. Reports date the resolution of an extensionless command to the `.exe` from 2.1.301.
   - The exec-form hook needs Claude Code 2.1.139 or later on every platform, since `hooks.json` is shared (reported).
     An older version ignores `args` and runs `command` alone in a shell, so the launcher starts with no arguments
     after every edit. With no arguments both launchers print one usage line and exit 0, with no lookup, wait or
     download. The README and architecture.md state the new minimum.
   - Two parts of the first report's proposal that this answer did not name; to confirm with the owner:
     - In Claude's Bash tool, `unilens` runs the `sh` launcher even with `unilens.exe` beside it (an exact name wins,
       measured). Under MINGW, MSYS and Cygwin the `sh` launcher hands over to `unilens.exe` in its own folder with the
       same arguments; JSON arrived intact through Git Bash (measured).
     - In Claude's PowerShell tool, `unilens` resolves to `unilens.exe`, and Windows PowerShell 5.1 drops the embedded
       quotes of a JSON argument (measured). `unilens call` on Windows takes its JSON from the raw command line
       (`GetCommandLineW`) before it parses its arguments, and the launcher passes its command line on verbatim.
       `Environment.CommandLine` does not serve: .NET rebuilds it from the parsed arguments (likely).
2. **`__start-daemon`, on Windows only** (macOS and Linux have `setsid`). The client starts a short-lived starter,
   which starts the daemon through `CreateProcessW` with no inherited handles, `DETACHED_PROCESS`,
   `CREATE_NEW_PROCESS_GROUP` and `CREATE_BREAKAWAY_FROM_JOB`, retried without the last where the job forbids it. The
   starter exits right after `CreateProcess` and a short window. If the daemon ended within it, the starter exits
   with the daemon's own code (0: another daemon holds the lock; 1: it failed). Otherwise it exits with a distinct
   code that means started, and the client waits for the instance file. A starter that waited longer could be taken by
   a tree kill together with the daemon.
   - On every platform, in its own commit at the start of the branch: the client hands the daemon an absolute
     `UNILENS_HOME` and starts it in the state folder, not the project root. That also fixes a relative `UNILENS_HOME`
     on macOS, which the daemon resolved against the project root.
   - The proxy keeps connecting before it reads stdin; no change "for every platform". If Windows still needs the
     proxy to read stdin at once after the short starter, that is a separate change with tests of the fallback server
     and of reconnection.
3. **The desktop app and the CLI.** Both must work. The owner works in the desktop app; for these checks he installed
   the CLI 2.1.337 and signs in to it himself.
   - A CLI session and a desktop session on one project share one daemon, whichever started it.
   - A daemon started from the CLI survives the end of its session and the closing of its terminal.
   - It is acceptable that a daemon started from the desktop app lives no longer than the app; the next session
     starts a new one. First check a daemon started with breakaway in five cases (experiment B), recording
     `IsProcessInJob` and whether it lives: the session archived, closed normally, the app quit, the app updated, and
     a hidden session idle for 15 minutes or more (one build of the app closed such sessions;
     [anthropics/claude-code#68625](https://github.com/anthropics/claude-code/issues/68625)). Check the CLI from
     Windows Terminal and from the terminal of VS Code.
   - Never leave the container or the job through WMI or the Task Scheduler.
   - Redo the `DESKTOP_APP_POLICY` experiment (D): 0x01 on the starter, and check the daemon, its child. Result: the
     daemon stays in the container (second round, experiment D).
4. **AF_UNIX or named pipes: the decisive experiment C first.** A socket in `%USERPROFILE%\.unilens`, a daemon started
   from the desktop app and a client from a terminal, and the reverse. Result: it passed both ways (second round,
   experiment C), so AF_UNIX stays.
   - If it passes, AF_UNIX stays, and on Windows only the default socket folder changes, to `%USERPROFILE%\.unilens`.
     The path is then 49 bytes plus the profile folder's name, so it fits the 107-byte limit while that name is at
     most 58 bytes of UTF-8 (106 bytes passed in experiment 4). Open: whether the socket folder then follows
     `UNILENS_HOME`. If it does not, every check with its own `UNILENS_HOME` puts its socket into the real
     `%USERPROFILE%\.unilens`; if it does, a long `UNILENS_HOME` needs a check of the limit.
   - If it fails, named pipes: with an explicit `PipeSecurity` for the user's SID (`PipeOptions.CurrentUserOnly`
     compares the owner of the token, which for an elevated token is Administrators, so elevated and normal sessions
     would not connect), with a random part of the name taken from the instance file, without `File.Exists` in the four
     checks that a daemon lives, and with tests of an elevated client against a normal daemon and the reverse.
5. **No `stop --force`.** With AF_UNIX the existing orphan rule (architecture.md, "A daemon that cannot be reached")
   holds on Windows too, with `Process.Kill` instead of SIGTERM, after checking that the pid is still the same process
   (its start time and path). A hung daemon is outside this work. A daemon that answered a stop and is finishing is
   never killed.
6. **Install from source: a fixed path, `%USERPROFILE%\.unilens\bin\unilens.exe`.** `scripts/install.ps1` runs
   `unilens stop --all`, then renames `bin` to `bin.old`; if the rename fails, it asks the user to close the sessions.
   No versioned folders: a proxy left in the old folder starts a daemon of its own version again, and new clients
   accept it. Step 9 of the order of work, after the entry points. Measured since: a folder can be renamed while a
   .NET Framework exe runs from it (second round, experiment A); a running `unilens.exe` was not tried. If its rename
   works too, `install.ps1` does not notice running sessions, whose proxies keep running from `bin.old`; the rename
   likely still fails while a process holds the folder or a file in it without delete sharing, such as a working
   directory inside it. To measure in step 9, and to settle with the owner how `install.ps1` then finds running
   sessions.
7. **Releases.** 0.1.0 is released from `master` for macOS and Linux. Windows starts with 0.2.0.
8. **No signing.** No paid certificate, no empty signing step in `release.yml`, no application to SignPath now. The
   README says that the Windows builds are not signed and do not run while Smart App Control is on. SignPath
   Foundation may be revisited after the first Windows release.
9. **The branch `windows`.** The owner checks macOS himself, in a separate copy.
10. **No .NET 10 runtime on this machine.** .NET 11 inherits handles as .NET 10 does, so it hides no bug. Experiments
    run on a self-contained `win-x64` publish, which carries .NET 10 as users get it.
11. **The proxy tests are fixed in step 3.** Run `dotnet test` once outside the container, from an ordinary terminal:
    two of the three failures likely come from the container. The third hangs because of the test (see Tests above):
    confirm by reading the output in parallel and fix the test. Give the tests a timeout before the Windows leg of CI.
    Result (second round): outside, no proxy test failed, each passed alone, and
    `AnswersEveryRequestSentWhileReconnectingExactlyOnce` alone hung in 4 of 8 runs outside and 5 of 8 inside; the full
    run outside still hung on two unnamed tests.

## The container and processes on Windows: rules

These rules go into [architecture.md](architecture.md) with the daemon on Windows (step 5).

- **A process does not outlive its session.** The app puts the processes of a desktop session in that session's job;
  only the commands of the Bash tool, and what they start, run in the app-wide job. The app ends the session's job
  when the session is archived (measured). A normal close was not tried, and the app may also close a hidden session
  that has been idle (experiment B). The daemon leaves the session's job with `CREATE_BREAKAWAY_FROM_JOB` (without it
  where the job forbids it) and then lives in the app-wide job; how long that job lives is experiment B's question.
- **Nothing shared lives under `AppData`.** New files written there from inside the app go to the package's
  `LocalCache` and are invisible outside, so the state root, the socket folder and downloads that both the desktop app
  and a terminal use are outside `%LOCALAPPDATA%` and `%APPDATA%`. Whether reads of files that exist outside see the
  real files was not checked.
- **No sockets under `AppData`**, `%TEMP%` included, whatever a given Windows build allows.
- **No way out through WMI or the Task Scheduler.** A daemon started from the desktop app stays in its container;
  `DESKTOP_APP_POLICY` 0x01 on its starter does not take it out (experiment D). It shares the daemon with terminals
  because the state root and the socket folder are outside `AppData` (experiment C).
- **Claude Code ends a stdio server's tree** about 400 ms after closing its stdin, direct children included even when
  they left its job. A process that must outlive the server is started by a starter that has already exited by then.
- **A child of a server leaves the server's job** (silent breakaway) but stays in the session's job.

## Experiments before building (step 2)

A server that closes before `initialize` is skipped for 15 minutes in every session. To retry at once, delete
`mcp-needs-auth-cache.json` in the configuration folder, reconnect it through `/mcp`, or rename the server;
`claude --debug-file <file>` shows the start.

Each answers a decision above. Record for each the Windows build, the runtime, the Claude Code version, and whether it
ran inside the desktop app or in a terminal (and which). Use the self-contained publish (decision 10) and the
isolation rules above. Stop and report the results before building anything.

Status after the second round: A and D are done, and C apart from removing `%USERPROFILE%\.unilens`; B lacks a
normal close, quitting and updating the app, VS Code's terminal, an idle hidden session over hours, and CLI sessions
with a model (the CLI is not signed in).

- **A. The launcher hands over its stdio and exits** (decision 1). A .NET Framework exe, started as a plugin's MCP
  server as `plugin/bin/unilens.exe` will be, starts the build with `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` holding its
  three standard handles and exits. Pass: Claude Code keeps the server, which answers `tools/list` and a tool call
  after the exe has gone, with no reconnection, in a desktop session and in a CLI session. Also try the exec-form hook
  through the same exe: whether Claude Code reads the build's output after the exe has exited. If the server is lost,
  describe what an exe that stays costs (decision 1).
- **B. How long a daemon lives** (decision 3). A starter that starts a daemon with `CREATE_BREAKAWAY_FROM_JOB`, falling
  back without it. The daemon writes a heartbeat line every second to a file outside `AppData`, so its end is known
  even when this session ends with the app. For each case record `IsProcessInJob`, the job's flags, and whether it
  lives and until when:
  - desktop: the session archived; closed normally; the app quit; the app updated (when an update is offered); a
    hidden session idle for 15 minutes or more;
  - CLI, from Windows Terminal and from VS Code's terminal: the session ended, then the terminal closed;
  - sharing: a daemon started by a desktop session serves a CLI session on the same project, and the reverse.
- **C. AF_UNIX across the container's boundary** (decision 4). The socket in `%USERPROFILE%\.unilens`, the daemon
  started from a desktop session and a client (`unilens status`, `unilens call`, a CLI session) in a terminal, then the
  reverse. Pass: every client reaches the daemon, and the daemon's 5-second check of its socket file never stops it.
  `%USERPROFILE%\.unilens` holds no `bin` during the test and is removed afterwards.
- **D. `DESKTOP_APP_POLICY` again** (decision 3). Set 0x01 (`ENABLE_PROCESS_TREE`) on the starter and check the daemon,
  its child: `GetCurrentPackageFullName`, and whether a new file it writes under `%LOCALAPPDATA%` is visible outside or
  lands in `LocalCache`.

## What breaks today

From the audit; line numbers are as of commit `061e251`, and still hold at `3db8bf9`. A finding marked measured here
repeats one above, which carries its tag.

### Plugin entry points

- `plugin/.mcp.json` starts `/bin/sh` with the launcher. Native Windows has no such program, so the server fails
  before `initialize` and is skipped for 15 minutes (measured, experiment 1). The stand-in never runs.
- `plugin/hooks/hooks.json` runs `/bin/sh "${CLAUDE_PLUGIN_ROOT}/bin/unilens" hook claude-post-tool-use` in shell
  form. In Git Bash it reaches the launcher (measured), which finds no platform and exits silently (likely). Without
  Git Bash it runs in PowerShell, where `/bin/sh` is not a command, and every edit shows a non-blocking hook error
  (likely). `tool_input.file_path` arrives with backslashes (measured).
- In Claude's Bash tool, `unilens` runs the `sh` launcher (measured), which finds no platform and exits with 127.
  The skill's fallback `sh "${CLAUDE_PLUGIN_ROOT}/bin/unilens"` runs the same launcher. See decision 1 (the hand-over
  under MINGW, to confirm).
- In Claude's PowerShell tool, Windows PowerShell 5.1 drops the embedded quotes of a JSON argument to an `.exe`
  (measured with a probe). See decision 1 (`GetCommandLineW`, to confirm).

### The launcher (`plugin/bin/unilens`)

POSIX `sh`. What fails in it on Windows (confirmed by reading):

- `case $0 in /*` takes `C:/…` for a relative path and prepends `$(pwd)`; the same happens to `CLAUDE_PLUGIN_DATA`;
- `detect_rid` knows no MINGW, MSYS or Cygwin, so no platform;
- the worker needs `setsid` or perl, and cleanup needs `ps -A -ww -o args=`, which MSYS `ps` does not support;
- the unpack knows `tar.gz` only.

For the Windows launcher (decision 1), which keeps what the `sh` launcher does (architecture.md, "Claude Code
plugin"):

- answer `initialize` in every case and serve the stand-in while a build downloads, writing UTF-8 without a byte order
  mark and with `\n`, past the console code page; answer `server/discover` with an error, as the stand-in does;
- the lookup order and the variables `UNILENS_BIN`, `UNILENS_USE_RELEASE`, `UNILENS_DOWNLOAD`, `UNILENS_RELEASE_URL`,
  `UNILENS_RID`, and `UNILENS_LAUNCHER` set for the executable;
- the data folder derived without `CLAUDE_PLUGIN_DATA`, as in the Bash tool (from `CLAUDE_CONFIG_DIR` and the plugin
  cache path);
- the reserved commands `launcher`, `launcher fetch` and `__fetch-worker`, and the `MCP_TIMEOUT` budget, counted from
  the process's creation time;
- a download worker started like the daemon (decision 2): through a starter, with no inherited handles;
- the lock and its stale-lock rules, the cooldown and the previous build;
- the cleanup of old builds without `ps`: rename a build folder to `trash.<pid>` first, so the lookup no longer sees
  it, then delete it, and retry the `trash.*` folders that kept files in use. A folder can be renamed while a program
  runs from it (measured, second round), so a rename that works does not mean the build is unused, and renaming a build
  in use would break it: its processes keep the old path to start a daemon from (`Environment.ProcessPath`) and to
  load the assemblies they have not loaded yet (likely). So remove only builds that no running process uses, as the
  `sh` launcher does with `ps`; on Windows the launcher can list the image paths of running processes
  (`QueryFullProcessImageNameW`) and removes nothing when that fails. Whether it sees processes on both sides of the
  container is to measure. Deleting a build's contents in place would remove what is not in use and leave the marker
  and the locked `unilens.exe`, which the lookup then takes for a complete build.

Further:

- Choose the architecture with `IsWow64Process2` (decision 1).
- curl.exe adds no Mark of the Web, and SmartScreen checks files that carry it when they are started through
  ShellExecute (likely). So download with it, start the build through `CreateProcess`, and never send users to
  download the zip in a browser. Windows PowerShell 5.1 aliases `curl` to `Invoke-WebRequest`; call `curl.exe`.
  System32 has bsdtar `tar.exe`, which unpacks a zip (confirmed).
- Antivirus can hold a newly extracted file for a moment: retry the rename of a downloaded build (likely).
- Keep running programs out of `CLAUDE_PLUGIN_ROOT`: a file in use there blocks Claude Code from replacing that plugin
  version (confirmed in its troubleshooting page). Builds already live in `CLAUDE_PLUGIN_DATA`. The launcher itself
  cannot leave: it runs as long as the build it started (experiment A, second round).

### Daemon start, stop and lifetime

- **Detach** (`src/Unilens/Daemon/DaemonClient.cs` `StartDaemon`; `DaemonServer.cs` `DetachFromTerminal`): the daemon
  is a direct child of the client, inherits its handles (experiment 3), runs in the client's job and container, and
  dies with a desktop session (experiment 2). See decision 2. `unilens call` starts a daemon the same way.
- **Working directory and state root**: fixed by decision 2's first commit. The daemon runs in the state root, with
  that root as an absolute `UNILENS_HOME`, instead of in the project root (a working directory blocks renaming or
  deleting that folder on Windows, such as `git worktree remove`).
- **Stop** (`DaemonClient.cs:228`, `:305`): Windows skips the orphan rule, and the signal is a libc P/Invoke. See
  decision 5. An orphan whose socket file is gone stops itself within 5 seconds (`DaemonServer.cs`
  `WatchSocketAsync`); `File.Exists` sees the socket file (measured, experiment 4).
- **Instance file** (`src/Unilens.Core/Instances/DaemonInstance.cs`): it is written as `path.tmp` and then moved over
  the old file. Clients poll that file with `File.ReadAllText`, which does not allow deletion, and antivirus may hold
  it. Then the move throws and the daemon exits with code 1 (likely). Read it with `FileShare.ReadWrite |
  FileShare.Delete`, and retry the move.
- **Log rotation** (`src/Unilens/Daemon/FileLoggerProvider.cs:19-22`): once the log is over 10 MB, it is moved to
  `.1` outside any try (`DaemonServer.cs:58`, before the try at `:65`). While an editor or `Get-Content -Wait` holds
  it, every daemon start then fails with code 1 and nothing in the log (likely). Catch the failure, and keep appending.
- **Lock** (`src/Unilens/Daemon/DaemonServer.cs:179` `TryAcquireLock`): it catches `IOException` only. An
  `UnauthorizedAccessException`, for example from a lock file that something else is deleting, escapes before the log
  exists (`:52`), so the daemon exits with code 1 and no log line (likely, rare). Catch both and log a reason.

### Files, locks and encodings

- **Locks that get in Unity's way** (step 6; required before any Windows release):
  - Analyzer DLLs stay locked (`src/Unilens.Core/Workspace/AnalyzerCatalog.cs`: `LoadFromAssemblyPath` in a context
    that is not collectible). This holds the Unity editor's source generators, analyzers in `Library/PackageCache` and
    `Assets`, and the bundled ones in `.unilens\bin\analyzers`. While a daemon runs, Unity cannot update or remove
    those packages and Unilens cannot be reinstalled (likely). Load them without locking the file, for example with
    `LoadFromStream` from bytes read with `FileShare.ReadWrite | FileShare.Delete`.
  - Referenced assemblies (`MetadataReference.CreateFromFile` in
    `src/Unilens.Core/Workspace/MetadataReferenceCache.cs:46`) keep the DLLs of `Library/ScriptAssemblies`,
    `Library/PackageCache` and `Assets` open (likely). Create them from a stream instead.
  - The watchers of `Library` and `Library/ScriptAssemblies`
    (`src/Unilens.Core/Workspace/ProjectFileWatcher.cs:216-217`) hold those folders, which Unity deletes and recreates
    (likely).
  - Checked with Unity open on a copy of a project: saving scripts, scenes and prefabs while Unilens scans, and changing
    the version of a package that ships an analyzer or a source generator.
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
- **Watched folders stay locked.** File watchers hold the folders they watch, so a worktree cannot be removed while its
  daemon runs (likely). Document it, and make stopping easy.
- **Directory change events** (`src/Unilens.Core/Workspace/ProjectFileWatcher.cs`, `ProjectSession.Sync.cs`): on
  Windows a file created or deleted in a folder also raises Changed for the folder, which triggers a recursive rescan
  of it on every save (likely). Ignore Changed on folders, or rescan only for `.asmdef`/`.asmref` changes.
- **Hook input** (`src/Unilens/Commands/ClientCommands.cs:230`, `Console.In.ReadToEndAsync`): `Console.In` decodes
  with the console's code page (866 here for hooks, measured), while Claude Code sends UTF-8 (measured). A non-ASCII
  path is garbled, and the hook silently finds no project (confirmed in the runtime source). Read
  `Console.OpenStandardInput()` through a `StreamReader` with `new UTF8Encoding(false)`, as `StdioProxy` does.
- **Console output** of `call` and `status` redirected to a file uses the OEM code page (measured, experiment 4); the
  proxy's stderr lines likely do too (`Console.Error`, same code page).
  When output is redirected, write UTF-8 bytes to `OpenStandardOutput`/`OpenStandardError`, as the hook's output
  already does. Do not set `Console.OutputEncoding`: it changes the code page of the whole console.
- **Line endings** (`TextFiles.GetFormat`, about line 212): the ending comes from `.editorconfig`, then the existing
  file, then the new text, and only then `Environment.NewLine`, which is `\r\n` on Windows. Written files are
  normalized to one ending. Use `\n` for that last fallback. Texts from the Roslyn formatter in previews may still hold
  `\r\n` on Windows; check the tests that compare them (unverified).

### Paths

- **One project, several daemons** (`src/Unilens.Core/PathUtilities.cs` `GetRealCase`): the drive letter's case is
  not normalized, and 8.3 short names (`C:\Users\RUNNER~1\…` on GitHub's runners, `C:\Users\ALEXAN~1\…` in the
  desktop app's `TEMP` here) are not expanded. The same project can then hash to different instance ids (likely).
  Canonicalize with `GetFinalPathNameByHandle`, or upper-case the drive and expand with `GetLongPathName`.
- **Home folder guard** (`src/Unilens.Core/Projects/ProjectRootLocator.cs:166-167`): compares with
  `StringComparison.Ordinal`, so `c:\users\x` does not match `C:\Users\x`, and the search may run from a home
  folder (confirmed). Use `OrdinalIgnoreCase` where paths are case-insensitive, as the rest of the path code does.
- **MSYS paths** (`ProjectSession.cs` `ToRelativePath`/`ToAbsolutePath`, `GitWorktrees.cs`): `Path.IsPathRooted` takes
  `/c/Users/…` from an agent in Git Bash as a rooted path on the current drive (likely). Convert `/c/…` and
  `/mnt/c/…` when the result exists, or answer with a clear message; prefer `Path.IsPathFullyQualified`.
- **Home** (`DaemonInstance.cs`, `scripts/install.sh`, the launcher): the C# code uses `%USERPROFILE%`, the scripts
  `$HOME`, which Git Bash may set elsewhere. On Windows the one rule is `%USERPROFILE%\.unilens` or `UNILENS_HOME`
  (decision 6).
- **Long paths**: .NET passes no application name to `CreateProcess`, so the executable's path must stay under 260
  characters (confirmed). A build is at most 62 characters below its folder (measured on macOS), so
  `%USERPROFILE%\.claude\plugins\data\unilens-unilens\builds\unilens-X.Y.Z-win-x64\` fits.

### Sockets

- AF_UNIX stream sockets work on Windows 10 1803 and later, and in .NET (confirmed; measured outside `AppData`).
  Unilens uses none of what Windows lacks (`SCM_RIGHTS`, autobind, `socketpair`).
- The socket folder is `%TEMP%\unilens` (`DaemonInstance.cs` `DefaultSocketDirectory`), under `AppData`, where sockets
  failed inside the desktop app (measured, 22624). It is created without an ACL, and `CheckSocketDirectory` returns
  true on Windows without any check (confirmed). See decision 4: the default moves to `%USERPROFILE%\.unilens` if
  experiment C passes; then check that the folder's owner is the current user and that it is no reparse point, or
  create it with an ACL for the current user only.

### Scripts, CI and releases

- `.github/workflows/ci.yml` has no Windows leg. Besides `dotnet test`, every leg of its test job runs
  `scripts/check-release.sh`, a loop over `scripts/test-launcher.sh` and `scripts/package.sh`, written for `sh`. A
  Windows leg needs `if: runner.os != 'Windows'` on those or Windows versions of them. The `run` shell on Windows
  runners is pwsh unless a step says `shell: bash` (Git Bash). The tests need a timeout before that leg (decision 11).
- With decision 1, CI also checks the mode and first line of `plugin/bin/unilens`, runs the launcher directly, and
  rebuilds `plugin/bin/unilens.exe` to compare its bytes.
- `.github/workflows/release.yml` builds `osx-arm64`, `osx-x64`, `linux-x64` and `linux-arm64` (confirmed). Its build
  job runs the launcher tests and `scripts/package.sh "$RID"` and uploads `dist/*.tar.gz` (`:79-96`). The publish job
  lists and name-checks `unilens-*.tar.gz`, sums them (`:124-133`) and releases them (`:145`); the verify job runs on
  the four. Add `win-x64` on `windows-2025` and `win-arm64` on `windows-11-arm` (free for public repositories, as this
  one is), pack `unilens-X.Y.Z-win-<arch>.zip`, take `.zip` into each of those steps and into
  `scripts/check-release.sh`, and add Windows verify jobs. No signing step (decision 8).
- The SDK step names `dotnet-version: '11.0.x'`; keep that on Windows. With only `global-json-file`, setup-dotnet reads
  `rollForward: latestMajor` as any SDK and installs only the LTS one (confirmed by a failed run). The windows-2025 and
  windows-11-arm images include SDK 11.0.100 (confirmed by their image lists).
- `scripts/package.sh` (no Windows platform, `-x unilens`, `chmod`, `tar.gz` only) and `scripts/check-install.sh`
  (`env -i`, which on Windows removes `SystemRoot` that Winsock needs, plus `ps -o`, `mkfifo` and `codesign`) need
  Windows versions or Windows branches.
- `scripts/test-launcher.sh` stays a macOS and Linux test; the Windows launcher needs its own test with the same
  cases.
- `dotnet publish src/Unilens -c Release -r win-x64 --self-contained` builds on macOS (239 files, 101 MB) and here (243
  files, 101 MB) [22624 · SDK 11.0.100 · inside]. `win-arm64` has not been built yet.

### Tests

- `tests/Unilens.Core.Tests/Instances/DaemonInstanceTests.cs:98` asserts that the socket folder is not
  `%TEMP%\unilens`, which is the Windows default, so it fails there (measured).
- Symbolic link tests (`DaemonInstanceTests`, `PathUtilitiesTests`, `ProjectRootLocatorTests`,
  `WorktreeSessionTests`) need Developer Mode or administrator rights; they fail here (measured, four tests). GitHub's
  Windows runners run as administrator. Skip them when a link cannot be created, or use junctions for folders.
- `StdioProxyTests`: see Tests under the first round of experiments, and decision 11.
- `DaemonClientTests`: its three orphan and stop tests return at once on Windows (confirmed), so they pass here
  without testing anything. [22624 · .NET 11.0.0 · inside] They start `sleep`, which Windows lacks; decision 5 needs
  Windows versions of them.
- `scripts/check-install.sh` covers the daemon start, `call` and `stop --all` end to end, through the launcher from a
  release archive, in every CI leg, release build and verify job; its Windows version brings that for free. The hook,
  `status`, and `mcp` inside a project have no end-to-end test; a Windows smoke test should add them.

## Order of work

1. The branch `windows` and this file with the decisions. Then, in its own commit on every platform: an absolute
   `UNILENS_HOME` for the daemon and the state folder as its working directory (decision 2).
2. The decisive experiments A to D: the launcher's hand-over of stdio, the daemon's lifetime, AF_UNIX across the
   container's boundary with the CLI, `DESKTOP_APP_POLICY`. Stop and report the results before building.
3. A Windows leg in `ci.yml` (build and test; `windows-11-arm` once x64 is green), the test fixes, and test timeouts.
4. The small fixes, each reproduced on Windows first when it can be: encodings (hook input, console output), readers
   with `FileShare.ReadWrite | FileShare.Delete`, the atomic write fallback, log rotation, the instance file, the lock,
   paths (home folder guard, path identity, MSYS paths) and directory events. Only for Windows, or with no change of
   behaviour on macOS and Linux.
5. The daemon on Windows: the starter, the working directory, the orphan rule, the socket folder; the container rules
   into architecture.md.
6. The locks that get in Unity's way: analyzers loaded without locking their files, metadata references from a stream
   instead of `CreateFromFile`, the watchers of `Library`. Required before any Windows release. Checked with Unity open
   on a copy of a project.
7. Windows packaging: the zip, its `SHA256SUMS` line, the Windows check-install, and the Windows builds in
   `release.yml`, Arm64 on `windows-11-arm`. A dry run only with the owner's go.
8. The entry points, after everything but `scripts/install.ps1`: `plugin/bin/unilens.exe`, the extensionless command
   in `.mcp.json`, the exec-form hook, the CI checks of decision 1, the hand-over under MINGW and `call`'s JSON (as the
   owner confirms them), and the README (unsigned builds, Windows versions, the minimum Claude Code version),
   plugin/README.md and `plugin/skills/unilens/SKILL.md`. Test the download against `UNILENS_RELEASE_URL=file:///…`
   or `http://127.0.0.1:<port>` serving the zip from step 7. The owner checks macOS.
9. `scripts/install.ps1` (decision 6).

The release is the owner's: Windows from 0.2.0 (decision 7). Run the acceptance items that need a published release
after `master` names it.

## Acceptance on the Windows machine

Before a release, in a scratch `CLAUDE_CONFIG_DIR` (the owner logs in once) with the marketplace added from the clone,
`UNILENS_HOME` set, and `UNILENS_USE_RELEASE=1` with `UNILENS_RELEASE_URL=file:///…` serving the Windows zip and its
`SHA256SUMS`; in the CLI and in the desktop app:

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
- Two sessions on one project share one daemon (`unilens status`), also a CLI session with a desktop session, in both
  orders; closing one keeps the daemon and the other session working; a daemon started from the CLI survives its
  session and its terminal; with `"idleTimeout": "2m"` in the copy's `unilens.json` it exits after two idle minutes.
- With no daemon running, `unilens call workspace_status | more` returns right after printing.
- `unilens stop` stops a daemon; an orphan whose socket file is gone is stopped too.
- A `.cs` file whose path has Cyrillic letters, through the hook and the tools, and everything above with `TMP`,
  `TEMP` and `UNILENS_HOME` set to Cyrillic folders (outside `AppData`).
- Unity open on the same copy: saving scripts, scenes and prefabs while Unilens scans gives no sharing violation in
  Unity's console; changing the version of a package that ships an analyzer or a source generator resolves without
  errors.
- `git worktree remove` while that worktree's daemon runs behaves as documented.
- `scripts/install.ps1` while a session runs: it stops the daemons and moves `bin` aside, or asks to close the
  sessions.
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
  starts and logs), 102907 (`taskkill /T /F` for a process tree), 53247 (the desktop app's container), 68625 (the app
  closing idle hidden sessions).
- .NET: `Process.Windows.cs` in dotnet/runtime release/10.0 (inherited handles); `SafeProcessHandle.Windows.cs` in
  release/11.0 (`StartDetached`); [process API changes in .NET 11](https://devblogs.microsoft.com/dotnet/process-api-improvements-in-dotnet-11/);
  `UnixDomainSocketEndPoint.Windows.cs` (108-byte `sun_path`); `ConsolePal.Windows.cs` (console encodings);
  the [support policy](https://dotnet.microsoft.com/platform/support/policy/dotnet-core) and the
  [supported OS versions of .NET 10](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md).
- Windows: [process creation flags](https://learn.microsoft.com/windows/win32/procthread/process-creation-flags),
  [job objects](https://learn.microsoft.com/windows/win32/procthread/job-objects),
  [`UpdateProcThreadAttribute`](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute)
  (the handle list and the desktop app policy), [`IsWow64Process2`](https://learn.microsoft.com/windows/win32/api/wow64apiset/nf-wow64apiset-iswow64process2),
  [AF_UNIX on Windows](https://devblogs.microsoft.com/commandline/af_unix-comes-to-windows/),
  [Smart App Control](https://learn.microsoft.com/windows/apps/develop/smart-app-control/test-your-app-with-smart-app-control),
  [GitHub-hosted runners](https://docs.github.com/actions/reference/runners/github-hosted-runners).

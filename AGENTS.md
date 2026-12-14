# Unilens: guide for contributors and coding agents

Unilens is a Roslyn-based code intelligence server for Unity projects, served over MCP. Read
[docs/architecture.md](docs/architecture.md) before changing how it is built; it is the design of record.
Update it in the same change when a decision in it changes.

## Build and test

```bash
dotnet build Unilens.slnx
dotnet test Unilens.slnx
dotnet run --project src/Unilens -- status
```

The SDK is pinned by `global.json` (11.0.100 or newer); projects target .NET 10 (LTS) and roll forward to
newer runtimes. Warnings are errors. Package versions live only in `Directory.Packages.props`.

## Layout

- `src/Unilens.Core`: project model, workspace, symbol addressing and feature services. No MCP or
  hosting dependency, so everything here is testable in process.
- `src/Unilens`: the `unilens` executable: commands, daemon, stdio proxy, Claude Code hook and MCP tool
  adapters (`Tools/`).
- `src/Unilens.Launcher`: the plugin's launcher on Windows (net48), built deterministically into the committed
  `plugin/bin/unilens.exe`.
- `tests/Unilens.Core.Tests`: tests against small Unity-like fixture projects under `Fixtures/`, plus tests of the
  executable's daemon client and stdio proxy against fake daemon sockets.
- `docs/`: user and design documentation. `plugin/`: shared launchers and the Claude Code plugin, listed by
  `.claude-plugin/marketplace.json`; check both with `claude plugin validate`. Its launcher `plugin/bin/unilens` is
  POSIX `sh` with mode 100755; test a change with `scripts/test-launcher.sh /bin/sh` and
  `scripts/test-launcher.sh /bin/dash`. After a change of `src/Unilens.Launcher`, run
  `scripts\check-launcher-exe.ps1 -Update` and `scripts\test-launcher.ps1`, and commit `plugin/bin/unilens.exe`.
- `.agents/plugins/marketplace.json` lists `plugin/` for macOS/Linux Codex and `plugin-windows/` for native
  Windows Codex. Copy the shared `bin/unilens.exe`, `.claude-plugin/plugin.json` and `codex/skills/unilens/SKILL.md`
  from the first to the second after changing them. After packaging, run
  `dotnet run --file scripts/test-codex.cs -- <native-rid>` to test the installed plugin and C# patch hook.
- `scripts/install.sh`: the self-contained install. `scripts/package.sh`: the release archive of one platform,
  installed through the launcher by `scripts/check-install.sh`. `scripts/check-release.sh`: versions, repository, tag
  and changelog of a release. `install.ps1`, `package.ps1`, `check-install.ps1`, `test-launcher.ps1` and
  `check-launcher-exe.ps1` are the Windows scripts: ASCII only, for Windows PowerShell 5.1 and PowerShell 7.
- `.github/workflows/`: `ci.yml` (tests, launcher tests, package and install on macOS, Linux and Windows,
  shellcheck) on every push; `release.yml` (build, publish and verify the release archives) on a `vX.Y.Z` tag.

All plugin manifests and `UNILENS_PLUGIN_VERSION` in both Codex MCP entries match `<Version>` in
`Directory.Build.props`. Check with `scripts/check-release.sh`. Releases follow
[docs/development.md](docs/development.md#making-a-release): the tag first, `master` after a green Release run.

A feature is a folder `src/Unilens.Core/Features/<Feature>/` plus `src/Unilens/Tools/<Feature>Tools.cs`. Its
services register through an `IUnilensModule` implementation in the feature folder; do not add feature
registrations to shared files.

## Code conventions

- Follow `.editorconfig`; it is enforced in the build. File-scoped namespaces matching folders under
  `Unilens`, `_camelCase` private fields, explicit types unless the type is apparent.
- Async all the way with `CancellationToken` parameters; no `.Result` or `.Wait()`.
- Roslyn `Solution` snapshots are immutable: read them freely from any thread; change the workspace only
  through `ProjectSession`, which serializes writers.
- Never throw across the MCP boundary for expected conditions (unknown symbol, ambiguous name, file outside the
  project, workspace still loading). Return a short, actionable text result instead. Exceptions are for bugs.
- Log to the daemon log through `ILogger`; never write to stdout in the daemon or proxy except protocol bytes.
- Keep tool output compact: relative paths, `path:line:col`, limits with `… and N more`.
- Public types and members get XML documentation comments when their purpose is not obvious from the name.
- Comments explain why, not what.

## Tests

- Every feature service has tests against a fixture project. Fixtures are tiny Unity-like folders
  (`Assets/`, `ProjectSettings/ProjectVersion.txt`, generated-style `.csproj` and `.sln`, `.meta` files and
  YAML assets) with a stub `UnityEngine` assembly in source; the framework comes from
  `Basic.Reference.Assemblies.NetStandard21`.
- Tests copy a fixture to a temporary folder before changing files.

## Documentation

- `README.md`: what it is, install, quick start.
- `docs/architecture.md`: design of record. `docs/tools.md`: every MCP tool with parameters and an example.
  `docs/configuration.md`: `.editorconfig` and `unilens.json`. `docs/unity.md`: how Unity projects are read.
  `docs/development.md`: building, testing, packaging and releases. `docs/windows.md`: the plan for native Windows
  support, until it lands.
- Change the documentation in the same change as the behaviour. Record user-visible changes in
  `CHANGELOG.md` under `Unreleased`.

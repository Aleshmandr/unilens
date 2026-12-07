# Configuration

Unilens needs no configuration. Two files change what it does: the standard `.editorconfig`, which the whole
team already shares with their IDE, and an optional `unilens.json` in the Unity project root for the few
settings that are Unilens's own.

## `.editorconfig`

Unilens reads every `.editorconfig` that applies to a file, the way an IDE does: the files from the folder of
the source file up to the project root, and above the root until one says `root = true`. They are used in two
places.

### Diagnostics and code style

Every `.editorconfig` is given to the compiler as analyzer configuration, so these settings work as they do
in Rider, Visual Studio and `dotnet build`:

```ini
[*.cs]
# Severity of a compiler warning or an analyzer rule.
dotnet_diagnostic.CS0618.severity = none
dotnet_diagnostic.UNT0006.severity = error

# Code style rules of the bundled IDE analyzers, with a severity.
csharp_style_var_for_built_in_types = false:warning
dotnet_style_readonly_field = true:warning
```

Code style rules (`IDE*`) report only what the project asks for: their default severity is hidden.

### Writing files

When a refactoring writes a file, Unilens keeps the file's encoding and byte order mark (a file that is not valid
UTF-8 and has no byte order mark keeps its bytes as they are) and decides the line breaks as follows:

| Setting | Effect |
|---|---|
| `end_of_line = lf \| crlf \| cr` | Every line break of a written file. Unset: the file's own dominant line ending (`\n` for a file without line breaks, on every platform); for a new file, the line endings of the generated text. |
| `insert_final_newline = true` | The file ends with a line break. |
| `insert_final_newline = false` | The file ends without one: a trailing line break is removed. |
| (unset) | The file keeps what it had. |
| `charset = utf-8-bom \| utf-8 \| utf-16le \| utf-16be` | The encoding of a new file only. An existing file keeps its own. |

Formatting settings (`indent_size`, `csharp_new_line_before_open_brace` and the rest) drive
`format_document` and the code that refactorings generate.

## `unilens.json`

An optional JSON file in the Unity project root, next to `Assets/`. Comments and trailing commas are allowed.
Unknown settings and wrong types do not stop Unilens: they keep their defaults and show up as warnings in
`workspace_status`. The file is read when the daemon starts; after changing it, run `unilens stop` (the next
tool call starts a daemon with the new settings).

```json
{
  "packages": {
    "loadAsSource": false
  },
  "analyzers": {
    "paths": ["Tools/Analyzers/Company.Rules.dll"],
    "unity": true,
    "codeStyle": true
  },
  "daemon": {
    "idleTimeout": "30m"
  },
  "assets": {
    "enabled": true
  }
}
```

| Setting | Default | Meaning |
|---|---|---|
| `packages.loadAsSource` | `false` | Load every package from its sources instead of referencing the assembly Unity compiled into `Library/ScriptAssemblies/`. Search and references then reach into package code, at the cost of memory and load time. |
| `analyzers.paths` | `[]` | Extra analyzer assemblies (project rules), relative to the project root or absolute. They apply to every source project. |
| `analyzers.unity` | `true` | The bundled Microsoft.Unity.Analyzers: Unity diagnostics, and suppressors that stop Unity messages and serialized fields from being reported as unused. |
| `analyzers.codeStyle` | `true` | The bundled code style analyzers that `.editorconfig` code style settings drive. |
| `daemon.idleTimeout` | `30m` | How long the daemon stays without any connection before it exits. Minutes as a number, or a string: `"90s"`, `"45m"`, `"2h"`, `"01:30:00"`. |
| `assets.enabled` | `true` | Build the index of scenes, prefabs and assets that use scripts. Turn it off for a project whose assets are not text-serialized. Without it the asset tools say the index is off, refactorings report that assets were not checked, and `safe_delete` deletes a Unity script only with `force`. |

## Environment variables

| Variable | Meaning |
|---|---|
| `UNILENS_HOME` | The state folder for instance files and logs. Default: `~/.unilens` (`%USERPROFILE%\.unilens` on Windows). A relative path is taken from the current directory of each `unilens` command, so `unilens status` or `unilens stop` run from another folder look in another state folder; prefer an absolute path. On Windows it also holds the sockets (`<state folder>\sockets`), so keep it short: a socket path may have at most 107 bytes, which the default meets while the user folder's name has at most 50 bytes. Under the Claude desktop app keep it outside `AppData`, where the app's processes do not share files or sockets with the rest of the system; Unilens warns about such a folder. |
| `UNILENS_LOG_LEVEL` | The daemon's log level: `Trace`, `Debug`, `Information` (default), `Warning`, `Error`. |

Logs are in `<state folder>/logs/<instance id>.log`; `unilens status` shows the instance ids.

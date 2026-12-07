# How Unilens reads a Unity project

Unilens reads only what Unity writes to disk. It never talks to the editor, so it works while Unity is
closed, compiling or in Play Mode.

## Finding the project

A Unity project root is a folder with both `Assets/` and `ProjectSettings/ProjectVersion.txt`. `unilens mcp`,
`unilens call` and the hook walk up from the current folder (or the edited file) to the first such folder.
One daemon serves one root, whatever editor or agent uses it. A checkout of the project's repository nested in it (a
git worktree in `.claude/worktrees/<name>/`) is its own project, never part of the outer one; see
[Git worktrees](#git-worktrees). A linked worktree of another repository inside the project (an embedded package
checked out with `git worktree add`) is part of the project, as Unity compiles it.

## Project files

Unity (through the IDE package: Rider, Visual Studio or VS Code) writes a solution and one legacy-format
`.csproj` per assembly into the project root. Unilens reads them as plain XML, without MSBuild:

- The solution `<folder name>.sln` (or the only `.sln` in the root) lists the projects. Without a solution,
  every `*.csproj` in the root is used. Project files the solution does not list are old leftovers and are
  ignored.
- From each project file: `AssemblyName`, `LangVersion`, `DefineConstants`, `NoWarn`, `AllowUnsafeBlocks`,
  `Nullable`, the `Compile`, `Reference`/`HintPath`, `ProjectReference`, `Analyzer` and `AdditionalFiles` items.
  Paths may use `\` on any platform. Property groups for the `Release` configuration are ignored.
- Referenced assemblies that do not exist on disk are listed by `workspace_status` as missing; the rest of the
  project still loads.

If the project files are missing or stale, regenerate them in Unity: **Preferences → External Tools →
Regenerate project files**. Scripts Unity has not added yet are placed by the rules below in the meantime.

A fresh clone has no project files until Unity opens it (they are not committed). Without them no source project is
loaded, so the server instructions say that no C# is loaded, every tool that needs code answers
`Unilens has no C# loaded for <root>: …` with that reason instead of finding nothing, and the edit hook stays silent.
The watcher loads the files as soon as Unity writes them; the instructions change for the next session. A git
worktree borrows the project files of another working tree instead ([Git worktrees](#git-worktrees)).

## Git worktrees

A linked git worktree (`git worktree add`, used by Claude Code and Codex for parallel sessions) has no project files
until Unity opens the project there. Unilens then loads the project files of the same Unity project in another
working tree of the repository, read from the files git writes, without running git, with every path mapped to
the worktree:

- **Which working tree.** The first that has project files: one with the same Unity version
  (`ProjectSettings/ProjectVersion.txt`) first, then the main checkout, then the most recently generated files. A
  main checkout never borrows, and neither does a plain clone or a submodule. A bare repository has no main
  checkout, but its other worktrees can lend.
- **Paths.** Files of the donor's working tree become the same files of the worktree. Under `Library/`, the
  worktree's own file is used when it exists (the project was opened in Unity there once), else the donor's, so
  compiled package assemblies and the Unity editor's assemblies keep resolving.
- **Missing and extra scripts.** A script the project files list but the worktree lacks (its branch removed it) is
  left out. Scripts of the worktree they do not list are placed by [Unity's rules](#scripts-the-project-files-do-not-list-yet).
  Scripts of an assembly only the worktree's branch has (a new `.asmdef`) cannot be placed until Unity writes the
  worktree's own project files; `workspace_status` counts them as `Not loaded`.
- **Packages.** The files of a package the worktree's `Packages/packages-lock.json` does not have are left out. A
  package pinned at another version or commit than in the donor's lock file is loaded as the donor has it, and
  `workspace_status` names it.
- **Writes stay in the worktree.** `rename_symbol`, `safe_delete`, `organize_usings` and `format_document` refuse a
  change that would write, create, move or delete a file outside the worktree's project root (also through a
  symbolic link) or in another working tree of the repository nested in it (a worktree made inside this one, which
  may be the donor), and write nothing. The donor is never changed.
- **Following changes.** When Unity regenerates the donor's project files, the worktree reloads; when Unity writes
  the worktree's own, Unilens switches to them. While no working tree has project files, the worktree is treated
  like a fresh clone, and the first project files any of them gets are loaded.
- **Status.** `workspace_status` says `Project files: borrowed from <donor root>`; the server instructions are the
  usual ones. While no working tree has project files, the instructions and the tools say that no C# is loaded and
  that opening the project in Unity, in this or another working tree, loads it.

The main checkout's daemon is not affected by worktrees inside it: `.claude/` is a hidden folder, which Unity and
Unilens ignore, so their scripts and assets never appear in the main project, and the hook sends an edit there to
the worktree's own daemon.

## Source projects and packages

| Project | How Unilens loads it |
|---|---|
| Scripts under `Assets/`, embedded packages in `Packages/`, local `file:` packages | **Source project**: every document is loaded, searched and refactored. |
| Registry and git packages (all files under `Library/PackageCache/`) | **Package project**: referenced as the assembly Unity compiled, `Library/ScriptAssemblies/<Assembly>.dll`. Its symbols resolve and can be searched for, but its code is not loaded. |
| A package Unity has not compiled yet | Loaded from sources until its assembly appears; then Unilens switches to the assembly. |

`packages.loadAsSource` in [unilens.json](configuration.md) loads every package from sources.

Some projects are skipped; `workspace_status` lists how many and why:

- listed in the solution, but the project file does not exist;
- a `-testable` copy of a project that is also listed;
- the same files as another project (references to it go to the one kept);
- no source files (except Unity's four predefined assemblies, which are always loaded);
- a package that no source project uses, directly or through other packages.

## Scripts the project files do not list yet

A `.cs` file no project lists (just created, or Unity has not regenerated the project files) is placed the way
Unity would compile it:

1. The nearest `.asmdef` in the file's folder or above decides. An `.asmref` there points to an assembly
   definition by name or by `GUID:<guid of the .asmdef's .meta>`.
2. Otherwise, by location under `Assets/`:

| Location | Assembly |
|---|---|
| `Assets/Plugins/`, `Assets/Standard Assets/`, `Assets/Pro Standard Assets/` | `Assembly-CSharp-firstpass` |
| an `Editor` folder inside one of those | `Assembly-CSharp-Editor-firstpass` |
| any other `Editor` folder | `Assembly-CSharp-Editor` |
| anywhere else in `Assets/` | `Assembly-CSharp` |

A file outside `Assets/` without an assembly definition is not compiled by Unity, and Unilens leaves it out
too. Folders and files whose names start with `.` or end with `~` are ignored, as Unity ignores them.

A script the project files do list goes into the projects that list it, also when it appears later (it was missing at
the load, or a branch switch brought it back); the rules decide only for scripts no project file lists.

### Stale project files

The project files are not in git, so after a branch switch they describe the branch Unity last saw until Unity
regenerates them (it does when its window gets the focus, or on **Preferences → External Tools → Regenerate project
files**). Scripts of an assembly definition the branch adds or renames have no project then: Unity will compile them
into an assembly the project files do not have. Unilens cannot compile them without a project (its references and
defines come from the project file), so it leaves them out and says so:

- `workspace_status` counts and lists them as `Not loaded`, following the files as they are now;
- `file_outline`, `get_diagnostics` and a file + line address name the assembly and how to get it loaded, instead of
  "not part of any loaded project";
- `find_symbol` and a name that finds no symbol add a line that some scripts are not loaded, with the files whose
  names match.

When Unity writes the project files, Unilens reloads them and the scripts are loaded. Until then, a declaration in
such a script is missing from every answer, and uses of it in loaded scripts are compiler errors.

## Following changes

File system watchers on `Assets/`, `Packages/`, `ProjectSettings/`, the project root and
`Library/ScriptAssemblies/` (watched from when Unity creates it) mark changed paths; in a git worktree also the
project files of the working tree it borrows from ([Git worktrees](#git-worktrees)). Before answering, every tool
applies them, so answers never lag behind the disk:

| Change | Effect |
|---|---|
| A script is edited, added or deleted | The document is replaced, added (by the project files or the rules above) or removed. |
| Many paths change at once (100 or more: a branch switch, a pull) | Also every script and assembly definition on disk is compared with the workspace, so none the events left out is missed. |
| Unity regenerates `.sln` or `.csproj`, or an `.asmdef`/`.asmref` changes | The project model is read again and only the difference is applied. |
| A folder with an `.asmdef` is moved, copied or deleted | The same: its scripts stay in (or leave) the assembly. |
| Unity recompiles a package assembly | That reference is replaced. |
| An assembly a project file references appears (after Unity's first compilation) | The project model is read again and the reference is added. |
| An `.editorconfig` changes | Its settings apply from the next request. |
| `unilens.json` changes | Needs `unilens stop`; the next call starts a daemon with the new settings. |

Local `file:` packages outside the project folder are not watched; their scripts are refreshed when a tool
reads them, and fully when the project files change or on `reload_workspace`.

On Windows, Unilens reads every project file with sharing that lets other programs write, rename and delete it
meanwhile, keeps it open no longer than one read, and loads analyzers and source generators from a copy in memory,
so Unity can update packages and recompile while a daemon runs. The watchers hold their folders open, though: while a
daemon runs for a project, the project folder and the folders above it cannot be renamed or moved (deleting works).
Run `unilens stop` first.

## `.meta` files

Unity identifies every asset, scripts included, by the GUID in its `.meta` file; scenes, prefabs and assets
refer to scripts by that GUID. When Unilens moves or deletes a script, the `.meta` moves or goes with it, so
references in assets survive a move. Unilens never creates `.meta` files: Unity creates them for new files
when it next imports.

## Scenes, prefabs and assets

With text serialization (Unity's default), scenes, prefabs, ScriptableObject assets, materials and `.meta` files
are YAML, and Unilens reads them without Unity:

- Every `.meta` gives an asset's GUID; a script's GUID is the one in the `.meta` of the file named after the
  class, which is how Unity finds a `MonoBehaviour` or `ScriptableObject`.
- A component in a scene or prefab names its script by GUID (`m_Script`), and stores serialized field values
  under their serialized names. A prefab instance or variant names its source prefab (`m_SourcePrefab`) and
  stores only the changed values, as `m_Modifications` with a `propertyPath`.
- A UnityEvent stores its persistent calls with the target object, the method name (`m_MethodName`, `set_X` for a
  property setter) and the target type (`m_TargetAssemblyTypeName`).
- An AnimationEvent stores only the function name (`functionName`), in an animation clip or in the clips of a
  model's import settings; Unity calls it on every `MonoBehaviour` of the animated GameObject that has a method of
  that name, private ones too, so Unilens matches it by name.
- `[SerializeReference]` data stores each object with its type as `{class, ns, asm}`.

The asset index scans `Assets/`, `Packages/` and `ProjectSettings/` and the script GUIDs of packages in
`Library/PackageCache/`, read again when `Packages/packages-lock.json` or `Library/ScriptAssemblies/` changes and
the package folders are not the ones read last. Binary-serialized assets, local `file:` packages outside the project folder and
references made by code (`Resources.Load`, Addressables keys, names in strings) are not seen.

## Unity rules Unilens knows

- **Serialized fields.** A field is serialized when it is not static, const or readonly, is public or has
  `[SerializeField]` (or `[SerializeReference]`), is not `[NonSerialized]`, belongs to a `UnityEngine.Object`
  or a `[Serializable]` type, and has a type Unity serializes: primitives (not `decimal`), enums, strings, Unity
  objects, Unity's structs (`Vector3`, `Color`…), `AnimationCurve`, `Gradient`, `RectOffset` and `GUIStyle`
  (serialized natively without `[Serializable]`), `[Serializable]` classes and structs, and one-dimensional arrays
  and `List<T>` of those. An auto-property marked `[field: SerializeField]` is stored under
  `<Name>k__BackingField`.
- **Messages.** Methods Unity calls by name (`Awake`, `Update`, `OnTriggerEnter`, `OnValidate`, `OnSceneGUI`,
  `OnWizardCreate`, `OnPostprocessAllAssets`, `OnWillSaveAssets`…) on `MonoBehaviour`, `ScriptableObject`,
  `Editor`, `EditorWindow`, `ScriptableWizard`, `AssetPostprocessor` and `AssetModificationProcessor` types are
  recognized, so they are not reported as unused and renaming them warns.
- **Editor code.** Types deriving from a `UnityEditor` class are editor code.

## What Unity compiles that Unilens does not see

- Assemblies from `.dll` plugins and engine modules are references, not code.
- Code generated by Unity's source generators is produced by the same generators, which the project files
  list as analyzers.
- Unity's IL post-processing (for example, Burst or Netcode weaving) happens after compilation and does not
  affect what Unilens reports.

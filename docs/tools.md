# Tools

Unilens serves 16 MCP tools in five groups. The examples come from a real Unity project (TanksClash, 33 source
projects, about 2,800 C# files) unless they say otherwise, and are shortened where marked with `…`.

| Group | Tools |
|---|---|
| [Workspace](#workspace) | `workspace_status`, `reload_workspace` |
| [Navigation](#navigation) | `find_symbol`, `go_to_definition`, `find_references`, `find_implementations`, `call_hierarchy`, `symbol_info`, `file_outline` |
| [Diagnostics](#diagnostics) | `get_diagnostics` |
| [Refactoring](#refactoring) | `rename_symbol`, `safe_delete`, `organize_usings`, `format_document` |
| [Unity assets](#unity-assets) | `find_asset_references`, `find_serialized_field_usages` |

## Conventions

- **Output** is plain text sized for an agent's context. It starts with a one-line summary; locations are
  `path:line:col  text`, with paths relative to the project root, forward slashes and 1-based lines and
  columns. Every list has a `limit` and ends with `… and N more` when it is cut.
- **Paths in arguments** may be relative to the project root or absolute. On Windows these spellings of
  `C:\Users\you\GameProject\Assets\Player.cs` all work: either slash (`C:/Users/…`), any case, 8.3 short names
  (`C:\Users\you\GAMEPR~1\…`), the `\\?\C:\…` prefix, and the paths of Git Bash (`/c/Users/…`), WSL
  (`/mnt/c/Users/…`) and Cygwin (`/cygdrive/c/Users/…`). A path that starts with a single `\` lies on the project
  root's drive. `/C:/…` is not understood. Output paths always use forward slashes.
- **Expected problems are answers, not errors**: an unknown or ambiguous symbol, a file outside the project or not
  there (a relative path is named with the project root it was taken from), a project that is still loading, a
  project without loaded C# (`Unilens has no C# loaded for <root>: …`, for example a fresh clone Unity has not
  written project files for). The text says what to do next. A missing required argument or one of the wrong
  JSON type is an error result that names it and lists the tool's parameters. An argument given as an empty string
  counts as not given.
- **Freshness.** Every tool first applies the changes on disk (edited, added, moved or deleted files,
  regenerated project files), and a call that arrives while another call applies them (a branch switch) waits for
  it, so answers never lag behind the files. The first call after the daemon starts
  waits for the project to load (up to 120 seconds) and reports the progress if it gives up.
- **Writes.** Only the refactoring tools write, and only when `preview` is `false` (the default). Navigation,
  diagnostics and asset tools are read-only.

### Addressing a symbol

Every tool that works on one symbol takes the same parameters. Give either `symbol`, or `file` and `line`.

| Parameter | Type | Meaning |
|---|---|---|
| `symbol` | string | A name (`GameplaySystem`), `Type.Member` (`EntityHealth.SpendHealth`), a namespace-qualified name, a name with parameter types for one overload (`TakeDamage(int, string)`; `ref`, `out`, `in`, `params` and `this`, parameter names and default values may be written as the tools print signatures, and a written `ref`/`out`/`in` must match), or a documentation id (`M:PD.TanksClash.Gameplay.EntityHealth.SpendHealth(System.Int32)`). Generic arity is written `Pool<T>` or ``Pool`1``; constructors `Type.Type` or `Type..ctor`. `X.X` names a type `X` in a namespace `X` (a class named like its folder) when there is one; its constructor is then `X..ctor`, `X.X(int)` or `X.X` with `kind: constructor`. |
| `file` | string | A C# file, with `line`. |
| `line` | int | 1-based line in `file`. With neither `column` nor `name`, the member declared on that line. |
| `column` | int | 1-based column on `line`. |
| `name` | string | The identifier on `line`, instead of `column`. |
| `kind` | string | Narrows a name: `type`, `class`, `struct`, `interface`, `enum`, `delegate`, `record`, `method`, `constructor`, `property`, `field`, `event`, `namespace` or `member`. Not taken by the asset tools. |

Names are case-sensitive. Source code is searched first, then referenced assemblies (packages and the engine)
through the containing type. An ambiguous name lists its candidates with their documentation ids, to pass back
as `symbol`; an unknown one suggests similar names, a name differing only in case first and types before
members.

## Workspace

### workspace_status

Reports what Unilens has loaded for the project: load state and time, source and package projects, skipped
projects and why, documents, the result of the warm-up compilation, memory, analyzers, configuration (with
warnings about `unilens.json`) and the state of the asset index. It never waits for the load, but it first applies
the file changes the watcher has seen (waiting up to 5 seconds for a sync or write in progress, also one another call
started; otherwise it says the changes are still being applied and marks the warm-up as older than the files), so
after a branch switch the counts are those of the files on disk. Call it first
when results look wrong. No parameters.

```
Unilens 0.1.0, project /Users/alexander/Documents/Work/TanksClash
State: ready, loaded in 0.6 s
Projects: 33 source, 130 packages as assemblies, 0 packages from sources, 66 skipped (from TanksClash.sln)
Documents: 2,788
Skipped: 50 has no source files; 15 package not used by any source project; 1 test copies
Warm-up: compiled 33 source projects in 3.7 s; 0 compiler errors, 24 warnings
Memory: 630 MB working set, 462 MB managed heap
Analyzers: 8
  project: Unity.Properties.SourceGenerator.dll, Unity.SourceGenerators.dll, Unity.UIToolkit.SourceGenerator.dll
  bundled: Microsoft.CodeAnalysis.CodeStyle.dll, Microsoft.CodeAnalysis.CodeStyle.Fixes.dll, Microsoft.CodeAnalysis.CSharp.CodeStyle.dll, Microsoft.CodeAnalysis.CSharp.CodeStyle.Fixes.dll, Microsoft.Unity.Analyzers.dll
Configuration: defaults (no unilens.json); packages as assemblies, Unity analyzers on, code style analyzers on, 0 extra analyzers, idle timeout 30 min, asset index on
Asset index: ready: 11,358 assets, 407,944 references in 2,583 files, built in 2.4 s; 15,256 package assets named
```

While no source project is loaded, the report has, after `Documents`, the `Unilens has no C# loaded for <root>: …`
line that the code tools answer, with the reason ([unity.md](unity.md#project-files)).

The count in brackets after `Documents` (scripts no project file lists, placed by Unity's rules) and the `Not loaded`
line (scripts of assemblies the project files do not have, [unity.md](unity.md#stale-project-files)) follow the files
as they are now. The warm-up compiles again after a change of the project files or of at least 20 scripts (`Warm-up:
compiling source projects again after file changes…`); after a smaller change its line ends with `(before the latest
file changes; get_diagnostics reports the current state)`.

In a git worktree without project files of its own, the report says where they come from, after `Projects`, and
counts the worktree's scripts that no borrowed project can take ([unity.md](unity.md#git-worktrees)):

```
Projects: 33 source, 128 packages as assemblies, 0 packages from sources, 68 skipped (from TanksClash.sln)
Project files: borrowed from /Users/alexander/Documents/Work/TanksClash (this git worktree has none of its own; their paths are mapped to it, files it lacks are left out, and its other scripts are placed by Unity's assembly rules)
  packages at another version than in this worktree's packages-lock.json, loaded as the donor has them: com.aleshmandr.mace, com.aleshmandr.pepersistent
Documents: 2,308 (11 not in the project files yet, placed by Unity's assembly rules)
Skipped: 50 has no source files; 15 package not used by any source project; 2 package not in this worktree's Packages/packages-lock.json; 1 test copies
Not loaded: 3 scripts of assemblies the project files do not have (Unity has not written their projects yet, or does not compile them)
```

Outside a Unity project, `unilens mcp` serves only this tool, and it says that no Unity project was found, or lists
the Unity projects below the folder when there are several ([architecture.md](architecture.md#unilens-mcp) says
how the project is found). It does the same when the project's daemon cannot be started, and then names the daemon's
log.

### reload_workspace

Reloads the whole workspace from disk: project files, documents and references. Unilens follows changes on its
own, so use it only when results stay wrong after `workspace_status` looks fine. The answer is the new state;
the warm-up compilation then runs in the background. Cancelling the call only stops waiting: the reload
finishes. No parameters.

## Navigation

The navigation tools are read-only. All but `find_symbol` and `file_outline` take a
[symbol address](#addressing-a-symbol).

### find_symbol

Finds declarations by name when you do not know where something is declared or its exact name. Matches rank
in this order: exact, then ignoring case, then prefix, then camel humps (`GSys` → `GameplaySystem`), then a
part of the name. Source code comes before packages. A `Type.Member` query narrows members by their type.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `query` | string | required | Name or part of it: `GameplaySystem`, `GSys`, `Player.Take` |
| `kind` | string | – | Kind filter, as in [addressing](#addressing-a-symbol), except `constructor`: constructors are not listed; search for their type |
| `limit` | int | 50 | Most matches listed |
| `includePackages` | bool | false | Also search package projects and referenced assemblies (UnityEngine, packages); slower |

```json
{"query": "GSys"}
```
```
17 declarations match 'GSys' (source projects):
class  PD.TanksClash.Gameplay.GameplaySystem  Assets/Scripts/Gameplay/GameplaySystem.cs:24:18
class  PD.TanksClash.Tutorials.GameplayTutorialSystem  Assets/Scripts/Tutorials/GameplayTutorialSystem.cs:10:25
…
```

### go_to_definition

Shows where a symbol is declared, with every part of a partial type or method (the two halves of a partial
method are marked `[partial declaration]` and `[implementation]`). For a symbol from an assembly it names the
dll; for a package it also gives the package's source file. Give a usage (`file` + `line` + `column` or
`name`) to jump to what the code there refers to.

Parameters: the [symbol address](#addressing-a-symbol).

```json
{"symbol": "VContainer.Unity.LifetimeScope"}
```
```
class VContainer.Unity.LifetimeScope is in assembly VContainer (metadata: Library/ScriptAssemblies/VContainer.dll)
Source in package project VContainer (read only, not loaded):
Library/PackageCache/jp.hadashikick.vcontainer@dcf16cda6a65/Runtime/Unity/LifetimeScope.AwakeScheduler.cs:20:19  partial class LifetimeScope
Library/PackageCache/jp.hadashikick.vcontainer@dcf16cda6a65/Runtime/Unity/LifetimeScope.cs:11:26  public partial class LifetimeScope : MonoBehaviour, IDisposable
```

### find_references

Lists every place in code that uses a symbol, grouped by file, as `line:col  text  [notes]`. Use it before
changing or removing a symbol, or to learn how it is used.

- Notes: `[write]`, `[subscribe]`/`[unsubscribe]` (event `+=`/`-=`), `[new]`, `[doc comment]`, `[candidate]`,
  `[generated]`, and `[via X.Y]` for a use through a related member, such as the interface method a method
  implements.
- A type's references include `new T()` and target-typed `new()`, marked `[new]`; a constructor's references include
  both too. Other implicit uses (`foreach`'s `GetEnumerator`, `Deconstruct`, a collection initializer's `Add`) are
  not listed.
- A file linked into several projects is listed once.
- Uses through a framework member (`IReadOnlyCollection<T>.Count` for a `Count` that implements it) are found in
  editor and runtime assemblies alike, although Unity compiles them against different framework assemblies
  ([architecture.md](architecture.md#features-and-tools)).
- Unity calls by name (messages, UnityEvents in assets) are not code references; the tool notes them and points
  to the [asset tools](#unity-assets).

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| address | | | [Symbol address](#addressing-a-symbol) |
| `includeDeclaration` | bool | false | Also list the declarations, marked `[declaration]` |
| `limit` | int | 200 | Most references listed; the rest are counted per file |

```json
{"symbol": "EntityHealth"}
```
```
91 references to class PD.TanksClash.Gameplay.EntityHealth in 36 files
Assets/GitIgnore/HitBench/HitBench.cs
  259:13  EntityHealth playerHealth = player.Container.Resolve<EntityHealth>();
  259:66  EntityHealth playerHealth = player.Container.Resolve<EntityHealth>();
…
```

### find_implementations

Lists what implements or derives from a symbol: the types implementing an interface and derived interfaces,
the classes deriving from a class (an engine class such as `MonoBehaviour` works too), the members implementing
an interface member, and the overrides of a virtual or abstract member. It also shows a type's base types and
interfaces, and what a member overrides or implements. A sealed or static type, a struct or a non-virtual
member gets an explanation instead.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| address | | | [Symbol address](#addressing-a-symbol) |
| `transitive` | bool | true | Include indirect results, marked `[indirect]`: types deriving from an implementing or derived type, overrides of overrides. The implementations of an interface member are all listed either way. |
| `limit` | int | 100 | Most entries per list |

```json
{"symbol": "IVehicleLocomotion"}
```
```
interface PD.TanksClash.Gameplay.IVehicleLocomotion  Assets/Scripts/Gameplay/IVehicleLocomotion.cs:6:22
Implemented by: 2 types
  class PD.TanksClash.Gameplay.TankController  Assets/Scripts/Gameplay/TankController.cs:7:18
  class PD.TanksClash.Gameplay.Walkers.WalkerController  Assets/Scripts/Gameplay/Walkers/WalkerController.cs:17:18
```

### call_hierarchy

Shows an indented tree of calls for a method, constructor, property or event. Use it to trace a flow.

- **incoming**: who calls it, including calls through the interface or base member it implements or overrides
  (`[via X.Y]`), with each call site. Unity messages are marked.
- **outgoing**: the methods, constructors, properties and events of the project's code that it calls, with
  `[interface]`/`[virtual]` dispatch and `[method group]` noted. A footer lists the calls into assemblies.
  Field reads and writes are not listed; use `find_references` for them.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| address | | | [Symbol address](#addressing-a-symbol) |
| `direction` | string | `incoming` | `incoming` or `outgoing` |
| `depth` | int | 1 | Levels of the tree, 1 to 4 |
| `limit` | int | 50 | Most entries in the whole tree |

```json
{"symbol": "GameplaySystem.StartGameplayAsync", "depth": 2}
```
```
Incoming calls to method UniTask GameplaySystem.StartGameplayAsync(CancellationToken cancellationToken), depth 2:
- method UniTask LevelEntryPoint.RunGameplayAsync(CancellationToken)
    Assets/Scripts/Levels/LevelEntryPoint.cs:244:38  await gameplaySystem.StartGameplayAsync(cancellationToken);
  - method UniTask StartGameplaySystem.StartGameplayAsync(CancellationToken)
      Assets/Scripts/Gameplay/StartGameplaySystem.cs:117:35  await levelEntryPoint.RunGameplayAsync(cancellationToken);
  - method UniTask PvpBattleStartSystem.StartBattleAsync(CancellationToken)
      Assets/Scripts/Pvp/PvpBattleStartSystem.cs:55:35  await levelEntryPoint.RunGameplayAsync(cancellationToken);
```

```json
{"symbol": "GameplaySystem.RunTurnLoopAsync", "direction": "outgoing"}
```
```
Outgoing calls of method UniTask GameplaySystem.RunTurnLoopAsync(CancellationToken cancellationToken), depth 1:
- property bool BattleRules.PlayerStarts { get; }  Assets/Scripts/Gameplay/BattleRules.cs:5:21  (at 247:22)
- method GameEntityScope GameplaySystem.GetNextActionableOpponent()  Assets/Scripts/Gameplay/GameplaySystem.cs:475:33  (at 249:53, 270:40, 284:36)
…
Also calls assemblies: Mace.Runtime (ObservableVariable.Value); netstandard (CancellationToken.IsCancellationRequested)
```

### symbol_info

Describes one symbol: its signature with modifiers, documentation id, containing type and project (or assembly,
dll and package source), declarations, XML documentation (summary, parameters, returns) and attributes; for a
type also its base types, interfaces and member counts.

Unity facts:

- the role: MonoBehaviour, ScriptableObject, Editor and so on;
- the script GUID from the `.meta` file, or a warning that the `.meta` is missing or that no file is named
  after the class (Unity cannot then attach it);
- serialized fields with their serialized names, including inherited ones (`(from Base)`) and
  `[SerializeReference]`;
- the Unity messages a type declares, and whether a method is one;
- whether a field or auto-property is serialized, and under which key.

Parameters: the [symbol address](#addressing-a-symbol).

```json
{"symbol": "VehicleScope"}
```
```
class PD.TanksClash.Gameplay.VehicleScope
Signature: public class VehicleScope : GameEntityScope
Id: T:PD.TanksClash.Gameplay.VehicleScope
In: namespace PD.TanksClash.Gameplay; project Assembly-CSharp
Declared at: Assets/Scripts/Gameplay/VehicleScope.cs:12:18
Base types: PD.TanksClash.Gameplay.GameEntityScope → VContainer.Unity.LifetimeScope → UnityEngine.MonoBehaviour → …
Interfaces: System.IDisposable
Members: 3 methods
Unity: MonoBehaviour; script GUID 20e6cb79fe8e44e1bab16c26aae80cc1 (Assets/Scripts/Gameplay/VehicleScope.cs.meta)
Serialized fields (3): parentReference: ParentReference (from LifetimeScope); autoRun: bool (from LifetimeScope); autoInjectGameObjects: List<GameObject> (from LifetimeScope)
```

### file_outline

Outlines a C# file without reading it whole: namespaces, types and members as an indented tree with line
numbers, modifiers and short signatures. Notes mark Unity component and asset types, serialized fields
(`serialized as <X>k__BackingField` for auto-properties), `SerializeReference`, Unity messages and partial
types with parts in other files. Enum members are listed inline. Use it to find the line of a member before
reading or editing part of a large file.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `file` | string | required | A C# file |

```json
{"file": "Assets/Scripts/Gameplay/GameplaySystem.cs"}
```
```
Assets/Scripts/Gameplay/GameplaySystem.cs: 3 types, 116 members (project Assembly-CSharp)
  22  namespace PD.TanksClash.Gameplay
  24    public class GameplaySystem : IInitializable, IDisposable
  26      private readonly field IReadOnlyList<IGameplaySubSystem> subSystems
  27      private field GameplayRoster roster
…
 152      public async method UniTask StartGameplayAsync(CancellationToken cancellationToken)
 243      private async method UniTask RunTurnLoopAsync(CancellationToken cancellationToken)
…
```

## Diagnostics

### get_diagnostics

Compiler errors and warnings of C# files as they are on disk, without Unity, plus analyzer diagnostics:
Microsoft.Unity.Analyzers, `.editorconfig` code style and the extra analyzers of `unilens.json`.

- Severities follow `.editorconfig` (`dotnet_diagnostic.X.severity`, `option = value:warning`), the csproj
  `NoWarn` and `#pragma`.
- Unity's suppressors apply to analyzer and compiler diagnostics alike: for example, `Update` is not reported
  as unused (IDE0051), and CS8618 is not reported for a field set in `Awake`.

Use it after editing a `.cs` file to see whether it compiles, or with scope `project` or `solution` to list
the problems of whole assemblies.

With `includeDependents`, it also checks the files that use what the file declares, for compiler errors:

- It does so only when the file's public surface (a type, a member signature, an accessibility, a namespace, an
  `Obsolete`, `AttributeUsage` or `Conditional` attribute, `[assembly: InternalsVisibleTo]`) changed since the
  last check. Edits inside method bodies skip it.
- A file is checked when it names a changed declaration, or reaches it without naming it: a type that derives
  from a changed interface or abstract class through another type, a file that only imports a renamed namespace,
  and, for a changed constructor, operator, conversion, indexer or base list, a file that uses a member whose
  type is that type (`Holder.Set(new(3))`, `var w = Factory.Make(); w + w`).
- Dependent files that failed earlier are checked again on every call until they compile, and the files a check
  did not reach within its budget are checked first by the next call.
- The first check of a file, with no earlier text to compare, checks every declaration within the budget.

The [Claude Code hook](../README.md#claude-code-plugin) calls this tool after Edit, Write or MultiEdit.
The [Codex hook](../README.md#codex) calls it for each C# file added, updated or moved by `apply_patch`
within the hook's budget. A clean, complete answer starts with `No diagnostics`. An incomplete check
starts with the file name so the hook shows it.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `file` | string | – | A `.cs` file |
| `files` | string[] | – | Several files |
| `project` | string | – | A project (assembly) name such as `Assembly-CSharp`, case-insensitive, for scope `project`. With files, keeps only that project's copy of a linked file. |
| `scope` | string | `file` when files are given, `project` when only `project` is | `file`; `project`: the named project, or the projects of the files; `solution`: every source project (packages excluded) |
| `minSeverity` | string | `warning` | Lowest severity listed: `error`, `warning`, `info` or `hidden` |
| `includeAnalyzers` | bool | true for file scope, false for project and solution | Run analyzers and suppressors besides the compiler; slower for whole projects |
| `includeDependents` | bool | false | File scope: also check the files that use declarations of these files that changed since the last check; errors only |
| `timeBudgetMs` | int | 5000 for dependents; no limit for solution | Time the dependents check may take. In solution scope, projects after the first are skipped once it is spent. What was not checked is reported (`checked N of M dependent files within 5 s`). |
| `ids` | string[] | all | Only these diagnostic ids; a trailing `*` matches a prefix (`IDE*`) |
| `defines` | string[] | – | Preprocessor symbols to define besides the projects' own, and `!NAME` to leave one out: `["UNITY_IOS", "!UNITY_ANDROID", "!UNITY_EDITOR"]` compiles the `#if` branches an iOS player takes. See [Other build targets](#other-build-targets). |
| `limit` | int | 100 | Most diagnostics listed; 0 lists all |

Output: a summary line, then one entry per diagnostic, `path:line:col  severity ID: message`, with the trimmed
source line indented below it. Errors in dependent files follow the header `Errors in dependent files:`.
Diagnostics in source-generated code are labelled `[generated] HintName:line:col`. In solution scope,
diagnostics in files outside the project root are counted but listed only when `project` is named. A file that
no loaded source project compiles (package code read from its assembly, a file outside `Assets/` and
`Packages/`) answers `No diagnostics: … is not compiled by any loaded source project …`.

A clean file, first and second check:

```json
{"file": "Assets/Scripts/Gameplay/EntityHealth.cs", "includeDependents": true}
```
```
No diagnostics (errors, warnings) in Assets/Scripts/Gameplay/EntityHealth.cs; dependents: no errors in 47 files (first check, all declarations)
No diagnostics (errors, warnings) in Assets/Scripts/Gameplay/EntityHealth.cs; dependents not checked: no declaration changed
```

After `public int Heal(int amount)` was changed to `Heal(int amount, bool overheal)` (on a copy of the project):

```
Assets/Scripts/Gameplay/EntityHealth.cs: no diagnostics (errors, warnings); dependents: 2 errors in 2 files (EntityHealth.Heal changed)
Errors in dependent files:
Assets/GitIgnore/HitBench/HitBench.cs:464:24  error CS7036: There is no argument given that corresponds to the required parameter 'overheal' of 'EntityHealth.Heal(int, bool)'
    health.Heal(maxHealth);
Assets/Scripts/Gameplay/Projectiles/DamageExplosionTerminalEffectProcessor.cs:85:55  error CS7036: There is no argument given that corresponds to the required parameter 'overheal' of 'EntityHealth.Heal(int, bool)'
    context.Owner.Resolve<EntityHealth>().Heal(context.DamageAllocation.ResolveHealing(context.Owner.GetInstanceID(), healing));
```

A whole project, compiler only:

```json
{"project": "Assembly-CSharp"}
```
```
4 warnings in Assembly-CSharp (errors, warnings; compiler only)
Assets/Scripts/SayKit/Commands/SayKitInitCommand.cs:12:13  warning CS0162: Unreachable code detected
    SayKitApp.Init();
…
```

The solution:

```json
{"scope": "solution", "limit": 3}
```
```
24 warnings in 33 projects (errors, warnings; compiler only)
  Assembly-CSharp: 4 warnings
  Assembly-CSharp-Editor: 4 warnings
  Firevox: 3 warnings
  …
  25 other projects: none
Assets/Packages/Firevox/Firevox/Editor/VoxModelAssetDragAndDrop.cs:105:32  warning CS0618: 'EditorUtility.InstanceIDToObject(int)' is obsolete: …
…
… and 21 more
```

File scope misses the few compiler warnings that Roslyn reports only for a whole compilation (CS0169, CS0414,
CS0649: unused or unassigned fields); scope `project` includes them.

#### Other build targets

Unity writes its project files with the preprocessor symbols of the editor's active build target, so code under
`#if UNITY_IOS` is plain text to the compiler while that target is Android, and code under `#if !UNITY_EDITOR`
always is. A clean answer for such a file says so on its second line: how many lines are in branches that other
symbols switch on, and for each branch the fewest symbols to change for it to compile (the `#if`s around it
included), in the form `defines` takes. Branches of another Unity version (`#if !UNITY_2021_1_OR_NEWER`) and
`#if false` are not counted.

```
No diagnostics (errors, warnings) in Assets/Scripts/Accounts/GameCenterSignIn.cs
Not compiled: 114 lines in inactive #if branches; to check them, pass defines [UNITY_IOS].
```

Several sets are listed as `one call each: [UNITY_ANDROID, !UNITY_EDITOR]; [UNITY_IOS]`: two branches of one `#if`
chain never compile together.

`defines` adds symbols to every project of the request and leaves out those written `!NAME`, on a copy of the
workspace: the session and its next answers keep the projects' own symbols. An entry may hold several, separated
by `;` as in `DefineConstants`. Only the projects a request compiles are parsed and compiled again (about a second
for a file of a large `Assembly-CSharp`). Symbols that the project's Player settings define for one platform only
(`ProjectSettings/ProjectSettings.asset`, `scriptingDefineSymbols`) are named like any other. A symbol to leave
out that no project defines is named at the end of the answer: a misspelt one changes nothing. A clean answer with
`defines` names the symbols to add to them for the branches still inactive, never one the request already sets.

Only the symbols change. References stay those of the editor's build target, so a type that only a plugin of the
other platform provides is reported missing, and package assemblies that Unity compiled are used as they are.
Editor assemblies get the same symbols, though Unity builds no player from them.

```json
{"file": "Assets/Scripts/Accounts/GameCenterSignIn.cs", "defines": ["UNITY_IOS", "!UNITY_ANDROID", "!UNITY_EDITOR"]}
```
```
No diagnostics (errors, warnings; defines UNITY_IOS, !UNITY_ANDROID, !UNITY_EDITOR) in Assets/Scripts/Accounts/GameCenterSignIn.cs
```

With `defines`, `includeDependents` checks no dependents, because their baseline is the code as Unity compiles it;
scope `project` with the same `defines` checks whole assemblies.

## Refactoring

These tools change files. They write through the session writer: line endings and the final newline follow
`.editorconfig`, each file keeps its encoding, and a `.meta` moves or is deleted with its script. A change
prepared on a workspace that changed meanwhile, or on a file that was edited on disk meanwhile, is refused
without writing anything; run the tool again. A file that cannot be written is listed under the errors and left
unchanged.

`preview: true` reports the planned files and edits and writes nothing. `preview` defaults to `false`.

Each result starts with a one-line summary: `Done: …`, `Preview of …. Nothing was written.`,
`Nothing to change: …`, `Not renamed: …`, `Not deleted: …` or `Cannot …`. After it come
`path: N edits` or `path: N lines changed` lines with the indented edit lines (a preview lists at most 40),
then notes and warnings.

Asset checks use the [asset index](#unity-assets). While it is being built, a refactoring waits for it up to 30
seconds; when it is off or failed, the result says `Assets were not checked`.

### rename_symbol

Renames a type, member, local or parameter everywhere in the project's source: references, overrides and
implementations. It follows Unity's rules.

What it does:

- A type whose file carries its name gets the file and its `.meta` renamed. The GUID is kept, so scenes and
  prefabs keep the script. A rename that changes only the case (`Healthbar` to `HealthBar`) renames the file too.
  Renaming a member never renames its file.
- A serialized field (public, or `[SerializeField]`) gets `[FormerlySerializedAs("old")]` and
  `using UnityEngine.Serialization;`, and the result lists the assets that hold its data (for a field of a
  `[Serializable]` class, the data inside the scripts that hold the class).
  - A serialized auto-property gets `[field: FormerlySerializedAs("<Old>k__BackingField")]`.
  - A field declared as `int a, b;` is split so that only the renamed variable carries the attribute.
  - The using is never added inside an `#if` branch the field is not in (`#if UNITY_EDITOR`), which would break
    player builds.
- A class that `[SerializeReference]` data in assets stores gets `[MovedFrom(true, sourceClassName: "Old")]`. So
  does such a class nested in a renamed type, since Unity stores it as `Outer/Inner`
  (`[MovedFrom(true, sourceClassName: "Weapon/Effect")]`).

What it refuses:

- names that conflict, in two ways: new compiler errors, or an existing identifier that would start referring
  to something else (hiding or shadowing);
- invalid identifiers, and keywords without `@`;
- namespaces, operators, and symbols from packages or assemblies;
- members that override or implement a member of an assembly (for example `ITickable.Tick`).

What it warns about:

- Unity messages, under the old or the new name;
- UnityEvent persistent calls in assets, which call methods and property setters (`set_Volume`) by name;
- AnimationEvents in animation clips and model import settings that call a `MonoBehaviour` method's name
  (`functionName`, matched by name, private methods too);
- string literals equal to the old name;
- the old name in inactive `#if` branches (`#if UNITY_IOS`, `#if !UNITY_EDITOR`): the workspace compiles the
  editor's defines, so that code is text the rename cannot change. Matched by name, they are listed to rename by
  hand;
- assets left unchecked while the asset index is unavailable.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `newName` | string | required | The new identifier (prefix `@` to use a keyword) |
| address | | | [Symbol address](#addressing-a-symbol) |
| `renameOverloads` | bool | false | Also rename the other overloads of a method |
| `renameInStrings` | bool | false | Also rename the name in string literals (`FindProperty("…")`, `Invoke("…")`) |
| `renameInComments` | bool | false | Also rename the name in comments |
| `preview` | bool | false | Report only, write nothing |

A serialized field:

```json
{"symbol": "TankEffects.driveSound", "newName": "engineDriveSound", "preview": true}
```
```
Preview of rename field PD.TanksClash.Gameplay.TankEffects.driveSound to engineDriveSound: 6 edits in 1 file. Nothing was written.
Assets/Scripts/Gameplay/TankEffects.cs: 6 edits
  Assets/Scripts/Gameplay/TankEffects.cs:9:1  using UnityEngine.Serialization;
  Assets/Scripts/Gameplay/TankEffects.cs:15:26  [SerializeField] [FormerlySerializedAs("driveSound")] private SoundEvent engineDriveSound;
  Assets/Scripts/Gameplay/TankEffects.cs:142:17  if (engineDriveSound != null)
  …
Added [FormerlySerializedAs("driveSound")] and using UnityEngine.Serialization so Unity keeps the serialized data.
Assets with data of the field (1; [FormerlySerializedAs] keeps it): Assets/Resources/Vehicles/Sherman.prefab (1)
```

A type whose file is renamed with it:

```
Preview of rename class PD.TanksClash.Gameplay.EntityHealth to EntityHitPoints: 93 edits in 37 files, 1 file renamed. Nothing was written.
Assets/Scripts/Gameplay/EntityHealth.cs: 2 edits, renamed to Assets/Scripts/Gameplay/EntityHitPoints.cs with its .meta (GUID kept)
…
```

A method that UnityEvents call:

```
Preview of rename method PD.Audio.SoundEventBehaviour.Play to PlaySound: 3 edits in 2 files. Nothing was written.
…
Warnings:
  UnityEvents in assets call Play by name (m_MethodName) and are not changed; reassign them in Unity: Assets/Content/Prefabs/Chests/ChestBronze.prefab, Assets/Content/Prefabs/Environment/Props/Mine.prefab, … (+14 more)
```

A refused rename:

```
Not renamed: rename field PD.TanksClash.Gameplay.TankEffects.isBurning to driveBlend conflicts with existing code (11 problems). Pick another name or resolve these first:
Assets/Scripts/Gameplay/TankEffects.cs:37:22  private bool driveBlend;  [CS0102: The type 'TankEffects' already contains a definition for 'driveBlend']
…
```

### safe_delete

Deletes a type or member only if nothing uses it.

It refuses, and lists the references, while code still uses the symbol. Uses inside the symbol's own
declaration do not count; for a type, uses of each of its members count too; uses of the interface members
the symbol implements do not count.

It also refuses:

- a member that something overrides or implements, or one that implements an interface or abstract member;
- a type that other types derive from;
- a MonoBehaviour or ScriptableObject script that scenes, prefabs or assets use, even with `force`.

Without `force: true` it also refuses when:

- assets hold data of a serialized field, also of a field of a `[Serializable]` class inside the scripts that
  hold the class or in `[SerializeReference]` records of the class and its subclasses;
- UnityEvents in assets call a method, or the setter of a property (`set_Volume`);
- AnimationEvents call a function with the name of a `MonoBehaviour` method, whatever its access (matched by name);
- `[SerializeReference]` data in assets stores a class;
- Unity calls the method as a message (`AssetModificationProcessor` and `ScriptableWizard` callbacks included);
- Unity runs it through an attribute or a base class with no code reference: `[RuntimeInitializeOnLoadMethod]`,
  `[InitializeOnLoadMethod]`, `[MenuItem]`, `[ContextMenu]`, `[DidReloadScripts]`, `[PostProcessBuild]`,
  `[OnOpenAsset]`, `[SettingsProvider]` on a method (also on a method of a deleted type); `[InitializeOnLoad]`,
  `[CustomEditor]`, `[CustomPropertyDrawer]`, `[CreateAssetMenu]` on a type; `AssetPostprocessor`,
  `AssetModificationProcessor` and the build callback interfaces (`IPreprocessBuildWithReport`…);
- deleting an enum member renumbers the members after it that have no explicit value, since Unity stores enum
  fields by number;
- code in an inactive `#if` branch names it: the workspace compiles the editor's defines, so a reference under
  `#if UNITY_IOS` or `#if !UNITY_EDITOR` is text the reference search cannot see (matched by name);
- the asset index cannot check a Unity script.

It removes a member with its attributes and documentation comment, a type with every partial part, and a file
left without declarations together with its `.meta`. A file that keeps code in an inactive `#if` branch, a
`global using` or an `extern alias` is kept. A compiler-error check runs after the removal as a backstop.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| address | | | [Symbol address](#addressing-a-symbol) |
| `preview` | bool | false | Report only, write nothing |
| `force` | bool | false | Delete despite asset data, UnityEvent or AnimationEvent calls, a Unity message or entry point, enum renumbering, inactive `#if` code or an unavailable asset index |
| `limit` | int | 30 | References listed when the deletion is refused |

```json
{"symbol": "TankEffects", "preview": true}
```
```
Not deleted: class PD.TanksClash.Gameplay.TankEffects has 5 references in 2 files (uses inside its own declaration do not count). Remove them first:
Assets/Scripts/Gameplay/TankDestructionSystem.cs:10:26  [Inject] private TankEffects tankEffects;
Assets/Scripts/Gameplay/TankDestructionSystem.cs:18:25  tankEffects.StartBurning();
…
Assets/Scripts/Gameplay/VehicleScope.cs:39:50  builder.RegisterComponentInHierarchy<TankEffects>().UnderTransform(transform).AsSelf().AsImplementedInterfaces();
```

A script no code uses, but a prefab does:

```json
{"symbol": "EllipsisLabel", "preview": true}
```
```
Not deleted: assets use the script of class PD.UI.EllipsisLabel (GUID 84f4852bb87d641feb1626b88d7b8c2f): Assets/Resources/UI/PvpSearchScreen.prefab. Remove it from them in Unity first.
```

A successful deletion (from a test fixture):

```
Done: delete class Arena.Orphan: 1 file deleted.
Assets/Scripts/Orphan.cs: deleted with its .meta
```

### organize_usings

Removes unnecessary using directives and sorts the rest, in one file, several files or a whole project.

- A using is unnecessary when the compiler reports it as unused (CS8019) or duplicated (CS0105). It is kept
  when any project that compiles the file needs it, and `<see cref>` uses in documentation comments count.
- A using is kept, and named in a note, when code in an inactive `#if` branch names something it imports,
  attributes without their suffix included (`[DllImport]` keeps `System.Runtime.InteropServices`).
- Sorting follows `.editorconfig` (`dotnet_sort_system_directives_first`,
  `dotnet_separate_import_directive_groups`). Usings stay where they are (at the top of the file or inside the
  namespace), with their comments and blank-line groups.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `file` | string | – | A C# file |
| `files` | string[] | – | Several C# files |
| `project` | string | – | Every file of a project (`Assembly-CSharp`, an asmdef name) |
| `removeUnused` | bool | true | Remove unnecessary usings |
| `sort` | bool | true | Sort the usings |
| `preview` | bool | false | Report only, write nothing |

```json
{"file": "Assets/Scripts/Gameplay/BattleEffects/BattleEffectVisual.cs", "sort": false, "preview": true}
```
```
Preview of organize usings in 1 file: 10 lines changed in 1 file. Nothing was written.
Assets/Scripts/Gameplay/BattleEffects/BattleEffectVisual.cs: 10 lines changed
  Assets/Scripts/Gameplay/BattleEffects/BattleEffectVisual.cs:1:1  using UnityEngine;
  Assets/Scripts/Gameplay/BattleEffects/BattleEffectVisual.cs:3:1
Unused usings removed: 10.
```

A whole project:

```
Preview of organize usings in 1394 files: 51 lines changed in 22 files. Nothing was written.
…
Kept because code in an inactive #if branch may use them:
  Assets/Scripts/EntryPoint/GameScope.cs: PD.EntryPoint
```

A moved using counts as one removed and one added line, so a reorder reports more changed lines than usings
moved.

### format_document

Formats C# files, or a line range of one file, with Roslyn's formatter and the file's `.editorconfig`: indent
style and size, braces, spacing, wrapping and trailing whitespace. Attribute lists that share a line stay on
it, one space apart (`[SerializeField] [Min(0f)]`); a line range changes only attribute lists inside it. On
write, line endings and the final newline follow
`.editorconfig`. The result reports the changed lines.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `file` | string | – | A C# file |
| `files` | string[] | – | Several C# files |
| `startLine` | int | – | First line to format (1-based); only with a single file |
| `endLine` | int | – | Last line to format (1-based, inclusive); only with a single file |
| `preview` | bool | false | Report only, write nothing |

```json
{"files": ["Assets/Scripts/Tutorial/Actions/WaitForControlAction.cs", "Assets/Scripts/Gameplay/TankEffects.cs"], "preview": true}
```
```
Preview of format 2 files: 7 lines changed in 1 file. Nothing was written.
Assets/Scripts/Tutorial/Actions/WaitForControlAction.cs: 7 lines changed
  Assets/Scripts/Tutorial/Actions/WaitForControlAction.cs:11:46  private ControlsGroup clickableGroup;
  Assets/Scripts/Tutorial/Actions/WaitForControlAction.cs:13:43  public BBParameter<string> Regexp;
…
```

Other answers: `Nothing to change: format 1 file.`, `startLine and endLine apply to one file; give a single
file.`, `Lines 5-90 are outside Assets/Scripts/Messy.cs, which has 31 lines.`

## Unity assets

Both tools read the project's text-serialized files: scenes, prefabs, assets, `.meta`, materials, uss,
shadergraph and asmdef. Unity does not need to be running.

A background index of GUIDs and references is built after the workspace loads (about 2.5 seconds for 11,000
assets) and is kept current from file changes. A tool call waits up to 60 seconds for it. If the index is off
(`"assets": {"enabled": false}` in `unilens.json`), failed or still building, the tool says so instead of
answering. Binary-serialized assets are not indexed, and neither are references made by code
(`Resources.Load`, Addressables keys, names in strings).

### find_asset_references

Finds which scenes, prefabs and assets use a script, an asset, a method or a `[Serializable]` type. With
`direction: "uses"` it lists what an asset refers to instead. Use it before renaming, moving or deleting a
MonoBehaviour, ScriptableObject or asset.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `target` | string | – | An asset path (`Assets/UI/Shop.prefab`, `Assets/Scripts/Player.cs`), a 32-character GUID, a type or member name (`Player`, `Game.Player`, `Player.Heal`) or a documentation id (`T:Game.Player`) |
| `direction` | string | `usedBy` | `usedBy`: what uses the target. `uses`: what the asset refers to |
| `file`, `line`, `column`, `name` | | – | Instead of `target`: the declaration in a C# file, as in [addressing](#addressing-a-symbol) |
| `limit` | int | 100 | Most entries per section; 0 lists all |

What it answers depends on the target:

- **Script:** its components with the GameObject path and file id, ScriptableObject assets, and the prefab
  instances and variants that bring it with their prefab. An abstract class lists the components of its
  subclasses. A type that is not a script says why (not a Unity object, nested, generic, file name mismatch, no
  `.meta`). Package scripts such as `UnityEngine.UI.Image` are found through `Library/PackageCache`.
- **Asset:** the files that reference it, with counts. Variants and prefab instances are marked, and `.meta`
  import settings are shown separately.
- **Method:** the persistent UnityEvent calls that target its type, and for a `MonoBehaviour` method the
  AnimationEvents that call a function of its name (`functionName` in clips and model import settings, with the
  line; matched by name, since the clip names no class).
- **`[Serializable]` class:** its `[SerializeReference]` records.
- **Field:** the same answer as `find_serialized_field_usages`. A public property of a Unity object with a public
  setter also lists the UnityEvent calls of its setter (`set_Volume`).
- **`direction: "uses"`:** the assets it refers to, Unity built-in resources, GUIDs without an asset, and
  import settings.

```json
{"target": "PD.TanksClash.Gameplay.VehicleScope", "limit": 3}
```
```
PD.TanksClash.Gameplay.VehicleScope is the script Assets/Scripts/Gameplay/VehicleScope.cs (guid 20e6cb79fe8e44e1bab16c26aae80cc1): 1 component in 1 prefab; 29 prefab instances in 29 prefabs
Components:
Assets/Resources/Vehicles/Sherman.prefab
  Sherman  &704646420796642963
Prefab instances that bring it with their prefab:
Assets/Resources/Vehicles/Abrams.prefab
  Abrams  &5020798152753863177  variant of Assets/Resources/Vehicles/Sherman.prefab
…
… and 26 more in 26 files
Subclasses with their own scripts (ask for them by name): WalkerScope
```

An asset:

```json
{"target": "Assets/Content/UI/Button.prefab", "limit": 2}
```
```
Assets/Content/UI/Button.prefab (guid dfedc966a0cd30b47826dc10b36d9a6e): referenced by 31 files, 3,368 references
Assets/Content/UI/ButtonChangeTank.prefab  80 references; a variant of it
Assets/Content/UI/HangarScreen/AmmoEquipWidget.prefab  214 references; 4 instances: AmmoEquipWidget/ButtonsGroup/ButtonUnequip, …
… and 29 more
```

What an asset uses:

```json
{"target": "Assets/Resources/Vehicles/Sherman.prefab", "direction": "uses", "limit": 3}
```
```
Assets/Resources/Vehicles/Sherman.prefab (guid 1ae3d624e12854caeb1c947f1b1a6d7b) uses 35 assets (179 references)
  Assets/Content/Audio/SFX/Tank04_loop_SE.asset  1
  Assets/Content/Physics/VehicleGroundSupport.physicMaterial  32
  Assets/Content/Prefabs/VFX/HealEffect.prefab  1
… and 32 more
```

A method that UnityEvents call:

```json
{"target": "SoundEventBehaviour.Play", "limit": 1}
```
```
PD.Audio.SoundEventBehaviour.Play: 24 persistent UnityEvent calls in 13 files (and 71 on other types with a method of that name).
Assets/Content/Prefabs/Chests/ChestBronze.prefab:58822:1  ChestBronze.landed → ChestBronze
… and 23 more
```

### find_serialized_field_usages

Finds the scenes, prefabs and assets that store a value of a serialized field, and the prefab instances that
override it (`m_Modifications` `propertyPath`), with the line of each. Use it before renaming, retyping or
removing a field: data in assets is lost unless a rename keeps it with `[FormerlySerializedAs]`.

It also reports Unity's facts about the field: the serialized key (`<Name>k__BackingField` for
`[field: SerializeField]`), `[FormerlySerializedAs]` names (searched too), `[SerializeReference]`, and why a
member is not serialized if it is not. Fields on components of subclasses count. A field of a `[Serializable]`
class is followed into the script fields that hold it (as `T`, `T[]` or `List<T>`, or as a subclass), and the
`[SerializeReference]` records of the class and its subclasses are counted: each record stores every field of its
class.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `symbol` | string | – | A field or property: name (`health`), `Type.member` (`Player.health`), full name or documentation id (`F:Game.Player.health`) |
| `file`, `line`, `column`, `name` | | – | Instead of `symbol`: the declaration in a C# file |
| `limit` | int | 50 | Most files listed; 0 lists all |

```json
{"symbol": "EntityTarget.cameraAnchor"}
```
```
PD.TanksClash.Gameplay.EntityTarget.cameraAnchor (Transform) is serialized as "cameraAnchor".
Scripts: EntityTarget (Assets/Scripts/Gameplay/EntityTarget.cs). 2 files: 2 values, 0 prefab overrides. 3 of 5 objects of the script have no saved value yet (they use the default until saved).
Assets/Resources/Vehicles/Walkers/Arachnid1.prefab:1929:3  cameraAnchor: {fileID: 135542853407049089}  [1 value]
Assets/Resources/Vehicles/Walkers/KV2Mech.prefab:2332:3  cameraAnchor: {fileID: 858769898859348938}  [1 value]
```

Prefab overrides and a former name (from a test fixture):

```json
{"symbol": "Turret.turnSpeed"}
```
```
Game.Turret.turnSpeed (float) is serialized as "turnSpeed"; [FormerlySerializedAs] "rotationSpeed": data under the old names is searched too.
Scripts: Turret (Assets/Scripts/Turret.cs). 4 files: 2 values, 2 prefab overrides.
Assets/Prefabs/Tank.prefab:40:3  turnSpeed: 3  [1 value]
Assets/Prefabs/TankVariant.prefab:16:7  propertyPath: turnSpeed  [1 override = 9]
Assets/Scenes/Battle.unity:56:7  propertyPath: rotationSpeed  [1 override = 12, old name rotationSpeed]
```

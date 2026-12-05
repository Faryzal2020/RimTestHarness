# RimTestHarness

A development-only RimWorld 1.7 mod plus a Node runner that let an AI agent (or a script) drive the game for automated mod testing: launch headless with an isolated save-data folder, run commands on the game's main thread over loopback HTTP/JSON, and capture per-tick Combat Extended turret/projectile telemetry into SQLite. It implements §4 phases 1-2 and §7 of [`docs/AI_MOD_TESTING_ANALYSIS.md`](docs/AI_MOD_TESTING_ANALYSIS.md).

Built and verified on 2026-10-16 against RimWorld **1.7.4980 rev60** (macOS arm64, CoreCLR/WaylithClr runtime), Harmony workshop build 3.0.0-rc.3, Combat Extended workshop 2890901044, and `Faryzal2020.AMCCE_copy` (AbsolutelyMoreCannonsCE). Anything not covered by the verification record at the bottom is marked **[UNVERIFIED]**.

**Never ship this mod in a release mod list.** It opens an HTTP server (loopback only, no auth) and patches the game.

## Install

Clone into the game's `Mods` folder so the folder name is `RimTestHarness`:

```bash
cd "<RimWorld install>/Mods" && git clone https://github.com/Faryzal2020/RimTestHarness.git
```

The prebuilt `Assemblies/RimTestHarness.dll` is committed, so the mod works without building. The runner assumes it lives at `<GameRoot>/Mods/RimTestHarness/runner`; from anywhere else pass `--game=<GameRoot>` (and `--exe=` if needed).

## Platforms

| | macOS | Windows | Linux |
|---|---|---|---|
| Mod DLL | verified (arm64) | **[UNVERIFIED]** | **[UNVERIFIED]** |
| Runner (`launch`/`stop`/`quit`) | verified | **[UNVERIFIED]** | **[UNVERIFIED]** |
| Native SQLite | `libe_sqlite3.arm64.dylib` / `.dylib` | `e_sqlite3.dll` (x64) | `libe_sqlite3.so` |

Platform handling:

- **Game binary.** The runner tries `RimWorld.app/Contents/MacOS/RimWorld` (macOS), `RimWorldWin64.exe` then `RimWorld.exe` (Windows), `RimWorldLinux` then `RimWorld` (Linux). Override with `--exe=PATH` or `RIMTEST_GAME_EXE`.
- **Game assemblies for the build.** The csproj looks for `Assembly-CSharp.dll` in `RimWorld.app/Contents/MacOS`, then next to the executable, then `RimWorldWin64_Data/Managed` / `RimWorldLinux_Data/Managed`. Override with `dotnet build -c Release -p:GameManaged=<folder>`; `-p:GameRoot=` and `-p:WorkshopRoot=` override the game and Workshop roots.
- **Stopping the game.** POSIX uses SIGTERM then SIGKILL; Windows uses `taskkill /T`, then `taskkill /T /F`.
- **Player.log fallback.** macOS `~/Library/Application Support/Ludeon Studios/RimWorld by Ludeon Studios/Logs/Player.log`; Windows `%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios\Logs\Player.log`. Once the game is up the runner uses the path the game reports (`status.logPath`).

**Check first on Windows/Linux:** this mod targets the 1.7 CoreCLR engine (net10.0). If the install has no `UnityStubs.dll` next to `Assembly-CSharp.dll`, it is a different engine build and the harness DLL will most likely not load. Also confirm the command-line switches (`-Headless`, `-quicktest`, `-savedatafolder=`, `-NoCrashDialog`, `-WindowSize=`) exist there.

## Using it from an AI agent

Any agent that can run terminal commands (Claude Code, Google Antigravity, ...) can drive the game today through `node runner/runner.js ...`; point it at this README. An MCP server wrapper is planned; it will be a stdio server you can register in Claude Code or in Antigravity's `mcp_config.json`.

```
RimTestHarness/
  About/About.xml                 packageId rimtestharness.harness, loadAfter brrainz.harmony / CE / AMC
  Assemblies/                     RimTestHarness.dll (build output) + Microsoft.Data.Sqlite 8.0.31, SQLitePCLRaw.core 2.1.13,
                                  SQLitePCLRaw.provider.dynamic_cdecl 2.1.13 (copied from RimSearcher_DataMod)
  Native/                         libe_sqlite3.arm64.dylib, libe_sqlite3.dylib (x64), libe_sqlite3.so, e_sqlite3.dll (from RimSearcher_DataMod)
  Source/RimTestHarness/          C# project (net10.0)
    HarnessMod.cs                 Verse.Mod entry: Harmony, log capture, main-thread pump, telemetry probe, HTTP server, harness.port
    MainThread.cs                 ConcurrentQueue drained by a Harmony postfix on Verse.Root.Update; multi-frame jobs
    HeadlessLongEvents.cs         headless-only prefix that lets synchronous long events (autosave) run (see "Headless long events")
    HarnessServer.cs              HttpListener on 127.0.0.1:<port>
    Commands.cs / Args.cs         command table (lifecycle, time, debug, spawn, query)
    ObjectCommands.cs             read_object, set_member (reflection on any object by path), things_near (thing grid)
    ActionCommands.cs             damage_thing, ignite_thing, pawn_hold (and its patches, installed on first use), pawn_down,
                                  set_roof, set_guest_status,
                                  launch_projectile
    TurretCommands.cs             CE/AMC turret commands (reflection by type name)
    Reflect.cs                    compiled expression-tree getters for by-name member access (no per-call allocation)
    LogCapture.cs                 cursor-addressable ring of every engine log line
    Telemetry/Ring.cs             SPSC struct ring buffers + sample/event structs
    Telemetry/TelemetryStore.cs   SQLite writer thread, schema, read connection
    Telemetry/SqliteNative.cs     loads Native/libe_sqlite3 and registers SQLitePCLRaw's dynamic_cdecl provider
    Telemetry/ProbeHooks.cs       hook bodies shared by both probes (events, samples, turret edge-trigger, flecks, AMC mode swap)
    Telemetry/CeProbe.cs          patches on CE projectile/turret methods (resolved by name) + CE field readers
    Telemetry/VanillaProbe.cs     patches on vanilla Projectile/Building_TurretGun + their field readers (when CE is absent)
    Telemetry/CeHeadlessShim.cs   headless-only finalizer on CE BoundsInjector.BoundMap (see "Headless CE")
    Telemetry/TelemetryCommands.cs telemetry_start/stop, track_summary, turret_timeline, samples, events, telemetry_sql
  docs/                           AI_MOD_TESTING_ANALYSIS.md (design analysis this mod implements)
  runner/runner.js                Node CLI: launch/stop/wait, every harness command, sql against the telemetry db
  runner/runs/<session>/          isolated -savedatafolder per launch (Config/ModsConfig.xml, harness.port, session.json,
                                  exit.json, runner-stdout.log, telemetry/<runId>.db)
```

## Build

```bash
cd "Source/RimTestHarness" && dotnet build -c Release
```

Requires the dotnet SDK (10.0.400 used). Output goes to `Assemblies/RimTestHarness.dll`. The csproj references the installed game's `Assembly-CSharp.dll` (see Platforms for where it looks), `UnityStubs.dll`, `Brutal.Core.Maths.dll` and the workshop 1.7 `0Harmony.dll` directly (exact build match); when those paths are absent it falls back to the `Krafs.Rimworld.Ref 1.7.4979-alpha` and `Lib.Harmony 2.3.3` (ExcludeAssets=runtime) NuGet packages **[UNVERIFIED fallback path]**. `CombatExtended.dll` is referenced optionally for IDE navigation only; no code references CE types, everything CE/AMC is resolved by name.

**Why net10.0 and not net472.** RimWorld 1.7 runs on CoreCLR; the 1.7 Harmony mod ships a net10.0 `0Harmony.dll` (Harmony 3.0.0-rc.3) and `Krafs.Rimworld.Ref` 1.7.x ships only `ref/net10.0`. A net10.0 class library loaded with `Assembly.LoadFrom` (what `ModAssemblyHandler.ReloadAll` does) is the same shape as Harmony's own DLL, and it compiles cleanly against the net10.0 game assemblies, which a net472 project cannot do without facade hacks. Verified: the DLL loads, patches apply, commands run (see record below). Existing net4x mods (CE net40, AMC net472) load alongside it unchanged.

No DLL hot reload exists in 1.7: rebuild, then quit and relaunch the game.

## Run

```bash
cd runner
node runner.js launch                                   # core + Harmony + harness, headless, -quicktest, waits for Playing
node runner.js launch --mods=ludeon.rimworld,brrainz.harmony,ceteam.combatextended,faryzal2020.amcce_copy,rimtestharness.harness
node runner.js launch --windowed=1280x720 --port=18575 --savedata=runs/mywin   # windowed (GPU) run on another port
node runner.js status
node runner.js tick 600
node runner.js spawn_pawn kindDef=Colonist faction=player x=125 z=125
node runner.js debug_action 'path=Actions\Finish All Research'
node runner.js telemetry-start myrun; node runner.js tick 600; node runner.js telemetry-stop
node runner.js track-summary 36395
node runner.js turret-timeline 36380
node runner.js sql "SELECT id, count(*), max(height) FROM proj_samples GROUP BY id" --table
node runner.js quit 7          # prints the process exit code from exit.json
node runner.js stop            # SIGTERM/SIGKILL the game if it hangs
```

Node >= 22.5 (26.7 used); no npm dependencies (`node:sqlite`, `fetch`). `launch` writes `Config/ModsConfig.xml` (`ModsConfigData{version, activeMods, knownExpansions}`, version taken from `<GameRoot>/Version.txt`) into a fresh folder under `runner/runs/<timestamp>` (or `--savedata=DIR`), starts a detached supervisor that spawns

```
RimWorld.app/Contents/MacOS/RimWorld -Headless -quicktest -NoCrashDialog -savedatafolder=<dir> -TestPort=<port>
```

(`-WindowSize=WxH` replaces `-Headless` with `--windowed`), records the game pid in `session.json` and the exit code in `exit.json`, then polls `harness.port` and `status` until `programState=Playing && !anyLongEvent` (`--wait=menu|port|none`, `--timeout=S`; on timeout the game is killed). All later commands use the last launched session or `--savedata=DIR`; the generic form `node runner.js <command> key=value ...` reaches every harness command, `--json='{...}'` for nested arguments, `--raw` for the full `{ok,result|error}` envelope.

The HTTP protocol is `POST http://127.0.0.1:<port>/<command>` with a JSON object body (or `POST /` with `{"cmd","args","timeout_ms"}`); `GET /help` lists commands. Every response is `{"ok":true,"result":...}` or `{"ok":false,"error":"...","type":"..."}`. Commands run on the main thread (Harmony postfix on `Verse.Root.Update`, which both `Root_Entry.Update` and `Root_Play.Update` call via `base.Update()`, in headless mode too) unless marked off-thread; exceptions are caught and returned, never thrown into the game loop.

## Matrix runs

`node runner.js matrix <spec.json> [--out=report.json] [--port=N] [--only=caseName]` launches the game once per control and per case (sequentially, default port 18620, each game quit before the next starts and never left running on failure or timeout), subtracts the errors seen in a control run, runs probe commands and checks expectations. Exit code 0 when every case passes, 1 otherwise. Savedata goes to `runner/runs/matrix_<stamp>/<control-or-case-name>`. Without `--out` the report is printed to stdout. If another game instance is running the matrix waits for it to exit.

```json
{
  "defaults": { "wait": "menu", "quicktest": false, "timeout": 400, "extra": "" },
  "controls": { "ce": { "mods": ["ludeon.rimworld", "..."], "extra": "" } },
  "cases": [{
    "name": "example",
    "mods": ["..."],
    "extra": "-Flag",
    "wait": "playing", "quicktest": true,
    "baseline": "ce",
    "files": [{ "path": "Config/Some.xml", "content": "<xml/>" }],
    "probes": [{ "as": "mode", "cmd": "get_static", "args": { "type": "T", "member": "M" } }],
    "expect": {
      "unexpectedErrors": 0,
      "errorsMatching": [{ "pattern": "^regex", "count": 1 }],
      "probes": { "mode.value": "CE", "defs.count": { "min": 1 }, "wins": { "contains": "Dialog_MessageBox" } }
    }
  }]
}
```

`extra`, `wait`, `quicktest`, `baseline`, `files`, `probes`, `expect` are optional per case (`wait`, `quicktest`, `timeout`, `extra` fall back to `defaults`). `files` are written under the case's savedata before launch (paths must stay inside it). A probe argument that is exactly `"${<as>.<path>}"` is replaced by that value of an earlier probe's result (`"${turret.id}"` after a `spawn_thing` probe named `turret`), and `"${<as>.<path>}+N"` / `-N` by that number plus or minus the integer N (`"${cell.x}+4"`); a reference to nothing fails the probe. `skipUnlessInstalled` (packageIds) skips the case when one of them is not installed in the game's `Mods` folder or the Steam Workshop folder next to the game (compared without case): it is reported as `{name, pass: true, skipped: "not installed: ..."}`, printed as `SKIPPED`, and a control that only skipped cases name is not run. A control named in `baseline` is run once and reused; a case without `baseline` treats every error as unexpected.

Errors are collected with `log level=error limit=20000` after the wait target is reached and after the probes. An error whose first line matches an `errorsMatching` pattern is counted for it (`count` must match exactly) and is never unexpected; any other error is unexpected when its normalised text (first line, digit runs replaced by `#`) is absent from the control's normalised errors. `unexpectedErrors`, when given, must equal the number of unexpected errors. Probe expectations address `probes` by dotted path (numeric segments index arrays, `length` gives an array's length): a literal means deep equality, `{min,max}` a numeric range, `{contains}` a substring of the JSON of the value.

Report: `{ startedAt, controls: { <name>: { errors: string[] } }, cases: [{ name, pass, failures: string[], errorsTotal, unexpectedErrors: string[], probes: { <as>: <result> } }] }`. A case that cannot run (undefined baseline, malformed case, launch timeout, game exit, failed probe command) is reported as failed with the reason in `failures`; a failed control additionally carries an `error` string and fails its dependent cases.

## Commands

| Command | Arguments | Notes |
|---|---|---|
| `status` | | programState, scene, anyLongEvent, ticksGame, paused, timeSpeed, windowsForcePause, windows (open window types), mapId/mapCount/mapSize, errors/warnings, headless, gameVersion, saveDataFolder, logPath (`Application.consoleLogPath`), backend (`CE`, `Standalone` or `none`: which `Building_TurretGunCE` type resolves at call time), probe (`ce`, `vanilla` or `none`: which telemetry probe is installed), probeLog (its install log), ceProbe (the CE probe is installed), ceProbeLog, ceBoundsShim, headlessLongEvents (enabled, released, last), telemetry, activeMods |
| `log` | since, level (message/warning/error), limit, stack, contains | off-thread; own 50k-entry ring fed by `Application.logMessageReceivedThreaded` (the hook Verse.Log itself uses), cursor `next`. Lines logged before the harness loaded are backfilled from `Verse.Log.Messages` plus a snapshot of its private off-main-thread queue (all of mod loading; main-thread lines are still capped at the game's last 1000) and carry `early: true`; they count in `status.errors`/`warnings` |
| `save_game` | name | `GameDataSaveLoader.SaveGame` to `<savedata>/Saves/<name>.rws`; returns file size, fails if no file was written |
| `load_save` | name | `GameDataSaveLoader.LoadGame`; file must exist in `<savedata>/Saves` (the error lists the saves there); poll `status` until Playing |
| `new_quicktest_game` | | queues the Play scene with `Current.Game=null` (and `ProgramState=Entry`) so `Root_Play.Start` runs `SetupForQuickTestPlay`; works from the menu or a running game |
| `main_menu` | | `GenScene.GoToMainMenu()` |
| `reload_playdata` | timeout_s (300) | main menu only (`ProgramState.Entry`, no long event running): queues the long event a language reselect queues (`LanguageDatabase.SelectLanguage`: `PlayDataLoader.ClearAllPlayData()` + `LoadAllPlayData()`, async) and returns `{reloaded:true, elapsedMs}` once it and its `ExecuteWhenFinished` actions are done. The game builds new `ModContentPack`s but keeps the existing `Mod` instances (bound to the old packs), so `mod_info` lists no `modClasses` afterwards. The HTTP wait is still `timeout_ms` (120 s default): pass a larger one for slow reloads |
| `pause`, `set_speed` | speed 0-4 or name | `TickManager.Pause()`, `CurTimeSpeed` setter |
| `tick` | n, budgetMs (250) | pauses, then `TickManager.DoSingleTick()` n times, spread over frames by wall-clock budget; returns ticked/startTick/ticksGame |
| `dev_mode` | on | `Prefs.DevMode` |
| `set_debug` | field, value | any public static bool on `DebugSettings` (unlimitedPower, godMode, enableStoryteller, ...) |
| `list_debug_actions` | path, depth, limit | walks `Dialog_Debug.rootNode` (`TrySetupNodeGraph`/`TrySetupChildren`); paths like `Actions\Finish All Research`, `Settings\Unlimited Power` |
| `debug_action` | path, pawnId | `Dialog_Debug.GetNode(path).action()`; `ToolMapForPawns` nodes take pawnId; `ToolMap`/`ToolWorld` nodes are refused (they read `UI.MouseCell()`). Returns `openedWindows`: many `...` actions only open a menu, which headless nobody can click and which force-pauses the game until closed |
| `windows` | close (all / index / type) | list open windows with their menu options; `close=all` removes menus and pausing dialogs |
| `choose_option` | label or index, window | picks an option in the topmost `FloatMenu` / `Dialog_DebugOptionListLister` the way a click does (close, then run); returns the next menu if one opens, so chained debug menus (faction -> points) can be driven. Map-tool options are refused |
| `spawn_thing` | defName, x, z, stuff, count, rot, faction (player for buildings), power | stuff must be allowed for the def (`GenStuff.AllowedStuffsFor`); count above `stackLimit` is clamped and reported in `note`; `ThingMaker.MakeThing` + `SetFactionDirect` + `GenSpawn.Spawn`; forces `CompPowerTrader.PowerOn` when `power` or `DebugSettings.unlimitedPower` (unconnected traders are never ticked by a PowerNet) |
| `destroy_thing` | id, mode (`Vanish`) | `Thing.Destroy(mode)` for a spawned thing; mode is a `Verse.DestroyMode` name (`Vanish`, `KillFinalize`, `Deconstruct`, `Refund`, ...), case-insensitive; an unknown name is an error listing the valid ones. Returns `{destroyed, mode}`. `Deconstruct` leaves the building's materials where it stood |
| `spawn_pawn` | kindDef (Colonist), faction (player/hostile/none/defName/name), x, z, nearest (true), radius | `PawnGenerator.GeneratePawn` + `GenSpawn.Spawn`; moves to `CellFinder.StandableCellNear` if the cell is blocked |
| `draft` | pawnId, on | `pawn.drafter.Drafted` |
| `order_job` | pawnId, jobDef (Goto), targetId or targetX/targetZ, count | `JobMaker.MakeJob` + `Pawn_JobTracker.TryTakeOrderedJob`; also returns `reachable` (`Reachability.CanReach`) and `standable` |
| `place_blueprint` | defName, x, z, rot, stuff | `GenConstruct.CanPlaceBlueprintAt` then `PlaceBlueprintForBuild`; stuff validated like `spawn_thing`; an identical blueprint on the cell is replaced (vanilla behaviour) |
| `query_things` | id, defName, class, mapId, limit, deep | summary: id, def, class, pos, rot, hp, faction, stack, comps; pawn block (kind, name, dead, downed, drafted, curJob, curJobTarget, health, hostileToPlayer, incapableOfViolence: the `Violent` work tag disabled, so the pawn fires no weapon); turret block (targets, topRotation, gun, verb, warmup/cooldown, CE ammo/fire mode/active/holdFire, powerOn); any other thing with a CE or AMC Standalone ammo comp (an autoloader's own comp, a loose gun) gets a top-level `ammo` block (`magCount, magSize, hasMagazine, currentAmmo, selectedAmmo, useAmmo, ammoSet`), and a `Building_AutoloaderCE` an `autoloader` block (`isReloading, targetTurretId` (-1 none), `shouldReplaceAmmo, ticksToComplete`; each only when the backend type has the member); `deep` adds inspect strings, draw position and `compState`: every declared field and property of each comp outside the `Verse`/`RimWorld` namespaces (numbers, bools, strings, vectors, things as `{id, def, pos}`, defs as names, materials; anything else as `ToString()`), where a collection (array, list, queue, set, dictionary) prints as `{count, items}` with the first 32 items (scalars as above, a dictionary entry as `{key, value}`, other objects through the `def_dump` formatter one level deep: `{$class, ...public fields}`); a turret also gets `gunCompState`, the same for its gun's comps (fire modes, ammo) |
| `cell_info`, `find_cell` | x, z, radius, clearRadius | terrain/standable/things at a cell; nearest standable cell with a clear radius |
| `defs` | type, contains, limit, mod | DefDatabase listing; `mod` keeps only defs whose `modContentPack.PackageId` equals it (case-insensitive) |
| `mod_info` | mod | loaded mods in load order: packageId, name, rootDir, loadOrder, loadFolders, assemblies (name, location), modClasses (`LoadedModManager.ModHandles` types whose `Content` is this pack); `mod` is a case-insensitive packageId substring |
| `harmony_patches` | owner | every Harmony patch as `owner\|kind\|Target::Method(ParamTypes)\|Patch::Method`, sorted ordinally; `owner` is a case-insensitive substring |
| `get_static` | type, member | `member` is a dotted path: static field/property (any visibility), then instance fields/properties; returns `{found, value}` (`ToString()`); unknown type or member is `found:false`, not an error |
| `read_object` | root, path, depth (2), mapId; or call, arg | reads any object by reflection. `root`: `thing:<id>` (a spawned thing; motes too), `comp:<id>:<CompTypeName>` (the thing's comp of that type or a subclass, simple or full name; a turret's gun's comps are searched too), `mapComponent:<TypeName>` (the current map's, or `mapId`'s), `static:<Full.TypeName>`. `path`: dotted field/property names of any visibility (static on a `static:` root, then instance), `[i]` indexes a list or other enumerable (`barrelRecoilTicksRemaining[0]`), a segment `Name()` calls a zero-argument method (instance, or static on a `static:` root). Instead of `root`, `call` (`Full.Type.Method`) calls a static method of one argument with `arg` (a root, e.g. `thing:<id>`); `path` then applies to its result. Returns `{root, call, path, type, value}`, `value` through the `def_dump` formatter (objects as `{$class, ...public fields}` down to `depth`, 300-item cap, `<cycle>`, an empty collection `[]`). A segment that does not resolve, a null before a segment, or an index out of range is `ok:false` naming the segment |
| `set_member` | root, path, value, mapId | sets a field or property (any visibility) at `path` from `root` (as `read_object`); the last segment must be a member name, and its owner must not be a struct. `value` is required (a missing key is `ok:false` "value is required"; JSON `null` sets null) and converts to bool, number, string, enum name, def name (the member's Def type), thing (`thing:<id>` or a thing id), a `LocalTargetInfo` (the same thing forms, or `invalid`; e.g. a turret's `currentTargetInt`) or null; a JSON array sets a new `List<T>` of such values on a member a `List<T>` can be assigned to (e.g. `[]` empties an AMC barrel extension's `selectableBurstCounts`, `[3,5,10]` puts its numbers back). A setter or getter that throws is `ok:false` naming its own exception. Returns `{root, path, type, old, new}` (`new` read back after setting; one level deep) |
| `things_near` | x, z, radius (1; max 55), def, category, class, mapId | things in the map's thing grid within `radius` of the cell, so motes, filth and projectiles are included; nearest cell first, each thing once. Filters: `def` exact defName, `category` a `ThingCategory` name, `class` a type-name substring. Rows `{id, def, class, category, cell}`, plus `exactPosition {x,y,z}` for a mote |
| `damage_thing` | id, def (`DamageDef`), amount, armorPenetration (the def's `defaultArmorPenetration`, else 0), instigatorId, angle (-1) | `Thing.TakeDamage(new DamageInfo(def, amount, armorPenetration, angle, instigator))`, so every factor the game applies applies (the thing def's `damageMultipliers`, a building's `buildingDamageFactor*`, armour, comps' `PostPreApplyDamage`, `GenMath.RoundRandom` rounding). Returns `{id, def, damageDef, amount, armorPenetration, hpBefore, hpAfter, absorbed, destroyed, totalDamageDealt, deflected, healthBefore, healthAfter, downed, dead}`: `hpBefore`/`hpAfter` are `HitPoints` (null for a pawn, which has no hit points; a pawn has `healthBefore`/`healthAfter`, the summary health 0-1, and `downed`, `dead`; these three are null for other things). `absorbed` is true when the damage worker's `Apply` was never reached: `PreApplyDamage` absorbed it (a shield, a comp), the amount was 0, or a mod's patch on `TakeDamage` stopped it (seen through a prefix on the worker type's `Apply`, installed the first time that type is used). An unknown def is an error |
| `ignite_thing` | id, size (1) | the game's `FireUtility`: `TryAttachFire(size)` for a thing that can carry a fire (`CanEverAttachFire`: a flammable pawn), otherwise `TryStartFireIn` on the cells under the thing, its position first, then its other cells, stopping at the first that takes a fire (it refuses a cell where nothing, terrain included, is flammable, or that already burns). Returns `{id, def, how, cell, burning}`: `how` = `attached`, `started` or `none` (then also `reason`), `cell` where a fire was started, `burning` = `Thing.IsBurning()` (a fire attached to it, or one in a cell it covers) |
| `pawn_hold` | id, ticks | holds a standing pawn on its cell for `ticks` (0 releases it at once; `ticks` is required). The pawn's current job is replaced by a Wait job on its cell (never expires, no ranged auto-attack); from then every `Pawn_JobTracker.StartJob` for it is skipped while that job runs, or replaced by a new Wait job when something ended it (an ordered job, a lord's interruption, `StopAll`), and the skipped job's reservations are released. `Verb.TryStartCastOn` (every ranged or melee attack; Combat Extended's verbs call this base) and `MentalStateHandler.TryStartMentalState` return false for it; on hold its mental state (if any) is ended, its queued jobs cleared, its stance and its verbs' bursts reset. The hold ends after `ticks` (checked after every `TickManager.DoSingleTick`), on `ticks:0`, on `pawn_down`, or when the pawn is downed, killed or despawned; at the end its Wait job is ended so it picks its own job again. A hold of a pawn from an earlier game (a new game was started while it was held) ends without touching the pawn. **Guaranteed while held**: it stays on its cell unless something moves it directly (a teleport, a skip, being carried), starts no attack and no mental state (so no panic flee), is awake (a Wait job does not sleep), and stays a target a turret's automatic search accepts as far as the pawn's own state goes (hostile, not downed). **Not guaranteed**: it can be hurt, downed or killed (then the hold ends); its lord and duty are untouched, so a duty with `threatDisabled` (a sleeping or defending group) or a fogged cell still keeps it out of target searches, and its faction's relations are not changed; needs and health keep running. Patched on first use (prefixes on `StartJob`, `Verb.TryStartCastOn`, `TryStartMentalState`, a postfix on `DoSingleTick`), so runs that never hold carry none of these. Returns `{id, held, cell, untilTick, curJob}`, or `{id, held:false, released, curJob}` for 0 (`released` false when it was not held or the hold had ended). A downed or dead pawn is an error |
| `pawn_down` | id | ends a `pawn_hold`, then `HealthUtility.DamageUntilDowned(pawn, allowBleedingWounds: false)`, the method of the game's own debug action "Damage until down" (which sets `forceDowned`, so no death on downing), without bleeding wounds so the pawn does not bleed to death afterwards, then keeps the pawn down: a prefix on the game's private `Pawn_HealthTracker.MakeUndowned` (patched on first use) skips it for every pawn `pawn_down` downed, until it dies or the game ends (no command lets it up). Without this a pawn downed by pain shock stood up again as soon as natural healing took its pain under the threshold (seen a few hundred ticks later, about 1 pawn in 20). Nothing else about the pawn changes (it stays awake, in the state the downing left it). Returns `{id, downed, dead, releasedHold, keptDown, health}`. A dead pawn is an error |
| `set_roof` | x, z, radius (0), roof, mapId | `RoofGrid.SetRoof` on every in-bounds cell within `radius` of the cell (0: that cell only); `roof` is a `RoofDef` name (`RoofRockThick`, `RoofConstructed`, ...) or `none` to clear. No support or collapse check is made, so the roof stays where nothing holds it up (a game-made roof change, e.g. a wall removed, may still collapse it). Returns `{count, cells:[{x, z, roof, thick}]}` read back after setting; an unknown roof is an error |
| `set_guest_status` | id, status, faction (player) | `Pawn_GuestTracker.SetGuestStatus`: `status` is a `GuestStatus` name (`Prisoner`, `Guest`, `Slave`, case-insensitive) of `faction` (`player`, or a faction's def name or name), or `none` to clear it. A pawn of that faction, or without a guest tracker, is an error. Returns `{id, isPrisoner, isSlave, hostFaction, hostileToPlayer}` |
| `launch_projectile` | def, x, z, tx, tz, launcherId (none), mapId | spawns a projectile of `def` at (x, z) and calls `Projectile.Launch(launcher, cell centre, target cell, target cell, ProjectileHitFlags.All)`, so it flies as the class flies and impacts as the class impacts (the vanilla probe records its `launch`/`impact` like any other). Only for a class built on `Verse.Projectile` (vanilla, and every AMC Standalone kernel projectile, e.g. `Bullet_20x138mm_AP`, `Airburst_Fragment`); any other class, Combat Extended's `ProjectileCE` included, is `ok:false` naming the class. Returns `{id, def, class, from, to, launcherId}` (-1 without a launcher) |
| `def_dump` | defName, type (`ThingDef`), depth (4) | reflective dump of a def: `{defName, defType, defClass, bases, mod, tree}`. `type` is a Def type name; a simple name that is not a vanilla type is also tried as `CombatExtended.<name>` then `AbsolutelyMoreCannons.Standalone.<name>`. `tree` holds the public instance fields (not `modContentPack`, `fileName`, `shortHash`, `index`, `debugRandomId`, `generated`, `cached*`); numbers, bools, strings and enums as values, a Def reference as `"DefType:defName"`, a `System.Type` as its name, lists, sets and other enumerables as arrays (first 300 then a final `\"<truncated: N items total>\"` element; empty ones omitted; dictionaries as `{key, value}` entries; dictionaries and sets sorted for stable order), keys of `tree` and of every object in ordinal order, a `ThingFilter` as `{"$class": "Verse.ThingFilter", "allowed": [sorted defNames]}` (its allowed thing defs, which are not public fields), other objects as `{"$class", ...fields}`; null is omitted, objects/lists past `depth` are `"<depth limit>"`, a reference cycle is `"<cycle>"`, a field that throws is `"<error: message>"`. Type names are neutral: `CombatExtended.` and `AbsolutelyMoreCannons.Standalone.` print as `CE~.`, `ProjectileImpactFX.` and `AbsolutelyMoreCannons.Standalone.ImpactFX.` as `CE~.ImpactFX.`, so CE-mode and Standalone dumps of one def compare equal. Unknown def or type is an error |
| `gizmos` | id | the thing's gizmos as the command card lists them: the thing is selected first, then `ISelectable.GetGizmos()` is enumerated. Returns `{count, gizmos:[{index, type, label, desc, disabled, disabledReason}]}`; `label`/`desc` are empty and `disabled` false for gizmos that are not `Command`s. Headless, a colonist lists only the draft toggle (`Command_Toggle`, `Draft`/`Undraft`); gizmos the game adds from UI state or from a multi-selection are absent. A Command with no label (another faction's mechanoid has a `Command_VerbTarget` like that) reports `label` empty. Game code that throws while building the gizmos is an error naming the exception and its top frames |
| `gizmo_click` | id, index or label | presses a gizmo with a left-click `Event` (`Command.ProcessInput`; `Command_Action`/`Command_Toggle` read nothing from the event, so the stub event is enough). `label` is exact, else a unique case-insensitive substring. A disabled gizmo is an error carrying its reason. Returns `{clicked, type, label, floatMenu}`; `floatMenu` (option labels) is present only when the click opened a `FloatMenu`. **There is no `gizmo_option`**: pick the option with `choose_option` (it already drives the topmost `FloatMenu`), and look at `windows` for the open menu |
| `work_priority` | pawnId, workType (`WorkTypeDef`), priority (0-4) | `Pawn_WorkSettings.SetPriority`; 0 disables. A priority other than 0 or 3 turns manual priorities on (`PlaySettings.useWorkPriorities`, which otherwise makes every enabled type read as 3) and says so. Returns `{pawnId, workType, priority, useWorkPriorities, enabledManualPriorities}` where `priority` is read back with `GetPriority`. A work type disabled for the pawn is an error |
| `bench_recipes` | id or defName | `ThingDef.AllRecipes` of the bench (its `recipes` plus every recipe listing it in `recipeUsers`). Returns `{def, count, recipes:[defNames, sorted]}` |
| `add_bill` | id, recipe, count (1) | adds a production bill (`recipe.MakeNewBill()`, `repeatCount = count`) to a bench; the recipe must be one of the bench's. Returns the same as `bills` |
| `bills` | id | the bench's bills: `{bills:[{recipe, repeatCount, working}]}`; `working` is true when some pawn's current job is that bill |
| `trader_stock` | traderKind (`TraderKindDef`), seed | the stock a new trader of that kind would generate, using the game's own `ThingSetMakerDefOf.TraderStock` maker (no faction, home map tile); the things it makes are destroyed again. With `seed` the random state is pushed (`Rand.PushState`) so equal seeds give equal lists. Returns `{count, generatedStacks, leaked, things:[{def, count}]}`, stacks of one def summed, sorted by def; `count` is the number of entries, `generatedStacks` the number of things the maker produced and `leaked` how many of them were still not destroyed afterwards (0 unless a destroy threw; each item is destroyed in its own try, and a pawn the world-pawn tracker still lists is removed and discarded). **Side effects that remain**: an unseeded call advances the game's main random stream, every call consumes thing ids (`ThingIDMaker`), (pawn generation can also create relatives as world pawns; those that did not exist before the call are removed and discarded, counted as `relativesDiscarded`; a world pawn the generation took out and did not return is passed back, counted as `worldPawnsRestored`, seen on some seeds); a seeded call restores the random state but not the id counter |
| `trader_will_trade` | traderKind, defName | `TraderKindDef.WillTrade(def)`. Returns `{willTrade}` |
| `find_types` | prefix, limit (1000) | loaded types (all assemblies) whose namespace equals `prefix` or starts with `prefix.`, sorted full names: `{count, truncated, types}`; `count` is the total, `types` holds at most `limit` |
| `power` | id, on | force a `CompPowerTrader` on/off |
| `screenshot` | path | `ScreenCapture.CaptureScreenshot`; windowed only, refused headless |
| `quit` | exitCode | responds first, then 400 ms later `SteamManager.ShutdownSteam()` + `Application.Quit(exitCode)`; the host's quit handler passes `UnityRuntime.App.ExitCode` to the process exit |
| `turret_ammo` | id, ammoDef, count | `CompAmmoUser.ResetAmmoCount(AmmoDef)` on the ammo comp of a CE or AMC Standalone turret or autoloader (type by simple name, `CombatExtended.` first, then `AbsolutelyMoreCannons.Standalone.`); validates ammoDef against `CurAmmoSet.ammoTypes`. `count`: then sets the comp's `CurMagCount` to that many rounds, clamped to `0..MagSize` (0 empties it). Members a backend lacks are omitted from the response; a missing `ResetAmmoCount` (or `CurMagCount`/`MagSize` with `count`) is an error naming it; a thing without an ammo comp gives `<def> has no ammo comp (not a CE or AMC Standalone turret)`. Response: a turret's turret block (`ammo`, fire modes, ...), else `{id, def, ammo, autoloader}` |
| `turret_select_ammo` | id, ammoDef | sets the ammo comp's `SelectedAmmo` only (no refill, no unload; CE's setter also sets the current ammo of a comp without a magazine). Refused when ammoDef is not in the comp's current `CurAmmoSet` (the error lists the set's ammo) or the comp has no settable `SelectedAmmo`. Same response as `turret_ammo` |
| `autoloader_set` | id, replace, ammoSet | for a CE or AMC Standalone `Building_AutoloaderCE`: `replace` sets `shouldReplaceAmmo`; `ammoSet` sets the ammo comp's `SelectedAmmoSet` field only (no unload, selected ammo unchanged: follow with `turret_ammo`/`turret_select_ammo`), refused when not in the comp's `UsableAmmoSets` (when it has that member; the error lists them). Everything is checked before anything is set; a member the backend lacks is `ok:false` naming it. Response `{id, def, ammo, autoloader}` |
| `man_turret` | id, pawnId, timeoutTicks (600) | gives a pawn (default: a new Colonist of the turret's faction, 3 cells south) the `ManTurret` job and steps the game until `CompMannable.MannedNow`; returns `{turretId, pawnId, manned, curJob, canSetForcedTarget, ticksWaited}`. Errors: no `CompMannable`, job not accepted, timeout. A mortar must be loaded (or have a shell to haul) or the job ends at once |
| `turret_fire_mode` | id, mode, aimMode | CE `CompFireModes.CurrentFireMode/CurrentAimMode` setters; bad names list the valid values |
| `turret_order_attack` | id, targetId or x/z, clear | `Building_Turret.OrderAttack(LocalTargetInfo)`. Errors instead of silently doing nothing when the turret cannot hold a forced target (`CanSetForcedTarget` false: no `CompMannable`, i.e. every unmanned/auto turret, or not player-controlled) or when the game rejects the target (beyond range, below min range, outside a `CompFireArc`) |
| `turret_fcs` | id, defName (AMC_FCS_Basic), replace | AMC: adds an FCS item into `CompTurretFCS.GetDirectlyHeldThings()` exactly as `JobDriver_LoadTurretFCS` does |
| `turret_mode_swap` | id | AMC `CompTurretModeSwap.TrySwapMode()` via reflection; returns the replacement turret at the cell |
| `telemetry_start` | runId, note | opens `<savedata>/telemetry/<runId>.db`; `runs.meta` ends `\|ceProbe=<bool>\|probe=<value>` (`ce`, `vanilla` or `none`) and the result carries `probe`, `probeLog` |
| `telemetry_stop` | | flushes, writes `runs.stopped_tick`, checkpoints WAL, closes |
| `telemetry_status` | | counters, pending, dropped |
| `track_summary` | projId | launch/impact/destroy cells and positions (launch also `targetId`, the event's `target_id`), hit thing, max height, flight ticks, speed start/end/decay, miss distance from `intendedTarget` cell centre |
| `turret_timeline` | id, limit, sinceTick | edge-triggered state rows merged with the turret's events |
| `samples` | projId, every, fields, limit (max 5000) | decimated by `flight_ticks % every` |
| `events` | since (seq), type, id, limit | rows `{seq, tick, type, id, other_id, x, y, z, f1, f2, tx, tz, detail, target_id}` |
| `telemetry_sql` | sql (one SELECT/WITH statement), limit | read-only query on the open db (reader connection has `PRAGMA query_only=ON`); the runner's `sql` reads the file directly with `node:sqlite` |

## Telemetry design (§7)

Two channels. **Events** (sparse): `launch`, `impact`, `destroy`, `burst_begin`, `burst_complete`, `target_change`, `reload`, `mode_swap`, `fleck`, `note`. **Samples** (dense): one `ProjSample` struct per projectile per tick (tick, id, x, y, z, height, speed, shotAngle, shotRotation, flightTicks, ticksToImpact) and one `TurretSample` per turret, edge-triggered only (rotation delta > 0.01°, target change, warmup/cooldown 0-crossings, magazine change, reloading flag).

Capture is allocation-free on the hot path: Harmony postfixes read fields through cached `AccessTools.FieldRef` and compiled expression-tree getters, build a struct and `TryPush` it into a preallocated single-producer/single-consumer ring (`1<<17` projectile samples, `1<<15` turret samples, `1<<14` events; overflow increments `Dropped`, never blocks). A background thread drains the rings every 200 ms (or on `Flush`) into SQLite inside one transaction with prepared statements. WAL mode lets the in-game read connection and the runner's `node:sqlite` read the file while the writer appends. Nothing per-tick goes through `Verse.Log`.

Schema (`<savedata>/telemetry/<runId>.db`):

```sql
runs(run_id, started_tick, started_at, stopped_tick, stopped_at, meta, dropped_proj, dropped_turret, dropped_events)
events(seq, run_id, tick, type, id, other_id, x, y, z, f1, f2, tx, tz, detail, target_id)  -- target_id: launch only, NULL otherwise
proj_samples(run_id, tick, id, x, y, z, height, speed, shot_angle, shot_rotation, flight_ticks, ticks_to_impact)
turret_samples(run_id, tick, id, rotation, target_id, target_x, target_z, warmup, cooldown, mag, flags)  -- flags 1 warming, 2 cooling, 4 target, 8 reloading
```

Event payloads: `launch` id=projectile, other_id=launcher, xyz=origin, f1=shotAngle, f2=shotRotation, tx/tz=intended target cell, **target_id=the intended target's thing id (0 when the target is a cell, -1 when there is none)**, detail=`def|speed=|launcher=|target=`; `fleck` id=-1, other_id=-1, xyz=the spawn position asked for (y before `FleckManager` sets the altitude), f1=scale, detail=the fleck def name, at most 5000 per run (reaching the cap writes one `note`, "fleck cap reached"); `impact` other_id=hit thing (-1 ground), f1=speed, f2=flightTicks, detail=`def|pawn|up/downed/dead` or `ground`; `destroy` f1=flightTicks; `burst_begin` id=turret, other_id=target, f1=burstShotCount, f2=top rotation, tx/tz target cell; `burst_complete` f1=cooldown ticks set, f2=mag; `target_change` other_id=new target (0=cell, -1=none); `reload` id=turret holding the gun (else the thing holding the ammo comp, e.g. an autoloader), other_id=the comp's parent (gun), xz=that holder's position, f1=mag after, detail=`ammoDef|gun=parentDef`; `mode_swap` id=old turret, other_id=new turret. `target_id` is NULL on every event but `launch`. A db file an older harness wrote under the same run id gets the column added when it is reopened.

Two probes fill these tables, never both: the **CE probe** when Combat Extended is loaded, otherwise the **vanilla probe** (AMC's Standalone kernel and plain vanilla turrets/projectiles). The harness constructor decides (CE's assembly is loaded before it); `status.probe` says which. Both run the same hook bodies (`ProbeHooks`), so detail formats and the turret edge-trigger are identical; they differ only in the patched methods and the field readers. Hooks return at once unless a run is open, and a hook error becomes a `note` event instead of an exception in the game (tick hooks note only their first error per run).

CE probe hooks (all resolved by name, missing CE = probe disabled, harness still loads): `ProjectileCE.Launch(Thing, Vector2, Thing)` (the terminal overload the 8-argument `Launch` calls), `ProjectileCE.Tick()`, `ProjectileCE.Impact(Thing hitThing)`, `ThingWithComps.Destroy(DestroyMode)` prefix filtered to `ProjectileCE` instances, `Building_TurretGunCE.Tick()/BeginBurst()/BurstComplete()`, `CompAmmoUser.LoadAmmo(Thing, bool)`, vanilla `FleckManager.CreateFleck(FleckCreationData)` (the map's one entry point for flecks, so every fleck is seen whoever throws it: vanilla, CE, AMC; `fleck` events), and AMC `CompTurretModeSwap.TrySwapMode()` prefix/postfix. The AMC hook is resolved late, when loading has finished (and again on `telemetry_start`): AMC's code is loaded by AMC's own loader mod class, which the game may construct after the harness's. It is installed with either probe.

Vanilla probe hooks: `Projectile.Launch(Thing, Vector3, LocalTargetInfo, LocalTargetInfo, ProjectileHitFlags, bool, Thing, ThingDef)` (the virtual overload the 6-argument `Launch` calls), `Projectile.Tick()`, `Projectile.Impact(Thing, bool)`, `ThingWithComps.Destroy(DestroyMode)` prefix filtered to `Projectile`, `Building_TurretGun.Tick()/BeginBurst()/BurstComplete()`, `FleckManager.CreateFleck(FleckCreationData)` (the same hook as the CE probe's). Differences from CE values: `Projectile.Tick` runs every tick but movement happens in `TickInterval`, which runs every `UpdateRateTicks` (1 on screen, 15 off screen, so headless), so x/z of consecutive samples change in steps; xyz = `ExactPosition` and y/height = the projectile's draw altitude; speed = `def.projectile.speed`; shotAngle 0; shotRotation = flat heading origin->destination in degrees (0 = +z, clockwise); flightTicks = `ceil(StartingTicksToImpact) - ticksToImpact`; ticksToImpact = `ticksToImpact`. `Bullet.Impact` calls the base before applying damage, so `impact` pawn states are pre-damage. Turret `mag` comes from the `turret_ammo` resolver (-1 without an ammo comp) and the reloading flag from an `isReloading` member when the turret type has one. `reload` events: a postfix on the backend `CompAmmoUser.LoadAmmo(Thing, bool)` (the AMC Standalone kernel's; it returns bool, and only a call that returned true, one that loaded rounds, is recorded; `runner/tests/standalone_reload_events.mjs`), resolved by name late like the AMC hook (when loading has finished, and again on each `telemetry_start` until it is patched), with the CE probe's hook body and fields; until the type and method exist `probeLog` ends `reload hook waiting: <reason>`, once patched `<type>.LoadAmmo patched (reload events, when it returns true)` (`(reload events)` for a LoadAmmo that returns nothing). The CE probe records every call of CE's `LoadAmmo` (it returns nothing).

### Headless CE: the bounds shim

Without a GPU, CE's `BoundsInjector.CollectTextures` fails for every pawn/plant texture (`Combat Extended :: AsyncGPUReadback failed for <tex>`, 425-546 errors at boot) and every later `BoundsInjector.BoundMap(graphic, type)` throws `BoundMap(,)`. That exception escapes `Verb_LaunchProjectileCE.CanHitTargetFrom` inside `Building_TurretGunCE.Tick`, so CE turrets never acquire a target headless (observed: `Exception ticking Turret_U20mmFlak38_Base ... BoundMap(,)`, zero bursts in 600 ticks). `CeHeadlessShim` installs a Harmony finalizer on `BoundMap` that swallows the exception and returns `(0.75, 0.75)` (the method returns the trimmed sprite's width/height fraction, later scaled by `drawSize` / `visualSizeRange`). It is active only with `-Headless` (or `-CEBoundsShim`; disable with `-NoCEBoundsShim`; `-CEBoundsFallback=0.6` changes the value) and `status.ceBoundsShim.shimmedCalls` counts its use. Consequence: headless CE collision heights for pawns/plants are approximate; use a windowed run for height-sensitive ballistics checks. **[UNVERIFIED]** how far the 0.75 default is from real per-texture bounds.

## Headless long events: the autosave stall

`RimWorld.Autosaver.AutosaverTick` queues `DoAutosave` every `Prefs.AutosaveIntervalDays * 60000` ticks as a **synchronous** long event with text (`"Autosaving"`, `doAsynchronously: false`). `LongEventHandler.UpdateCurrentSynchronousEvent` returns early while `QueuedLongEvent.ShouldWaitUntilDisplayed` (`!alreadyDisplayed && UseStandardWindow && eventText != ""`) is true, and the only code that sets `alreadyDisplayed` is `DrawLongEventWindowContents` on an `OnGUI` repaint event. Headless there is no repaint, so the event stayed current forever: `status.anyLongEvent=true` / `longEventText="Autosaving"`, `LongEventHandler.ForcePause` kept the game paused, and `tick`/`save_game` were refused from tick 60000 on (observed: stuck at 60327, no save written). `save_game` + `load_save` only appeared to help because loading replaces the stuck event.

`HeadlessLongEvents` (active only with `-Headless`) is a Harmony prefix on `LongEventHandler.LongEventsUpdate` that sets `alreadyDisplayed=true` on the current event when `ShouldWaitUntilDisplayed` is true, i.e. what the missing repaint would have done; the event runs in that same update. It covers every synchronous standard-window long event, not just autosave, and autosaves are really written (`<savedata>/Saves/Autosave-N.rws`). `status.headlessLongEvents.released` counts released events, `last` is the last one's text key. Windowed runs are untouched.

## Verification record (2026-11-21, headless autosave stall)

Game 1.7.5013 rev802, headless, `ludeon.rimworld, brrainz.harmony, rimtestharness.harness`.

- Before the fix (session `runner/runs/autosave-repro`): `tick n=60000` from tick 327 -> 60327, then `status` `anyLongEvent=true, longEventText=Autosaving, paused=true`, `tick` refused with `a long event is running`; still stuck seconds later; no `Saves/` folder.
- After the fix (`runner/runs/autosave-fix2`): `tick n=20000` x7, 123 -> 140123 (1.1-8.8 s per chunk); after every chunk `anyLongEvent=false`, 0 errors; `headlessLongEvents.released` 0 at boot, 1 after tick 60000, 2 after 120000, `last=Autosaving`; `Autosave-1.rws` / `Autosave-2.rws` written (~14 MB). Then `save_game manual` (0 new errors), `load_save Autosave-2` -> Playing at tick 120214, `tick 5000`, 0 errors; `quit 0` -> exit code 0. The single warning in every run is the engine's `UnityStubs Graphics.DrawTexture` stub notice logged before the harness loads.

## Verification record (2026-11-20, game 1.7.5013 rev802)

Headless, `ludeon.rimworld, brrainz.harmony, ceteam.combatextended, faryzal2020.amcce_copy, rimtestharness.harness` (sessions `runner/runs/verify2..4`). Every harness command and runner subcommand was run, including the previously unverified ones:

- `save_game` -> `load_save` round trip (5.4 MB save; tick, turrets, blueprints restored; 0 new errors; repeated twice). `main_menu` -> Entry; `new_quicktest_game` from the menu and from a running game (x3), ~5 s each.
- `place_blueprint` (Wall with/without stuff, turret with rot=east, occupied cell refused). `turret_fire_mode` (BurstFire/Snapshot/SuppressFire, back to AutoFire). `turret_order_attack` on a manned `Turret_20mmFlak38_Base`: cell target produced `burst_begin target=cell` events; targetId, clear. `turret_mode_swap` on `Turret_U127mmMark16_Base` both directions plus the `mode_swap` telemetry event. `events since` paging, `samples every=3 fields=`, `telemetry_sql`, `turret_timeline`, `telemetry_stop`, `quit 4` -> exit code 4, `stop`.
- `debug_action 'Actions\Execute raid with faction...'` -> `choose_option label=Barracuda` -> `choose_option label="200 points"`: 3 Barracuda raiders arrived after ticking.

Bugs found and fixed in this pass:

- `debug_action` reported success for actions that only open a menu; headless the menu stayed open invisibly and its `forcePause` froze the game at Normal speed. Now reported as `openedWindows`, visible in `status`, closable with `windows`, drivable with `choose_option`.
- `turret_order_attack` reported a forced target that the turret dropped on its next tick (unmanned turrets) or that `OrderAttack` had silently rejected (out of range / below min range / fire arc). Now errors with the reason.
- `telemetry_sql` "SELECT only" check could be bypassed with a second statement (`SELECT 1; CREATE TABLE ...` wrote to the db). Reader is now `query_only` and multi-statement SQL is refused.
- `new_quicktest_game` from a running game logged `CameraDriver Awake threw: NullReferenceException` on every call (`load_save` did not). Fixed by setting `ProgramState=Entry` in the pre-load step.
- `place_blueprint` with an unknown or disallowed stuff silently placed a stuffless blueprint; `spawn_thing` silently ignored stuff on non-stuff defs and clamped counts. Both now validate / report.
- Thing labels in results carried rich-text tags (`Black<color=#999999FF>, Brave</color>`); stripped.
- `turret_fire_mode` with a bad enum name returned a raw `ArgumentException`; now lists the valid values.

Still not verified: the windowed path after these changes, NuGet fallback build, Windows/Linux.

## Verification record (2026-10-16)

Everything below was executed on this machine through `runner.js`; outputs are in `runner/runs/*/` (session.json, exit.json, runner-stdout.log, telemetry/*.db).

Verified:

- `dotnet build -c Release` of the net10.0 project succeeds; `RimTestHarness.dll` loads in 1.7.4980, the Mod constructor runs, Harmony patches apply (Root.Update pump, log capture, CE probe when CE is active).
- Headless boot with `ludeon.rimworld, brrainz.harmony, rimtestharness.harness` (`-Headless -quicktest`): harness.port written, `status` reaches `Playing` in 49-54 s cold / 24 s warm; the only error is the known harmless `Resolution too small (0x0)`; `TicksGame` advances at Normal speed headless.
- `tick 300`: startTick 1684 -> ticksGame 1984 in 28 ms with the game paused (1 frame); `tick 240` and 3x`tick 60/120/120` likewise exact.
- `list_debug_actions` depth 2 returned 774 nodes (539 directly invokable); `debug_action path=Actions\Destroy non-colonists` ran: pawns on map 49 -> 3 (only Colonists left).
- `spawn_pawn Colonist` at a `find_cell` standable cell, `draft`, `order_job Goto` to a reachable cell 13 cells away: `accepted=true, reachable=true, curJob=Goto`; position after +60/+180/+300 ticks: (128,124), (135,123), (138,125) = goal; job then `Wait_Combat`.
- `quit 7` -> process exit code 7 (also 0, 3, 5 in later runs) via `exit.json`; no RimWorld process left afterwards.
- CE + AMC (`ceteam.combatextended, faryzal2020.amcce_copy`) load headless and reach Playing; all 546 boot errors are CE `AsyncGPUReadback failed` / `CropVertical` / `BoundMap` texture errors from the missing GPU; AMC and the harness logged none. **Windowed** (`-WindowSize=1280x720`) the same mod list boots with **0 errors, 0 warnings**.
- Scenario (headless with shim, and windowed without shim, both): `set_debug unlimitedPower`, `spawn_thing Turret_U20mmFlak38_Base` (powerOn true via forced `CompPowerTrader.PowerOn`), `turret_fcs AMC_FCS_Basic` (turret inspect goes from `INOPERABLE: Missing Fire Control System` to `FCS Loaded`), `turret_ammo` (mag 0 -> 160 of `Ammo_20x138mm_AP`), `spawn_pawn Pirate faction=hostile` 22 cells east, `telemetry_start`, `tick 300` x2 (88-154 ms per 300 ticks). Result in both runs: turret acquired the pawn, `burst_begin` x4, `burst_complete` x2, 6 projectiles launched, magazine 160 -> 154, `target_change` x12 as the pawn walked; headless db: 118 proj_samples / 20 turret_samples / 35 events, 5 impacts (3 on the pawn, 2 on sandstone), 0 dropped; windowed db: 158 / 20 / 32, 3 impacts (all on the pawn), 0 dropped. `track_summary 36395`: launch (124,127) at height 0.70, impact tick +8 at (145.52,126.5) on `Human|pawn|up`, maxHeight 0.695, speed 165 -> 165, missDistance 3.98 from intended cell (149,126). `turret_timeline` shows warmup 165 -> 0, bursts, cooldown 59 -> 0 transitions only. `samples every=2/4` decimation works. `sql` through `node:sqlite` on both files (runs, per-projectile aggregates, impacts).
- `screenshot` windowed wrote a 2880x1800 PNG of the map; headless it is refused with a clear error.
- SQLite inside the game on CoreCLR: `Native/libe_sqlite3.arm64.dylib` loaded via `NativeLibrary.Load`, `SQLite3Provider_dynamic_cdecl` registered, Microsoft.Data.Sqlite 8.0.31 (netstandard2.0) works; WAL + concurrent in-game reads + external `node:sqlite` reads work.
- Headless `Root.Update` runs ~300k frames/s (busy loop), so the pump latency is negligible; `tick` jobs honour the per-frame budget.

Not verified / open:

- ~~`load_save`, `new_quicktest_game`, `main_menu`, `place_blueprint`, `turret_fire_mode`, `turret_order_attack`, `turret_mode_swap`, `events since` paging, `telemetry_sql` not exercised~~: verified 2026-11-20 (record above).
- ~~**[UNVERIFIED]** `reload` events~~: CE probe verified 2026-12-04 (`runner/tests/ammo_commands.mjs`: a colonist reloads an emptied turret, `f1` = the magazine after). The vanilla probe's `reload` hook on the AMC Standalone kernel: verified 2026-12-05 (`runner/tests/standalone_reload_events.mjs`: an event for a load that took rounds, none for a load that returned false). `mode_swap` events: verified 2026-11-20.
- `damage_thing`, `ignite_thing`, `pawn_hold`, `pawn_down`, `launch_projectile`, launch `target_id` and `fleck` events: verified 2026-12-05 in both AMC backends (`runner/tests/action_commands.mjs`). `set_roof` and `set_guest_status`: verified 2026-12-05 in both AMC backends (the same test: a thick roof on 9 cells and off again, a hostile made the player's prisoner and freed). `pawn_hold` was also probed on raiders of a pirate raid (`AssaultColony` duty, Standalone and CE): every held raider stayed on its cell on its Wait job for 2500 ticks while a turret shot at them, no errors. In a first attempt two sleeping hostiles already on the quicktest map (duty `SleepForever`) were held (Wait job, on their cells) but never shot at; why (fog, line of sight, range) was not investigated: the hold does not make a pawn visible or reachable.
- **[UNVERIFIED]** the NuGet fallback references (Krafs 1.7.4979-alpha, Lib.Harmony 2.3.3) compile the project when the game/workshop paths are absent; only the direct-reference path was built.
- **[UNVERIFIED]** behaviour with Steam not running; all runs had the Steam client open.
- **[UNVERIFIED]** CE's `burst_begin` fires twice per visible burst (e.g. ticks 3213 and 3295 before shots at 3295-3315): recorded as-is, cause not investigated (CE calls `BeginBurst` when `burstWarmupTicksLeft` reaches 0 and `TryStartShootSomething(canBeginBurstImmediately)` may call it again).
- **[UNVERIFIED]** three recorded 20mm AP impacts on the pirate left `health = 1.00` and the pawn standing (`RunForCover`); whether that is CE armour/overpenetration, a `DebugSettings` interaction, or something in the AMC projectile is for the mod author to investigate with this data.
- Headless `ScreenCapture`, synthetic input (`InputSystem.Queue*`), `-NoWindow`, the script-file runner (§3 C) and the MCP wrapper (§3 G) are out of this MVP's scope.
- Windows/Linux native SQLite libraries are bundled but untested here.

## Evidence (decompiled with ilspycmd, paths relative to the decompile roots)

Assembly-CSharp: `Verse/Root.cs:114` Update; `Verse/Root_Play.cs:60-85` Update/Start/SetupForQuickTestPlay; `Verse/Root_Entry.cs:33`; `Verse/TickManager.cs:361` DoSingleTick, `:241` Pause, `:191` CurTimeSpeed; `LudeonTK/Dialog_Debug.cs:292` GetNode, `:169` TrySetupNodeGraph; `LudeonTK/DebugActionNode.cs` (label, actionType, action, pawnAction, children, Path, TrySetupChildren); `Verse/Log.cs:49,91,224` Messages / logMessageReceivedThreaded subscription / Notify_LogMessageReceived, `LogMessageQueue.maxMessages=1000`, `StopLoggingAtMessageCount=10000`; `Verse/GenCommandLine.cs:9,22`; `Verse/GenFilePaths.cs:93,178,200` SaveDataFolderPath/ConfigFolderPath/ModsConfigFilePath; `Verse/ModsConfig.cs:88-135` (ModsConfigData, version reset rule); `Verse/ModAssemblyHandler.cs:29` Assembly.LoadFrom; `Verse/LoadedModManager.cs:64` CreateModClasses after assemblies load; `Verse/GameDataSaveLoader.cs:153`; `Verse/GenScene.cs:16`; `Verse/PawnGenerator.cs:121`; `Verse/GenSpawn.cs:86`; `Verse/ThingMaker.cs:8`; `Verse/JobMaker.cs:23`; `Verse.AI/Pawn_JobTracker.cs:889` TryTakeOrderedJob; `RimWorld/Pawn_DraftController.cs:19`; `RimWorld/GenConstruct.cs:157,359`; `Verse/Thing.cs:1744` SetFactionDirect; `RimWorld/CompPowerTrader.cs:74` PowerOn setter, `RimWorld/PowerNet.cs:183,240` unlimitedPower only inside a net; `RimWorld/Building_Turret.cs` (CurrentTarget, ForcedTarget, OrderAttack, AttackVerb); `RimWorld/TurretTop.cs:28` CurRotation; `RimWorld/VersionControl.cs:27`.
UnityStubs: `UnityEngine/Application.cs:18,140,279` LogCallback / logMessageReceivedThreaded / Quit(int) -> `UnityRuntime.Current.App.ExitCode`; `UnityEngine/ScreenCapture.cs:24`. Host `RimWorldWaylith/Bootstrap.cs:107` `app.Quit(_unityRuntime.App.ExitCode)`.
CombatExtended: `Building_TurretGunCE.cs:20` (`: Building_Turret`), `:28,30,32,38,62` fields, `:139` Gun, `:185,197` CompAmmo/CompFireModes, `:335` OrderAttack, `:398` Tick, `:633` BeginBurst, `:674` BurstComplete; `ProjectileCE.cs:18` (`: ThingWithComps`), `:66-122` fields, `:207` ticksToImpact, `:231` Height, `:240` ExactPosition, `:856,883` Launch, `:1772` Tick, `:2031` Impact; `ProjectileCE_Explosive.cs:62` base.Impact; `CompAmmoUser.cs:85,151,249,403,798,885`; `CompFireModes.cs:79,91`; `FireMode.cs`; `AmmoSetDef.cs:11`, `AmmoLink.cs:9`; `BoundsInjector.cs:26-50,73,371,446`.
AMC source: `CompTurretModeSwap.cs:90` TrySwapMode; `CompTurretFCS.cs:20,35` LoadedFCSItem/GetDirectlyHeldThings; `JobDriver_LoadTurretFCS.cs:67`.
RimSearcher_DataMod (decompiled): `NativeLibrary.cs` (dlopen + `SQLite3Provider_dynamic_cdecl.Setup("e_sqlite3", resolver)` + `raw.SetProvider`).

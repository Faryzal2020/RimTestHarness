# Performance-test pitfalls found while profiling AMC gatling turrets

## 2026-12-10 — `clear_area` over an ancient-danger room invalidated a run

Repro (windowed 1.7.5033, CE + AMC, `-quicktest` map, 8 gatling turrets):

- The arena was flattened with
  `clear_area { x:82, z:82, w:90, h:70, terrain:Concrete, keepPawns:true }`.
- That rectangle covered the quicktest map's **ancient room** (cryptosleep caskets).
  Destroying its walls/roofs **released the mechanoid inside**, which became a hostile
  target for every turret.
- Two turrets stood on the same firing line (one at x=95, one at x=107, target to the east).
  The front turret shot the rear turret's bullets into the front turret (or the front turret
  itself was in the line of fire); one turret was **destroyed in the first second**.
- The `enableDamage=false` debug flag did not save it: the turret left rubble/slag/steel and
  components behind, i.e. it went through a `DestroyMode.KillFinalize` path (ammo cook-off /
  destruction), which is a `Destroy()` call, not damage. The run's shot counts then included
  the destroyed turret's remaining magazine, making the first A/B numbers look ~1.7× too high.

### Suggested RimTestHarness improvements

1. **`clear_area` should report (and optionally avoid) ancient danger.**
   - Return `revealedPawns` (pawns spawned/awakened by destroying containers such as
     `AncientCryptosleepCasket`, `AncientMechDropBeacon`, mech capsules) and
     `ancientDangerTouched`.
   - Add `allowAncientDanger` (default **false** for perf runs): either leave the room sealed,
     or destroy the containers' contents with the container, rather than releasing hostiles.
2. **A safe turret-range helper.** A `perf_arena`/`place_turrets` command (or a
   `clear_area` variant) that places N turrets in an arc/fan with non-overlapping firing
   lanes, and refuses/warns when another turret (or a colonist) lies within the firing
   cone/line to the intended target area.
3. **Friendly-fire validation data.** Extend the turret block of `query_things` (or add a
   `line_of_fire` command) with `turretIdsInLineOfFire` for the current target(s), so a
   scenario can assert "no turret is in another turret's line" before measuring.
4. **Document that `set_debug enableDamage=false` is not invulnerability.** It stops
   `TakeDamage` but not explicit `Destroy()` (ammo cook-off, mode swap, deconstruct,
   building collapse). Suggest a test-only `invulnerable` flag or use a layout/`godMode`
   check instead; always verify the turret count after a variant.
5. **Report cleared-cell contents before destroying.** A dry-run / `reportOnly` mode on
   `clear_area` listing named structures (ancient danger, caskets, mech capsules) and
   hostile pawns would have caught this before the run.

The AMC-side layout rule that came out of this: put all test turrets in **one line at the
same x** (all barrels pointing east at the target field), never in two columns, so no turret
is ever downrange of another.

## 2026-12-10 — world targeters (drop-pod raid) cannot be confirmed by the harness

`Actions\Drop pod raid at location...` is a `DebugAction` (not ToolMap), so `debug_action`
runs it, but it opens a faction → points → radius menu and then
`Find.Targeter.BeginTargeting(TargetingParameters.ForDropPodsDestination(), target => {
parms.spawnCenter = target.Cell; DoRaid(parms); })`. There is **no harness command to choose
a world cell**; the targeter waits for an `EventType.mouseDown`/button 0 in `TargeterOnGUI`.
What we had to do:

- choose the three menu options with `choose_option`,
- compute the cell's screen pixel from `Find.CameraDriver.rootPos`, `RootSize` and
  `UI.screenWidth/Height` (`CellSizePixels = screenHeight / (RootSize * 2)`),
- `SetForegroundWindow` + `SetCursorPos` + `mouse_event` (absolute `SendInput` also works)
  on the game window,
- then let the game **run unpaused** for several hundred ticks so the pods fall and the pawns spawn.

Two traps:
1. If the cell under the cursor fails `DropCellFinder.IsGoodDropSpot` (including any
   projectile passing through it, an item/corpse, fog, non-standable terrain), the left
   click **stops** the targeter instead of confirming, and no raid appears. Emptying the
   turret magazines and ticking ~90 to clear in-flight bullets is required when the drop
   point is in the firing lane.
2. The click confirms while paused, but the pods need unpaused ticks to land.

### Suggested RimTestHarness improvements

- Add `targeter_status` (`Find.Targeter.IsTargeting`, current target cell/validity) and
  `targeter_choose x z` (or `map_click x z`) that invokes the active targeter's action with
  the given `LocalTargetInfo`, without needing OS mouse input. This would make drop-pod /
  location-targeted debug actions scriptable and headless.
- Add a `targeter_choose`-friendly validity report mirroring
  `TargetingParameters.validator` so a test can assert the cell is a good drop spot before
  confirming.
- `clear_area` should be refused (or warn) while a targeter is active.


import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

// AMC Standalone backend (AMC without Combat Extended, launched with -AmcStandalone): the vanilla probe's `reload` hook on
// the kernel's bool-returning CompAmmoUser.LoadAmmo records a load that returned true and none for a load that returned
// false (a full magazine offered a stack of its own type takes no round). The loads run through AMC's dev-mode debug
// action "Load selected ammo from nearest stack" on the selected turret. Also: the pawn block's incapableOfViolence.
const TURRET = 'Turret_U20mmSPzMarder_Base';
const LOAD = 'Actions\\Load selected ammo from nearest stack';
const savedata = runDir('standalone_reload_events');
const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.AMC, MODS.HARNESS], savedata, quicktest: true, wait: 'playing', extra: '-AmcStandalone' });
const one = async (id) => (await call(port, 'query_things', { id })).things[0];
try {
  assert.equal((await call(port, 'status')).backend, 'Standalone');
  await call(port, 'dev_mode', { on: true });
  const cell = await call(port, 'find_cell', { clearRadius: 4 });
  const turret = await call(port, 'spawn_thing', { defName: TURRET, x: cell.x, z: cell.z, faction: 'player', power: true });
  const started = await call(port, 'telemetry_start', { runId: `standalone_reload_events_${Date.now()}` });
  assert.equal(started.probe, 'vanilla');
  const ammo = (await one(turret.id)).turret.ammo;
  const ammoDef = ammo.selectedAmmo;
  const reloads = async () => (await call(port, 'events', { type: 'reload', id: turret.id })).events;
  const loadFromNearest = async () => { await call(port, 'select', { id: turret.id }); await call(port, 'debug_action', { path: LOAD }); };

  // A load that takes rounds returns true: one event, f1 = the magazine after.
  await call(port, 'turret_ammo', { id: turret.id, ammoDef, count: 7 });
  const stack = await call(port, 'spawn_thing', { defName: ammoDef, x: cell.x + 3, z: cell.z, count: 5 });
  await loadFromNearest();
  assert.equal((await one(turret.id)).turret.ammo.magCount, 12, 'the load took the 5 rounds');
  let ev = await reloads();
  assert.equal(ev.length, 1, `one reload event after a load that took rounds: ${JSON.stringify(ev)}`);
  assert.equal(ev[0].f1, 12);

  // A full magazine of the same type takes nothing, so LoadAmmo returns false: no event, the stack is untouched.
  await call(port, 'turret_ammo', { id: turret.id, ammoDef, count: ammo.magSize });
  const spare = await call(port, 'spawn_thing', { defName: ammoDef, x: cell.x + 3, z: cell.z, count: 5 });
  await loadFromNearest();
  assert.equal((await one(turret.id)).turret.ammo.magCount, ammo.magSize);
  assert.equal((await one(spare.id)).stackCount, 5, 'the load of a full magazine took no round');
  ev = await reloads();
  assert.equal(ev.length, 1, `no reload event for a load that returned false: ${JSON.stringify(ev)}`);
  assert.match((await call(port, 'status')).probeLog, /LoadAmmo patched \(reload events, when it returns true\)/);
  const notes = (await call(port, 'events', { type: 'note' })).events;
  assert.deepEqual(notes.map((e) => e.detail), [], 'no hook errors');
  await call(port, 'telemetry_stop');

  // The pawn block says whether a pawn is incapable of violence; when one is generated, a work type tagged Violent
  // (Hunting) is disabled for it as well.
  let seen = { capable: 0, incapable: 0 };
  for (let i = 0; i < 15; i++) {
    const p = await call(port, 'spawn_pawn', { kindDef: 'Colonist', faction: 'player', x: cell.x - 3, z: cell.z });
    const flag = (await one(p.id)).pawn.incapableOfViolence;
    assert.equal(typeof flag, 'boolean', 'pawn.incapableOfViolence is a boolean');
    if (flag) {
      seen.incapable++;
      const r = await fetch(`http://127.0.0.1:${port}/work_priority`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ pawnId: p.id, workType: 'Hunting', priority: 3 }) }).then((x) => x.json());
      assert.equal(r.ok, false, 'Hunting (tagged Violent) is disabled for a pawn incapable of violence');
    } else seen.capable++;
    await call(port, 'destroy_thing', { id: p.id });
  }
  assert.ok(seen.capable >= 1, 'at least one generated colonist is capable of violence');
  console.log(`PASS standalone_reload_events (${TURRET} ${ammoDef}: event f1 12, none for a full magazine; stack ${stack.id}; colonists capable ${seen.capable}, incapable ${seen.incapable})`);
} finally { await quit(savedata); }

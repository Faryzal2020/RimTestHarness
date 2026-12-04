import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

async function raw(port, cmd, args) {
  const res = await fetch(`http://127.0.0.1:${port}/${cmd}`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(args) });
  return res.json();
}
async function spawnOnClearCell(port, defName) {
  const cell = await call(port, 'find_cell', { clearRadius: 4 });
  return call(port, 'spawn_thing', { defName, x: cell.x, z: cell.z, power: true });
}
const one = async (port, id) => (await call(port, 'query_things', { id })).things[0];

// Combat Extended backend: partial magazines, ammo selection, autoloader state and reload events.
const savedata = runDir('ammo_commands');
const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.CE, MODS.AMC, MODS.HARNESS], savedata, quicktest: true, wait: 'playing' });
try {
  assert.equal((await call(port, 'status')).backend, 'CE');
  const turret = await spawnOnClearCell(port, 'Turret_U20mmFlak38_Base');
  const loader = await spawnOnClearCell(port, 'AMC_Autoloader_Small');
  // The Flak 38's ammo set has a single ammo type, so ammo selection uses a turret whose set has two.
  const picker = await spawnOnClearCell(port, 'Turret_U20mmSPzMarder_Base');

  // Partial and empty magazines.
  assert.equal((await call(port, 'turret_ammo', { id: turret.id, count: 5 })).ammo.magCount, 5);
  assert.equal((await one(port, turret.id)).turret.ammo.magCount, 5);
  assert.equal((await call(port, 'turret_ammo', { id: turret.id, count: 0 })).ammo.magCount, 0);
  assert.equal((await one(port, turret.id)).turret.ammo.magCount, 0);

  // Selecting an ammo of another set is refused, naming the set's ammo.
  await call(port, 'turret_ammo', { id: picker.id, count: 3 });
  const before = (await one(port, picker.id)).turret.ammo;
  const bad = await raw(port, 'turret_select_ammo', { id: picker.id, ammoDef: 'Ammo_30x173mmNATO_AP' });
  assert.equal(bad.ok, false);
  const listed = bad.error.match(/is not in ammo set (\S+)\. Allowed: (.+)$/);
  assert.ok(listed, `error lists the set: ${bad.error}`);
  assert.equal(listed[1], before.ammoSet);
  const setAmmo = listed[2].split(', ');
  assert.ok(setAmmo.length >= 2, `the turret's set has at least two ammo types: ${setAmmo}`);
  assert.ok(setAmmo.includes(before.currentAmmo));

  // Selecting the second ammo of the set changes only SelectedAmmo.
  const second = setAmmo.find((n) => n !== before.currentAmmo);
  const sel = await call(port, 'turret_select_ammo', { id: picker.id, ammoDef: second });
  assert.equal(sel.ammo.selectedAmmo, second);
  assert.equal(sel.ammo.currentAmmo, before.currentAmmo, 'current ammo unchanged');
  assert.equal(sel.ammo.magCount, 3, 'no refill, no unload');
  const afterSel = (await one(port, picker.id)).turret.ammo;
  assert.equal(afterSel.selectedAmmo, second);
  assert.equal(afterSel.currentAmmo, before.currentAmmo);
  assert.equal(afterSel.magCount, 3);

  // The autoloader has an ammo block of its own comp and an autoloader block.
  const lq = await one(port, loader.id);
  assert.ok(lq.ammo, `autoloader ammo block: ${JSON.stringify(lq)}`);
  assert.equal(lq.ammo.magSize, 6000);
  assert.ok(lq.autoloader, 'autoloader block');
  for (const k of ['isReloading', 'targetTurretId', 'shouldReplaceAmmo', 'ticksToComplete']) assert.ok(k in lq.autoloader, `autoloader.${k}`);
  assert.ok(!('turret' in lq));
  assert.equal((await call(port, 'turret_ammo', { id: loader.id, count: 100 })).ammo.magCount, 100);
  assert.equal((await one(port, loader.id)).ammo.magCount, 100);
  const rep = await call(port, 'autoloader_set', { id: loader.id, replace: true });
  assert.equal(rep.autoloader.shouldReplaceAmmo, true);
  assert.equal((await one(port, loader.id)).autoloader.shouldReplaceAmmo, true);
  const notLoader = await raw(port, 'autoloader_set', { id: turret.id, replace: true });
  assert.equal(notLoader.ok, false);

  // A colonist reloads the empty turret from a stack of its selected ammo; the probe records it.
  // The autoloader goes first so it cannot feed the turret instead.
  await call(port, 'turret_ammo', { id: loader.id, count: 0 });
  const started = await call(port, 'telemetry_start', { runId: `ammo_commands_${Date.now()}` });
  assert.equal(started.probe, 'ce');
  const tq = await one(port, turret.id);
  const selected = tq.turret.ammo.selectedAmmo;
  const ammoCell = await call(port, 'find_cell', { x: tq.x + 3, z: tq.z + 3, radius: 6 });
  await call(port, 'spawn_thing', { defName: selected, x: ammoCell.x, z: ammoCell.z, count: 500 });
  const pawnCell = await call(port, 'find_cell', { x: tq.x - 3, z: tq.z - 3, radius: 6 });
  await call(port, 'spawn_pawn', { x: pawnCell.x, z: pawnCell.z });
  let reload = null;
  for (let ticked = 0; ticked < 6000 && !reload; ticked += 250) {
    await call(port, 'tick', { n: 250 });
    // The latest reload of the turret: its f1 is the magazine now (nothing fires, so nothing is spent after it).
    reload = (await call(port, 'events', { type: 'reload', id: turret.id })).events.at(-1) ?? null;
  }
  assert.ok(reload, 'a reload event for the turret within 6000 ticks');
  const loaded = (await one(port, turret.id)).turret.ammo;
  assert.equal(reload.f1, loaded.magCount, 'f1 is the magazine after the reload');
  assert.equal(reload.detail, `${selected}|gun=${tq.turret.gun}`);
  const notes = (await call(port, 'events', { type: 'note' })).events;
  assert.deepEqual(notes.map((e) => e.detail), [], 'no hook errors');
  await call(port, 'telemetry_stop');
  console.log(`PASS ammo_commands (set ${before.ammoSet}: ${setAmmo.join(', ')}; selected ${second}; reload tick ${reload.tick} f1 ${reload.f1} ${reload.detail})`);
} finally { await quit(savedata); }

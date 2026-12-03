import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';
const savedata = runDir('reload_playdata');
const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.HARNESS], savedata });
try {
  const before = await call(port, 'status');
  assert.equal(before.programState, 'Entry');
  const miBefore = await call(port, 'mod_info', { mod: 'rimtestharness' });
  assert.ok(miBefore.mods[0].modClasses.includes('RimTestHarness.HarnessMod'));
  const defsBefore = (await call(port, 'defs', { type: 'ThingDef', mod: 'ludeon.rimworld', limit: 100000 })).count;

  const r = await call(port, 'reload_playdata');
  assert.equal(r.reloaded, true);
  assert.equal(typeof r.elapsedMs, 'number');

  const after = await call(port, 'status');
  assert.equal(after.programState, 'Entry');
  assert.equal(after.playDataLoaded, true);
  assert.equal(after.anyLongEvent, false);
  assert.equal(after.errors, before.errors, 'no new errors during the reload');
  const mi = await call(port, 'mod_info', { mod: 'rimtestharness' });
  assert.equal(mi.mods.length, 1);
  assert.ok(mi.mods[0].assemblies.some(a => a.name === 'RimTestHarness' && a.location.endsWith('RimTestHarness.dll')));
  // Proof that the mod list was rebuilt: the game keeps the existing Mod instances (CreateModClasses skips types it
  // already has), which still point at the previous ModContentPack, so none of them belongs to the new pack.
  assert.deepEqual(mi.mods[0].modClasses, []);
  assert.equal((await call(port, 'defs', { type: 'ThingDef', mod: 'ludeon.rimworld', limit: 100000 })).count, defsBefore);

  // a second reload works as well
  assert.equal((await call(port, 'reload_playdata')).reloaded, true);
  assert.equal((await call(port, 'status')).errors, before.errors);
  console.log('PASS reload_playdata');
} finally { await quit(savedata); }

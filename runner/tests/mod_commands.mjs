import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';
const savedata = runDir('mod_commands');
const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.HARNESS], savedata });
try {
  const mi = await call(port, 'mod_info', { mod: 'rimtestharness' });
  assert.equal(mi.mods.length, 1);
  assert.ok(mi.mods[0].assemblies.some(a => a.name === 'RimTestHarness' && a.location.endsWith('RimTestHarness.dll')));
  assert.ok(mi.mods[0].modClasses.includes('RimTestHarness.HarnessMod'));
  assert.equal(mi.mods[0].loadOrder, 2);
  const hp = await call(port, 'harmony_patches', { owner: 'rimtestharness.harness' });
  assert.ok(hp.count >= 1);
  assert.ok(hp.patches.some(p => p.includes('|postfix|Verse.Root::Update()|')));
  assert.deepEqual(hp.patches, [...hp.patches].sort());
  assert.equal((await call(port, 'harmony_patches', { owner: 'no.such.owner' })).count, 0);
  assert.deepEqual(await call(port, 'get_static', { type: 'RimTestHarness.HarnessMod', member: 'Port' }), { found: true, value: String(port) });
  assert.equal((await call(port, 'get_static', { type: 'RimTestHarness.HarnessMod', member: 'Instance.Content.PackageId' })).value, 'rimtestharness.harness');
  assert.deepEqual(await call(port, 'get_static', { type: 'No.Such', member: 'X' }), { found: false, value: null });
  const d = await call(port, 'defs', { type: 'ThingDef', mod: 'Ludeon.RimWorld', limit: 3 });
  assert.equal(d.count, 3);
  assert.ok(d.defs.every(x => x.mod === 'ludeon.rimworld'));
  assert.equal((await call(port, 'defs', { type: 'ThingDef', mod: 'no.such.mod' })).count, 0);
  console.log('PASS mod_commands');
} finally { await quit(savedata); }

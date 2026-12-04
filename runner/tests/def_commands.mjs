import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';
const savedata = runDir('def_commands');
const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.HARNESS], savedata });
try {
  const d = await call(port, 'def_dump', { defName: 'Turret_MiniTurret' });
  assert.equal(d.defName, 'Turret_MiniTurret');
  assert.equal(d.defType, 'ThingDef');
  assert.equal(d.defClass, 'Verse.ThingDef');
  assert.ok(Array.isArray(d.bases) && d.bases.includes('Verse.BuildableDef'));
  assert.equal(d.mod, 'ludeon.rimworld');
  assert.equal(d.tree.building.turretGunDef, 'ThingDef:Gun_MiniTurret');
  assert.ok(d.tree.statBases.some(s => JSON.stringify(s).includes('MaxHitPoints')));
  assert.ok(d.tree.size !== undefined);
  for (const skipped of ['modContentPack', 'fileName', 'shortHash', 'index', 'debugRandomId', 'generated'])
    assert.ok(!(skipped in d.tree), `${skipped} must be skipped`);
  assert.ok(!Object.keys(d.tree).some(k => k.startsWith('cached')));
  const shallow = await call(port, 'def_dump', { defName: 'Turret_MiniTurret', depth: 1 });
  assert.ok(JSON.stringify(shallow.tree).length < JSON.stringify(d.tree).length);

  const b = await call(port, 'def_dump', { defName: 'Bullet', type: 'DamageDef' });
  assert.equal(b.defType, 'DamageDef');

  const res = await fetch(`http://127.0.0.1:${port}/def_dump`, {
    method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ defName: 'NoSuchDef' }),
  });
  assert.equal((await res.json()).ok, false);

  assert.equal((await call(port, 'find_types', { prefix: 'CombatExtended' })).count, 0);
  assert.ok((await call(port, 'find_types', { prefix: 'RimTestHarness' })).count > 0);
  const lim = await call(port, 'find_types', { prefix: 'RimTestHarness', limit: 1 });
  assert.equal(lim.types.length, 1);
  console.log('PASS def_commands');
} finally { await quit(savedata); }

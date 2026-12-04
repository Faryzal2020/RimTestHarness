import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

async function spawnTurret(port, defName) {
  const cell = await call(port, 'find_cell', { clearRadius: 3 });
  const t = await call(port, 'spawn_thing', { defName, x: cell.x, z: cell.z, power: true });
  return t.id;
}
async function raw(port, cmd, args) {
  const res = await fetch(`http://127.0.0.1:${port}/${cmd}`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(args) });
  return res.json();
}

// Case A: no ammo backend. Vanilla turrets still work, ammo commands refuse in neutral words.
{
  const savedata = runDir('turret_commands_none');
  const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.HARNESS], savedata, quicktest: true, wait: 'playing' });
  try {
    assert.equal((await call(port, 'status')).backend, 'none');
    const id = await spawnTurret(port, 'Turret_Mortar');
    // A mortar must be loaded before anyone mans it (JobDriver_ManTurret ends otherwise); drop a shell nearby for the gunner to haul.
    const at = (await call(port, 'query_things', { id })).things[0];
    await call(port, 'spawn_thing', { defName: 'Shell_HighExplosive', x: at.x + 2, z: at.z + 2 });
    const m = await call(port, 'man_turret', { id });
    assert.equal(m.manned, true);
    assert.equal(m.canSetForcedTarget, true);
    assert.equal(m.turretId, id);
    assert.ok(m.pawnId > 0);
    const q = (await call(port, 'query_things', { id })).things[0];
    assert.ok(q.turret, 'turret block present');
    assert.ok(!('ammo' in q.turret), 'no ammo block without a backend');
    assert.ok(!('ceError' in q.turret), 'no ceError without a backend');
    const r = await raw(port, 'turret_ammo', { id });
    assert.equal(r.ok, false);
    assert.match(r.error, /Turret_Mortar has no ammo comp \(not a CE or AMC Standalone turret\)/);
    // a thing without CompMannable is refused with the reason
    const wall = await call(port, 'spawn_thing', { defName: 'Wall', x: (await call(port, 'find_cell', { x: 10, z: 10 })).x, z: (await call(port, 'find_cell', { x: 10, z: 10 })).z, stuff: 'WoodLog' });
    const nm = await raw(port, 'man_turret', { id: wall.id });
    assert.equal(nm.ok, false);
    console.log('PASS turret_commands (no backend)');
  } finally { await quit(savedata); }
}

// Case B: Combat Extended backend.
{
  const savedata = runDir('turret_commands_ce');
  const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.CE, MODS.AMC, MODS.HARNESS], savedata, quicktest: true, wait: 'playing' });
  try {
    assert.equal((await call(port, 'status')).backend, 'CE');
    const id = await spawnTurret(port, 'Turret_20mmFlak38_Base');
    const r = await call(port, 'turret_ammo', { id });
    assert.ok(r.ammo.magSize > 0);
    assert.equal(r.ammo.magCount, r.ammo.magSize);
    const q = (await call(port, 'query_things', { id })).things[0];
    assert.equal(q.turret.ammo.magSize, r.ammo.magSize);
    assert.ok(!('ceError' in q.turret));
    const m = await call(port, 'man_turret', { id });
    assert.equal(m.manned, true);
    console.log('PASS turret_commands (CE)');
  } finally { await quit(savedata); }
}

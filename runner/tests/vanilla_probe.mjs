import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

// Without Combat Extended the vanilla probe records a vanilla turret firing vanilla bullets into the same tables.
const savedata = runDir('vanilla_probe');
const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.HARNESS], savedata, quicktest: true, wait: 'playing' });
try {
  const status = await call(port, 'status');
  assert.equal(status.probe, 'vanilla');
  assert.equal(status.ceProbe, false);

  await call(port, 'set_debug', { field: 'unlimitedPower', value: true });
  const cell = await call(port, 'find_cell', { clearRadius: 3 });
  const turret = await call(port, 'spawn_thing', { defName: 'Turret_MiniTurret', x: cell.x, z: cell.z, power: true });
  const enemyCell = await call(port, 'find_cell', { x: cell.x + 10, z: cell.z, radius: 4 });
  const enemy = await call(port, 'spawn_pawn', { faction: 'hostile', x: enemyCell.x, z: enemyCell.z });

  const started = await call(port, 'telemetry_start', { runId: `vanilla_probe_${Date.now()}` });
  assert.equal(started.probe, 'vanilla');
  await call(port, 'tick', { n: 600 });

  const launches = (await call(port, 'events', { type: 'launch', limit: 5000 })).events;
  assert.ok(launches.length >= 1, 'at least one launch event');
  const bullets = launches.filter((e) => e.detail.startsWith('Bullet_MiniTurret|'));
  assert.ok(bullets.length >= 1, `a launch from the mini-turret; got ${launches.map((e) => e.detail).join(', ')}`);
  assert.match(bullets[0].detail, /^Bullet_MiniTurret\|speed=\d+\.\d{2}\|launcher=Turret_MiniTurret\|target=\S+$/);
  assert.equal(bullets[0].other_id, turret.id);

  const impacts = (await call(port, 'events', { type: 'impact', limit: 5000 })).events;
  assert.ok(impacts.length >= 1, 'at least one impact event');
  assert.ok(impacts[0].y > 0, 'impact y is the projectile draw altitude');

  const bursts = (await call(port, 'events', { type: 'burst_begin', id: turret.id })).events;
  assert.ok(bursts.length >= 1, 'at least one burst_begin for the turret');
  assert.equal(bursts[0].id, turret.id);

  const timeline = await call(port, 'turret_timeline', { id: turret.id });
  const states = timeline.timeline.filter((r) => r.kind === 'state');
  assert.ok(states.length >= 1, 'turret state rows');
  assert.equal(states[0].mag, -1, 'a vanilla turret has no ammo comp');

  // At least one bullet has a sampled track that moves.
  let moving = null;
  for (const b of bullets) {
    const s = await call(port, 'samples', { projId: b.id, fields: ['x', 'z'] });
    if (s.rows.length >= 2 && s.rows.some((r) => r.x !== s.rows[0].x || r.z !== s.rows[0].z)) { moving = s; break; }
  }
  assert.ok(moving, 'a projectile with >= 2 samples whose x or z changes');

  const notes = (await call(port, 'events', { type: 'note' })).events;
  assert.deepEqual(notes.map((e) => e.detail), [], 'no hook errors');

  await call(port, 'telemetry_stop');
  console.log(`PASS vanilla_probe (launches ${launches.length}, impacts ${impacts.length}, bursts ${bursts.length}, states ${states.length}, samples ${moving.rows.length}; enemy ${enemy.id}; ${bullets[0].detail})`);
} finally { await quit(savedata); }

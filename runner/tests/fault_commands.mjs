import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

// fault_inject / fault_status: a method made to throw for its next n calls (test means for a mod's code path that must
// survive an exception), its calls counted, and the patch taken away again.
async function raw(port, cmd, args) {
  const res = await fetch(`http://127.0.0.1:${port}/${cmd}`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(args) });
  return res.json();
}

const savedata = runDir('fault_commands');
const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.HARNESS], savedata, quicktest: true, wait: 'playing' });
try {
  const cell = await call(port, 'find_cell', { clearRadius: 1, radius: 40 });
  const wall = await call(port, 'spawn_thing', { defName: 'Wall', stuff: 'BlocksGranite', x: cell.x, z: cell.z });
  const hit = { id: wall.id, def: 'Blunt', amount: 1 };

  const r = await call(port, 'fault_inject', { method: 'Verse.Thing:TakeDamage', times: 1 });
  assert.equal(r.method, 'Verse.Thing:TakeDamage');
  assert.equal(r.times, 1);

  // The first call throws (the command fails naming the fault), the second runs as the game's.
  const first = await raw(port, 'damage_thing', hit);
  assert.equal(first.ok, false, JSON.stringify(first));
  assert.match(first.error, /fault_inject/);
  const second = await call(port, 'damage_thing', hit);
  assert.ok(second.hpAfter < second.hpBefore, JSON.stringify(second));

  let s = await call(port, 'fault_status', {});
  const f = s.faults.find((x) => x.method === 'Verse.Thing:TakeDamage');
  assert.ok(f, JSON.stringify(s));
  // The game's own calls count too (anything on the map taking damage meanwhile).
  assert.ok(f.calls >= 2, JSON.stringify(f));
  assert.equal(f.thrown, 1);
  assert.equal(f.remaining, 0);

  // Injecting again resets the counts.
  await call(port, 'fault_inject', { method: 'Verse.Thing:TakeDamage', times: 2 });
  assert.equal((await raw(port, 'damage_thing', hit)).ok, false);
  s = await call(port, 'fault_status', {});
  assert.deepEqual(s.faults.map((x) => [x.calls >= 1, x.thrown, x.remaining]), [[true, 1, 1]]);

  // clear takes the patch away: nothing throws and nothing is counted.
  s = await call(port, 'fault_status', { clear: true });
  assert.equal(s.cleared, 1);
  assert.equal((await call(port, 'damage_thing', hit)).totalDamageDealt > 0, true);
  assert.deepEqual((await call(port, 'fault_status', {})).faults, []);
  const patches = await call(port, 'harmony_patches', { owner: 'rimtestharness' });
  assert.deepEqual(patches.patches.filter((p) => p.includes('FaultCommands')), []);

  // Custom exceptionType (TODO 166): e.g. System.MissingMemberException.
  const exRes = await call(port, 'fault_inject', { method: 'Verse.Thing:TakeDamage', times: 1, exceptionType: 'System.MissingMemberException' });
  assert.equal(exRes.exceptionType, 'System.MissingMemberException');
  const exHit = await raw(port, 'damage_thing', hit);
  assert.equal(exHit.ok, false, JSON.stringify(exHit));
  assert.match(exHit.error, /MissingMemberException|fault_inject/, exHit.error);
  const exStatus = await call(port, 'fault_status', {});
  assert.equal(exStatus.faults[0]?.exceptionType, 'System.MissingMemberException');
  await call(port, 'fault_status', { clear: true });

  // Errors: an unknown type or method, an overloaded name, a bad count, an invalid exceptionType.
  for (const [args, re] of [
    [{ method: 'Verse.NoSuchType:Foo' }, /no type/],
    [{ method: 'Verse.Thing:NoSuchMethod' }, /no method/],
    [{ method: 'Verse.GenSpawn:Spawn' }, /overload/],
    [{ method: 'Verse.Thing' }, /TypeName:Method/],
    [{ method: 'Verse.Thing:TakeDamage', times: 0 }, /times/],
    [{ method: 'Verse.Thing:TakeDamage', exceptionType: 'System.NoSuchException' }, /no exception type/],
    [{ method: 'Verse.Thing:TakeDamage', exceptionType: 'System.String' }, /not a concrete Exception/],
  ]) {
    const e = await raw(port, 'fault_inject', args);
    assert.equal(e.ok, false, JSON.stringify(args));
    assert.match(e.error, re, e.error);
  }
  console.log('PASS fault_commands');
} finally { await quit(savedata); }

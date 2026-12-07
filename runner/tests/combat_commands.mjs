import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

// launch_projectile for every projectile class (Combat Extended's ProjectileCE too) and pawn_apparel, in both AMC
// backends. On a cleared rectangle a held hostile Drifter is stripped (pawn_apparel strip) and given a power armour
// suit and helmet (pawn_apparel wear); then launch_projectile fires a Bullet_30x165mm_APDS from 6 cells away at it
// (targetId, targetHeight 0.65, height 0.65): the projectile is of the def, its launch event names the pawn as its
// intended target, and it impacts on the pawn within 60 ticks. A launch at a ground cell (no targetId) impacts the
// ground within 120 ticks on the line to that cell (within 0.5 cells sideways, 1.5 short to 4 past it). A def that is not a projectile is refused.
// Standalone: launch_projectile's hitFlags and the launch event's used= target. Both: shot_report (the game's shot
// report of a pawn's verb at a target: its covers and chances).
// Every section runs and reports; the test fails at the end if any section failed.
// Optional argument: standalone | ce (default: both, one game after the other).
const MODES = {
  standalone: { mods: [MODS.CORE, MODS.HARMONY, MODS.AMC, MODS.HARNESS], extra: '-AmcStandalone', backend: 'Standalone' },
  ce: { mods: [MODS.CORE, MODS.HARMONY, MODS.CE, MODS.AMC, MODS.HARNESS], extra: '', backend: 'CE' },
};
const RECT = { x: 100, z: 100, w: 40, h: 21 };
const PAWN_CELL = { x: RECT.x + 20, z: RECT.z + 10 };
const FROM = { x: PAWN_CELL.x - 6, z: PAWN_CELL.z };
const ROUND = 'Bullet_30x165mm_APDS';
const ARMOUR = ['Apparel_PowerArmor', 'Apparel_PowerArmorHelmet'];

async function raw(port, cmd, args = {}) {
  const res = await fetch(`http://127.0.0.1:${port}/${cmd}`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(args) });
  return res.json();
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function firstPlayable(port, timeoutMs = 120000) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const s = await raw(port, 'status').catch(() => null);
    if (s?.ok && s.result.programState === 'Playing' && !s.result.anyLongEvent && s.result.mapCount > 0) return s.result;
    await sleep(20);
  }
  throw new Error('the game did not become playable');
}

async function run(name) {
  const mode = MODES[name];
  const savedata = runDir(`combat_commands_${name}`);
  const { port } = await launch({ mods: mode.mods, savedata, quicktest: false, wait: 'menu', extra: mode.extra });
  const results = [];
  const section = async (title, fn) => {
    try { const note = await fn(); results.push({ title, pass: true }); console.log(`  ok   ${name} ${title}${note ? ` (${note})` : ''}`); }
    catch (e) { results.push({ title, pass: false }); console.log(`  FAIL ${name} ${title}: ${e.message}`); }
  };
  try {
    await call(port, 'new_quicktest_game');
    await firstPlayable(port);
    assert.equal((await call(port, 'status')).backend, mode.backend);
    await call(port, 'clear_area', { ...RECT, terrain: 'Concrete', keepPawns: false });
    const pawn = await call(port, 'spawn_pawn', { kindDef: 'Drifter', faction: 'Pirate', x: PAWN_CELL.x, z: PAWN_CELL.z, nearest: false });
    await call(port, 'pawn_hold', { id: pawn.id, ticks: 5000 });
    await section('pawn_apparel strips and dresses', async () => {
      const s = await call(port, 'pawn_apparel', { id: pawn.id, strip: true });
      assert.deepEqual(s.worn, []);
      const w = await call(port, 'pawn_apparel', { id: pawn.id, wear: ARMOUR });
      for (const d of ARMOUR) assert.ok(w.worn.includes(d), `wears ${d}: ${JSON.stringify(w.worn)}`);
      return w.worn.join(',');
    });
    await call(port, 'telemetry_start', { runId: `combat_commands_${name}` });
    await section('launch_projectile at a pawn hits it', async () => {
      const l = await call(port, 'launch_projectile', { def: ROUND, x: FROM.x, z: FROM.z, targetId: pawn.id, height: 0.65, targetHeight: 0.65 });
      assert.equal(l.def, ROUND);
      const r = await call(port, 'tick_sample', { maxTicks: 60, events: ['launch', 'impact'], until: { event: 'impact' } });
      const launchEv = (await call(port, 'events', { type: 'launch', id: l.id })).events[0];
      assert.ok(launchEv, 'a launch event');
      assert.equal(launchEv.target_id, pawn.id);
      const imp = r.events.find((e) => e.type === 'impact' && e.id === l.id);
      assert.ok(imp, 'an impact within 60 ticks');
      assert.equal(imp.other_id, pawn.id, `hit ${imp.other_id} (${imp.detail})`);
      return `${l.class}, ${r.ticked} ticks`;
    });
    await section('launch_projectile at a ground cell lands there', async () => {
      const to = { x: PAWN_CELL.x, z: PAWN_CELL.z + 8 };
      const l = await call(port, 'launch_projectile', { def: ROUND, x: FROM.x, z: FROM.z, tx: to.x, tz: to.z });
      const r = await call(port, 'tick_sample', { maxTicks: 120, events: ['impact'], until: { event: 'impact' } });
      const imp = r.events.find((e) => e.type === 'impact' && e.id === l.id);
      assert.ok(imp, 'an impact within 120 ticks');
      // Sideways within half a cell of the line from the origin to the cell; along it, at most 4 cells past the cell
      // (a fast round's last step of flight may overshoot) and not short of it by more than 1.5.
      const o = { x: FROM.x + 0.5, z: FROM.z + 0.5 };
      const t = { x: to.x + 0.5, z: to.z + 0.5 };
      const D = Math.hypot(t.x - o.x, t.z - o.z);
      const u = { x: (t.x - o.x) / D, z: (t.z - o.z) / D };
      const along = (imp.x - o.x) * u.x + (imp.z - o.z) * u.z - D;
      const cross = (imp.x - o.x) * u.z - (imp.z - o.z) * u.x;
      assert.ok(Math.abs(cross) <= 0.5 && along >= -1.5 && along <= 4, `impact (${imp.x.toFixed(2)},${imp.z.toFixed(2)}): along ${along.toFixed(2)}, cross ${cross.toFixed(2)}`);
      return `along ${along.toFixed(2)}, cross ${cross.toFixed(2)}`;
    });
    // A vanilla bullet (Standalone mode only: with CE the vanilla rifle's round is Combat Extended's) can be launched
    // with the hit flags a pawn's aimed on-target shot has (Verb_LaunchProjectile.TryCastShot's "ToHit" branch), and its
    // launch event names the target it was launched at (used=) besides the one it was meant for.
    if (name === 'standalone') {
      await section('launch_projectile takes hit flags; the launch event names the used target', async () => {
        // A target of its own (the 30 mm round above may have killed the first).
        const pawn = await call(port, 'spawn_pawn', { kindDef: 'Drifter', faction: 'Pirate', x: PAWN_CELL.x, z: PAWN_CELL.z + 3, nearest: false });
        await call(port, 'pawn_hold', { id: pawn.id, ticks: 5000 });
        const all = await call(port, 'launch_projectile', { def: 'Bullet_AssaultRifle', x: FROM.x, z: FROM.z, targetId: pawn.id });
        assert.equal(all.hitFlags, 'All');
        const aimed = await call(port, 'launch_projectile', { def: 'Bullet_AssaultRifle', x: FROM.x, z: FROM.z, targetId: pawn.id, hitFlags: ['IntendedTarget', 'NonTargetPawns'] });
        assert.equal(aimed.hitFlags, 'IntendedTarget, NonTargetPawns');
        const ev = (await call(port, 'events', { type: 'launch', id: aimed.id })).events[0];
        assert.ok(ev && new RegExp(`\\|used=[A-Za-z_]+#${pawn.id}(\\||$)`).test(ev.detail), `used target in ${ev?.detail}`);
        const bad = await raw(port, 'launch_projectile', { def: 'Bullet_AssaultRifle', x: FROM.x, z: FROM.z, targetId: pawn.id, hitFlags: ['NoSuchFlag'] });
        assert.equal(bad.ok, false);
        await call(port, 'tick', { n: 60 });
        return ev.detail;
      });
    }
    // shot_report: the game's own shot report (ShotReport.HitReportFor) of a pawn's ranged verb at a target, as the
    // hover tooltip and the verb use it: with no cover beside the target its covers are empty and the chance to pass
    // cover is 1; with sandbags in the cell between, the sandbags are listed and the chance is below 1.
    await section('shot_report lists the target\'s cover', async () => {
      const pawn = await call(port, 'spawn_pawn', { kindDef: 'Drifter', faction: 'Pirate', x: PAWN_CELL.x, z: PAWN_CELL.z - 3, nearest: false });
      await call(port, 'pawn_hold', { id: pawn.id, ticks: 5000 });
      const PAWN_CELL_ = { x: PAWN_CELL.x, z: PAWN_CELL.z - 3 };
      const shooter = await call(port, 'spawn_pawn', { kindDef: 'Mercenary_Gunner', faction: 'Pirate', x: FROM.x, z: FROM.z - 3, nearest: false, seed: 4100 });
      await call(port, 'pawn_hold', { id: shooter.id, ticks: 5000 });
      const open = await call(port, 'shot_report', { casterId: shooter.id, targetId: pawn.id });
      assert.equal(open.covers.length, 0, JSON.stringify(open));
      assert.equal(open.passCoverChance, 1);
      const bag = await call(port, 'spawn_thing', { defName: 'Sandbags', x: PAWN_CELL_.x - 1, z: PAWN_CELL_.z, faction: 'player' });
      const covered = await call(port, 'shot_report', { casterId: shooter.id, targetId: pawn.id });
      assert.ok(covered.covers.some((c) => c.id === bag.id && c.blockChance > 0), JSON.stringify(covered));
      assert.ok(covered.passCoverChance < 1, JSON.stringify(covered));
      // With CE the verb is Combat Extended's, whose aim is not vanilla's report (its AimOnTargetChance reads above 1):
      // only the cover part is the game's own there.
      if (name === 'standalone') assert.ok(covered.aimOnTargetChance > 0 && covered.aimOnTargetChance <= 1, JSON.stringify(covered));
      await call(port, 'destroy_thing', { id: bag.id });
      await call(port, 'destroy_thing', { id: shooter.id });
      return `pass cover ${covered.passCoverChance}, verb ${covered.verb}`;
    });
    await section('a def that is not a projectile is refused', async () => {
      const r = await raw(port, 'launch_projectile', { def: 'Wall', x: FROM.x, z: FROM.z, tx: PAWN_CELL.x, tz: PAWN_CELL.z });
      assert.equal(r.ok, false);
    });
  } finally {
    await quit(savedata);
  }
  return results.every((r) => r.pass);
}

const which = process.argv[2] ? [process.argv[2]] : ['standalone', 'ce'];
let ok = true;
for (const n of which) ok = (await run(n)) && ok;
console.log(ok ? 'PASS combat_commands' : 'FAIL combat_commands');
process.exit(ok ? 0 : 1);

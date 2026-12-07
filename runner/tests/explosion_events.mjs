import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

// explosion events: every explosion that starts while a run is open writes one event (Verse.Explosion.StartExplosion,
// and the same method of every loaded subclass that declares its own, such as Combat Extended's): id = the explosion
// thing, other_id = its instigator (-1 none), xz = its cell, f1 = radius, f2 = damage amount, detail =
// damType|projectile=|weapon=|target=|ap=|shake=|propagation=|falloff=|neighbours=|class= (target: the intended target's
// thing id, -1 none).
// On a cleared rectangle, AMC's Bullet_155mmGCT_HE (radius 5.5, Bomb 549, screenShakeFactor 0.5) launched at a ground cell
// 12 cells away (launch_projectile, a held launcher of its own):
//   - no event before the shell lands;
//   - one event once it has, within 3 cells of the cell (Combat Extended's shell, launched from height 1 at the ground,
//     bursts about 2 cells beyond it), radius 5.5, Bomb, projectile Bullet_155mmGCT_HE, the launcher
//     as other_id, a damage amount above 0 and a shake field;
//   - none more over the next 60 ticks (one explosion, one event).
// Optional argument: standalone | ce (default: both, one game after the other).
const MODES = {
  standalone: { mods: [MODS.CORE, MODS.HARMONY, MODS.AMC, MODS.HARNESS], extra: '-AmcStandalone', backend: 'Standalone' },
  ce: { mods: [MODS.CORE, MODS.HARMONY, MODS.CE, MODS.AMC, MODS.HARNESS], extra: '', backend: 'CE' },
};
const RECT = { x: 100, z: 100, w: 30, h: 30 };
const SHELL = 'Bullet_155mmGCT_HE';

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
  const savedata = runDir(`explosion_events_${name}`);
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
    const from = { x: RECT.x + 15, z: RECT.z + 3 };
    const to = { x: RECT.x + 15, z: RECT.z + 15 };
    const launcher = await call(port, 'spawn_pawn', { kindDef: 'Drifter', faction: 'Pirate', x: RECT.x + 2, z: RECT.z + 2, nearest: false });
    await call(port, 'pawn_hold', { id: launcher.id, ticks: 100000 });
    const events = async () => (await call(port, 'events', { type: 'explosion' })).events;
    await call(port, 'telemetry_start', { runId: `explosion_events_${name}` });
    const l = await call(port, 'launch_projectile', { def: SHELL, x: from.x, z: from.z, tx: to.x, tz: to.z, launcherId: launcher.id, height: 1, targetHeight: 0 });

    await section('no event before the shell lands', async () => {
      assert.equal((await events()).length, 0);
    });
    let first = null;
    await section('one event when it explodes', async () => {
      let ev = [];
      for (let i = 0; i < 40 && !ev.length; i++) { await call(port, 'tick', { n: 5 }); ev = await events(); }
      assert.equal(ev.length, 1, JSON.stringify(ev));
      first = ev[0];
      assert.ok(Math.hypot(first.x - (to.x + 0.5), first.z - (to.z + 0.5)) <= 3, `at (${first.x}, ${first.z}), target (${to.x}, ${to.z})`);
      assert.ok(Math.abs(first.f1 - 5.5) < 1e-4, `radius ${first.f1}`);
      assert.ok(first.f2 > 0, `damage ${first.f2}`);
      assert.equal(first.other_id, launcher.id);
      const d = String(first.detail);
      assert.ok(d.startsWith('Bomb|'), d);
      assert.ok(d.includes(`|projectile=${SHELL}|`), d);
      assert.ok(/\|shake=[\d.]+\|/.test(d), d);
      return `${d}; shell ${l.id}`;
    });
    await section('no second event for the same explosion', async () => {
      await call(port, 'tick', { n: 60 });
      assert.equal((await events()).length, 1);
    });
  } finally {
    await quit(savedata);
  }
  return results;
}

const only = process.argv[2];
const names = only ? [only] : ['standalone', 'ce'];
let failed = 0;
for (const n of names) {
  console.log(`explosion_events: ${n}`);
  const r = await run(n);
  failed += r.filter((x) => !x.pass).length;
}
if (failed) { console.log(`explosion_events: ${failed} section(s) failed`); process.exit(1); }
console.log('explosion_events: all sections passed');

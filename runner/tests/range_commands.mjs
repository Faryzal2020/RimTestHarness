import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

// The commands prepared test maps ("ranges") are built with, in both AMC backends: a game made by new_quicktest_game
// or load_save starts paused (the harness pauses it in the frame it becomes playable), status is fast without CE
// (the backend name is cached), clear_area clears a rectangle, and spawn_pawn with a seed gives the same pawn twice.
// Every section runs and reports; the test fails at the end if any section failed.
// Optional argument: standalone | ce (default: both, one game after the other).
const MODES = {
  standalone: { mods: [MODS.CORE, MODS.HARMONY, MODS.AMC, MODS.HARNESS], extra: '-AmcStandalone', backend: 'Standalone' },
  ce: { mods: [MODS.CORE, MODS.HARMONY, MODS.CE, MODS.AMC, MODS.HARNESS], extra: '', backend: 'CE' },
};
const RECT = { x: 100, z: 100, w: 60, h: 60 };
const STATUS_CALLS = 200;
const STATUS_MEAN_MS = 3;

async function raw(port, cmd, args = {}) {
  const res = await fetch(`http://127.0.0.1:${port}/${cmd}`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(args) });
  return res.json();
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** Polls status until Playing with no long event; returns that first such reply. */
async function firstPlayable(port, timeoutMs = 120000) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const s = await raw(port, 'status').catch(() => null);
    if (s?.ok && s.result.programState === 'Playing' && !s.result.anyLongEvent && s.result.mapCount > 0) return s.result;
    await sleep(5);
  }
  throw new Error('the game did not become playable');
}

/** The first playable status is paused, and no tick passes in 2 s of wall time. Returns the first playable status. */
async function assertArrivesPaused(port, what) {
  const first = await firstPlayable(port);
  assert.equal(first.paused, true, `${what}: the first playable status is not paused: ${JSON.stringify({ paused: first.paused, ticksGame: first.ticksGame, timeSpeed: first.timeSpeed })}`);
  await sleep(2000);
  const later = await call(port, 'status');
  assert.equal(later.ticksGame, first.ticksGame, `${what}: ticks passed in 2 s (${first.ticksGame} -> ${later.ticksGame})`);
  return first;
}

/** Shooting skill level and primary equipment def of a pawn, read by reflection. */
async function pawnTraits(port, id) {
  let shooting = null;
  for (let i = 0; i < 30 && shooting === null; i++) {
    const def = await raw(port, 'read_object', { root: `thing:${id}`, path: `skills.skills[${i}].def.defName` });
    if (!def.ok) break;
    if (def.result.value === 'Shooting') shooting = (await call(port, 'read_object', { root: `thing:${id}`, path: `skills.skills[${i}].Level` })).value;
  }
  const eq = await raw(port, 'read_object', { root: `thing:${id}`, path: 'equipment.Primary.def.defName' });
  const sum = (await call(port, 'query_things', { id })).things[0];
  return { shooting, equipment: eq.ok ? eq.result.value : null, hostileToPlayer: sum.pawn.hostileToPlayer, name: sum.pawn.name };
}

async function run(name) {
  const mode = MODES[name];
  const savedata = runDir(`range_commands_${name}`);
  const { port } = await launch({ mods: mode.mods, savedata, quicktest: false, wait: 'menu', extra: mode.extra });
  const results = [];
  const section = async (title, fn) => {
    try { const note = await fn(); results.push({ title, pass: true, note }); console.log(`  ok   ${name} ${title}${note ? ` (${note})` : ''}`); }
    catch (e) { results.push({ title, pass: false, error: e.message }); console.log(`  FAIL ${name} ${title}: ${e.message}`); }
  };
  let cursor = 0;
  try {
    cursor = (await call(port, 'status')).logCount;
    await section('new_quicktest_game arrives paused', async () => {
      await call(port, 'new_quicktest_game');
      const first = await assertArrivesPaused(port, 'new_quicktest_game');
      assert.equal((await call(port, 'status')).backend, mode.backend);
      return `tick ${first.ticksGame}`;
    });

    await section('load_save arrives paused at the saved tick', async () => {
      await call(port, 'tick', { n: 120 });
      const saved = await call(port, 'save_game', { name: 'range_commands' });
      await call(port, 'load_save', { name: 'range_commands' });
      const first = await assertArrivesPaused(port, 'load_save');
      assert.equal(first.ticksGame, saved.ticksGame, `loaded at tick ${first.ticksGame}, saved at ${saved.ticksGame}`);
      return `tick ${first.ticksGame}`;
    });

    await section(`${STATUS_CALLS} status calls under ${STATUS_MEAN_MS} ms each on average`, async () => {
      await call(port, 'status'); // warm
      const t0 = performance.now();
      for (let i = 0; i < STATUS_CALLS; i++) await call(port, 'status');
      const mean = (performance.now() - t0) / STATUS_CALLS;
      assert.ok(mean < STATUS_MEAN_MS, `status mean ${mean.toFixed(2)} ms`);
      return `mean ${mean.toFixed(2)} ms`;
    });

    await section('clear_area', async () => {
      const wall = await call(port, 'spawn_thing', { defName: 'Wall', stuff: 'WoodLog', x: RECT.x + 10, z: RECT.z + 10 });
      const colonist = await call(port, 'spawn_pawn', { kindDef: 'Colonist', faction: 'player', x: RECT.x + 30, z: RECT.z + 30, radius: 8 });
      const inRect = (c) => c.x >= RECT.x && c.x < RECT.x + RECT.w && c.z >= RECT.z && c.z < RECT.z + RECT.h;
      assert.ok(inRect(colonist), `the colonist stands outside the rectangle: ${colonist.x},${colonist.z}`);
      const r = await call(port, 'clear_area', { ...RECT, terrain: 'Concrete' });
      assert.equal(r.cells, RECT.w * RECT.h, JSON.stringify(r));
      assert.equal(r.terrainSet, RECT.w * RECT.h, JSON.stringify(r));
      assert.ok(r.thingsDestroyed >= 1, JSON.stringify(r));
      assert.equal(typeof r.roofsRemoved, 'number', JSON.stringify(r));
      // 40 cells: the four corners, then a fixed pseudo-random spread.
      const cells = [[0, 0], [RECT.w - 1, 0], [0, RECT.h - 1], [RECT.w - 1, RECT.h - 1]].map(([dx, dz]) => ({ x: RECT.x + dx, z: RECT.z + dz }));
      let seed = 12345;
      const rnd = (n) => { seed = (seed * 1103515245 + 12345) % 2147483648; return seed % n; };
      while (cells.length < 40) cells.push({ x: RECT.x + rnd(RECT.w), z: RECT.z + rnd(RECT.h) });
      for (const c of cells) {
        const info = await call(port, 'cell_info', c);
        const bad = [];
        if (!info.standable) bad.push('not standable');
        if (info.roofed) bad.push(`roofed (${info.roof})`);
        if (info.fogged) bad.push('fogged');
        if (info.terrain !== 'Concrete') bad.push(`terrain ${info.terrain}`);
        const notPawns = info.things.filter((t) => t.cls !== 'Pawn');
        if (notPawns.length) bad.push(`things ${JSON.stringify(notPawns)}`);
        assert.deepEqual(bad, [], `cell ${c.x},${c.z}: ${bad.join(', ')}`);
      }
      assert.equal((await call(port, 'query_things', { id: wall.id })).count, 0, 'the wall is still there');
      const col = (await call(port, 'query_things', { id: colonist.id })).things[0];
      assert.ok(col && col.spawned && inRect(col), `the colonist is gone or moved: ${JSON.stringify(col)}`);
      // A rectangle reaching past the map is refused before anything changes, naming the first cell outside.
      const size = (await call(port, 'status')).mapSize;
      const out = await raw(port, 'clear_area', { x: size.x - 5, z: 0, w: 10, h: 3 });
      assert.equal(out.ok, false, JSON.stringify(out));
      assert.match(out.error, new RegExp(`\\(${size.x}, 0\\)`), out.error);
      return `${r.thingsDestroyed} things destroyed, ${r.roofsRemoved} roofs removed`;
    });

    await section('spawn_pawn with a seed gives the same pawn', async () => {
      const cell = { x: RECT.x + 20, z: RECT.z + 40 };
      const a = await call(port, 'spawn_pawn', { kindDef: 'Drifter', faction: 'Pirate', seed: 7, ...cell });
      const b = await call(port, 'spawn_pawn', { kindDef: 'Drifter', faction: 'Pirate', seed: 7, x: cell.x + 4, z: cell.z });
      const ta = await pawnTraits(port, a.id);
      const tb = await pawnTraits(port, b.id);
      assert.notEqual(ta.shooting, null, JSON.stringify(ta));
      assert.equal(ta.shooting, tb.shooting, `Shooting ${ta.shooting} against ${tb.shooting}`);
      assert.equal(ta.equipment, tb.equipment, `equipment ${ta.equipment} against ${tb.equipment}`);
      assert.equal(ta.hostileToPlayer, true, JSON.stringify(ta));
      assert.equal(tb.hostileToPlayer, true, JSON.stringify(tb));
      return `Shooting ${ta.shooting}, ${ta.equipment}; names ${ta.name} / ${tb.name}`;
    });

    await section('no error logged', async () => {
      const errors = (await call(port, 'log', { since: cursor, level: 'error', limit: 50 })).entries.map((e) => e.text.split('\n')[0].slice(0, 300));
      assert.deepEqual(errors, [], `errors logged: ${JSON.stringify(errors)}`);
    });
  } finally { await quit(savedata); }
  const failed = results.filter((r) => !r.pass);
  console.log(`${failed.length ? 'FAIL' : 'PASS'} range_commands ${name} (${results.length - failed.length}/${results.length} sections)`);
  return failed.length === 0;
}

const only = process.argv[2];
let allPass = true;
for (const name of only ? [only] : Object.keys(MODES)) allPass = (await run(name)) && allPass;
process.exit(allPass ? 0 : 1);

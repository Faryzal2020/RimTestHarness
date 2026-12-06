import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

// Acting tools, in both AMC backends: pawn_hold (a held hostile stays on its cell through an ordered job and stays a
// valid target), pawn_down, launch events naming their target (target_id), fleck events, launch_projectile (kernel
// projectiles in Standalone mode, Combat Extended's own class in CE mode), damage_thing, ignite_thing, set_roof and
// set_guest_status.
// Optional argument: standalone | ce (default: both, one game after the other).
const MODES = {
  standalone: { mods: [MODS.CORE, MODS.HARMONY, MODS.AMC, MODS.HARNESS], extra: '-AmcStandalone', backend: 'Standalone' },
  ce: { mods: [MODS.CORE, MODS.HARMONY, MODS.CE, MODS.AMC, MODS.HARNESS], extra: '', backend: 'CE' },
};
const TURRET = 'Turret_U20mmFlak38_Base';
const TARGET_KIND = 'Drifter';
// pawn_down's lasting check: this many more downed pawns, watched this long.
const DOWN_EXTRA = 11;
const DOWN_TICKS = 2000;
// Projectiles launch_projectile must launch and land near their cell in both modes (kernel classes without CE;
// ProjectileCE with CE).
const PROJECTILES = ['Bullet_20x138mm_AP', 'Airburst_Fragment'];

async function raw(port, cmd, args) {
  const res = await fetch(`http://127.0.0.1:${port}/${cmd}`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(args) });
  return res.json();
}
const pawnOf = async (port, id) => (await call(port, 'query_things', { id })).things[0];
const dist = (a, b) => Math.hypot(a.x - b.x, a.z - b.z);

/** Ticks in chunks until fn() returns something truthy, or throws after max ticks. */
async function tickUntil(port, max, chunk, fn, what) {
  for (let t = 0; t < max; t += chunk) {
    await call(port, 'tick', { n: chunk });
    const r = await fn();
    if (r) return r;
  }
  throw new Error(`no ${what} within ${max} ticks`);
}

/** A clear 9x9 area: near the first colonist, else near the map centre (a quicktest map may have neither nearby). */
async function clearArea(port) {
  const tries = [{ clearRadius: 4, radius: 50 }];
  const s = await call(port, 'status');
  if (s.mapSize) tries.push({ x: Math.floor(s.mapSize.x / 2), z: Math.floor(s.mapSize.z / 2), clearRadius: 4, radius: 55 });
  for (const t of tries) {
    const r = await raw(port, 'find_cell', t);
    if (r.ok) return r.result;
  }
  throw new Error('no clear 9x9 area near the first colonist or the map centre');
}

/** A standable cell about 12 cells from c (east, west, north or south) with every cell on the straight line between them standable (no rock or wall in the way). */
async function cellInSight(port, c, distance = 12) {
  for (const [dx, dz] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) {
    const r = await raw(port, 'find_cell', { x: c.x + dx * distance, z: c.z + dz * distance, radius: 2 });
    if (!r.ok) continue;
    const t = r.result;
    const n = Math.max(Math.abs(t.x - c.x), Math.abs(t.z - c.z));
    let clear = true;
    for (let i = 3; i < n && clear; i++) {
      const info = await raw(port, 'cell_info', { x: Math.round(c.x + ((t.x - c.x) * i) / n), z: Math.round(c.z + ((t.z - c.z) * i) / n) });
      clear = info.ok && info.result.standable;
    }
    if (clear) return t;
  }
  throw new Error(`no cell ${distance} away from (${c.x}, ${c.z}) with a clear line`);
}

async function spawnHeld(port, x, z, ticks) {
  const p = await call(port, 'spawn_pawn', { kindDef: TARGET_KIND, faction: 'hostile', x, z });
  const h = await call(port, 'pawn_hold', { id: p.id, ticks });
  assert.equal(h.held, true, JSON.stringify(h));
  return p;
}

async function run(name) {
  const mode = MODES[name];
  const savedata = runDir(`action_commands_${name}`);
  const { port } = await launch({ mods: mode.mods, savedata, quicktest: true, wait: 'playing', extra: mode.extra });
  try {
    assert.equal((await call(port, 'status')).backend, mode.backend);
    await call(port, 'set_debug', { field: 'unlimitedPower', value: true });
    await call(port, 'set_debug', { field: 'enableStoryteller', value: false });
    await call(port, 'debug_action', { path: 'Actions\\Destroy non-colonists' }).catch(() => {});
    const cursor = (await call(port, 'status')).logCount;
    // A wide search: near the first colonist a quicktest map may have no 9x9 clear area within the default 20 cells.
    const cell = await clearArea(port);

    // ---- pawn_hold: the pawn stays on its cell for 600 ticks, even when ordered to walk away, and stays a hostile,
    // standing target; ticks 0 releases it; a hold that ran out is gone; pawn_down downs a pawn without killing it.
    const holdCell = await call(port, 'find_cell', { x: cell.x - 10, z: cell.z, radius: 20 });
    const held = await spawnHeld(port, holdCell.x, holdCell.z, 2000);
    const shortCell = await call(port, 'find_cell', { x: cell.x - 10, z: cell.z - 6, radius: 20 });
    const short = await spawnHeld(port, shortCell.x, shortCell.z, 100);
    const away = await call(port, 'find_cell', { x: held.x, z: held.z + 8, radius: 20 });
    await call(port, 'order_job', { pawnId: held.id, jobDef: 'Goto', targetX: away.x, targetZ: away.z });
    await call(port, 'tick', { n: 600 });
    const h1 = await pawnOf(port, held.id);
    assert.deepEqual({ x: h1.x, z: h1.z }, { x: held.x, z: held.z }, `held pawn moved: ${JSON.stringify(h1)}`);
    assert.equal(h1.pawn.curJob, 'Wait', JSON.stringify(h1.pawn));
    assert.equal(h1.pawn.downed, false);
    assert.equal(h1.pawn.dead, false);
    assert.equal(h1.pawn.hostileToPlayer, true);
    const release = await call(port, 'pawn_hold', { id: held.id, ticks: 0 });
    assert.deepEqual([release.held, release.released], [false, true], JSON.stringify(release));
    const expired = await call(port, 'pawn_hold', { id: short.id, ticks: 0 });
    assert.equal(expired.released, false, `a 100-tick hold has ended after 600 ticks: ${JSON.stringify(expired)}`);
    await call(port, 'destroy_thing', { id: short.id }); // free now, it would draw the turret's fire below
    const down = await call(port, 'pawn_down', { id: held.id });
    assert.equal(down.downed, true, JSON.stringify(down));
    assert.equal(down.dead, false, JSON.stringify(down));
    assert.equal(down.keptDown, true, JSON.stringify(down));
    // pawn_down lasts: the downed pawn and DOWN_EXTRA more stay downed (and alive) for DOWN_TICKS ticks. Before pawn_down
    // kept its pawns down, about 1 pawn in 20 downed by pain shock stood up within a few hundred ticks.
    const downed = [held.id];
    for (let i = 0; i < DOWN_EXTRA; i++) {
      const c = await call(port, 'find_cell', { x: cell.x - 10 + (i % 4) * 2, z: cell.z + 4 + Math.floor(i / 4) * 2, radius: 20 });
      const p = await spawnHeld(port, c.x, c.z, 100);
      const d = await call(port, 'pawn_down', { id: p.id });
      assert.deepEqual([d.downed, d.dead, d.keptDown], [true, false, true], JSON.stringify(d));
      downed.push(p.id);
    }
    await call(port, 'tick', { n: DOWN_TICKS });
    for (const id of downed) {
      const q = await pawnOf(port, id);
      assert.deepEqual([q.pawn.downed, q.pawn.dead], [true, false], `pawn ${id} after ${DOWN_TICKS} ticks: ${JSON.stringify(q.pawn)}`);
    }
    for (const id of downed.slice(1)) await call(port, 'destroy_thing', { id });
    const missing = await raw(port, 'pawn_hold', { id: held.id });
    assert.equal(missing.ok, false);
    assert.match(missing.error, /ticks/);

    // ---- set_roof: a thick roof over 9 cells and off again; an unknown roof is refused. set_guest_status: a hostile
    // becomes the player's prisoner and stays one, then is none; an unknown status is refused.
    const roofCell = await call(port, 'find_cell', { x: cell.x - 10, z: cell.z - 6, radius: 20 });
    const roofed = await call(port, 'set_roof', { x: roofCell.x, z: roofCell.z, roof: 'RoofRockThick', radius: 1.5 });
    assert.equal(roofed.count, 9, JSON.stringify(roofed));
    assert.ok(roofed.cells.every((c) => c.roof === 'RoofRockThick' && c.thick === true), JSON.stringify(roofed));
    assert.equal((await call(port, 'cell_info', roofCell)).roofed, true);
    const unroofed = await call(port, 'set_roof', { x: roofCell.x, z: roofCell.z, roof: 'none', radius: 1.5 });
    assert.ok(unroofed.cells.every((c) => c.roof === null && c.thick === false), JSON.stringify(unroofed));
    assert.equal((await call(port, 'cell_info', roofCell)).roofed, false);
    const badRoof = await raw(port, 'set_roof', { x: roofCell.x, z: roofCell.z, roof: 'NoSuchRoof' });
    assert.equal(badRoof.ok, false);
    assert.match(badRoof.error, /RoofDef/);
    const captive = await call(port, 'spawn_pawn', { kindDef: TARGET_KIND, faction: 'hostile', x: roofCell.x, z: roofCell.z });
    const prisoner = await call(port, 'set_guest_status', { id: captive.id, status: 'Prisoner' });
    assert.equal(prisoner.isPrisoner, true, JSON.stringify(prisoner));
    assert.ok(prisoner.hostFaction, JSON.stringify(prisoner));
    await call(port, 'tick', { n: 60 });
    assert.equal((await call(port, 'read_object', { root: `thing:${captive.id}`, path: 'IsPrisoner' })).value, true);
    const freed = await call(port, 'set_guest_status', { id: captive.id, status: 'none' });
    assert.equal(freed.isPrisoner, false, JSON.stringify(freed));
    const badStatus = await raw(port, 'set_guest_status', { id: captive.id, status: 'Emperor' });
    assert.equal(badStatus.ok, false);
    assert.match(badStatus.error, /unknown status/);
    await call(port, 'destroy_thing', { id: captive.id });

    await call(port, 'telemetry_stop').catch(() => {});
    await call(port, 'telemetry_start', { runId: `action_commands_${name}_${Date.now()}` });

    // ---- launch_projectile: a projectile flies to a cell 10 away and impacts near it: a kernel projectile within 2
    // cells (Standalone); Combat Extended's own ProjectileCE (launched since 2026-12-06 through its own Launch and flat
    // solution) within 4.5 cells, its last step of flight may overshoot the cell (CE mode).
    // Across the clear area found above (the turret is spawned there afterwards): the flight is clear of buildings.
    const from = { x: cell.x - 4, z: cell.z };
    const to = { x: cell.x + 6, z: cell.z };
    const launched = {};
    for (const def of PROJECTILES) {
      const r = await raw(port, 'launch_projectile', { def, x: from.x, z: from.z, tx: to.x, tz: to.z });
      assert.equal(r.ok, true, `${def}: ${JSON.stringify(r)}`);
      if (name === 'ce') assert.match(r.result.class, /^(CombatExtended|AbsolutelyMoreCannons)\./, `${def} in CE mode: ${JSON.stringify(r.result)}`);
      const projId = r.result.id;
      const impact = await tickUntil(port, 600, 15, async () => {
        const ev = await call(port, 'events', { type: 'impact', id: projId });
        return ev.events[0];
      }, `impact of ${def}`);
      const at = { x: impact.x, z: impact.z };
      const near = name === 'ce' ? 4.5 : 2;
      assert.ok(dist(at, { x: to.x + 0.5, z: to.z + 0.5 }) <= near, `${def} impact within ${near} of (${to.x}, ${to.z}): ${JSON.stringify(impact)}`);
      launched[def] = `${at.x.toFixed(1)},${at.z.toFixed(1)}`;
    }
    // ---- a turret fires at a held hostile 12 cells away (with a clear line): the launch event's target_id is the pawn's id, and the
    // burst throws flecks.
    // The line east of the clear area is made clear first (a random quicktest map can have rock or water on every line
    // 12 cells out; AMC docs/TODO.md 103): a 10x5 strip from 5 to 14 cells east, outside the 9x9 area, cleared of things
    // and roofs and laid with Concrete (pawns kept). cellInSight then still checks the line it takes.
    await call(port, 'clear_area', { x: cell.x + 5, z: cell.z - 2, w: 10, h: 5, terrain: 'Concrete' });
    const turret = await call(port, 'spawn_thing', { defName: TURRET, x: cell.x, z: cell.z, faction: 'player', power: true });
    await call(port, 'turret_ammo', { id: turret.id });
    await call(port, 'turret_fcs', { id: turret.id });
    const targetCell = await cellInSight(port, cell);
    const target = await spawnHeld(port, targetCell.x, targetCell.z, 3000);
    let shot;
    try {
      shot = await tickUntil(port, 1500, 30, async () => {
        const ev = await call(port, 'events', { type: 'launch', limit: 500 });
        return ev.events.find((e) => e.other_id === turret.id);
      }, 'launch by the turret');
    } catch (e) {
      // Diagnose a no-launch: the turret's state, the target's, and the cells on the line between them.
      const tq = (await call(port, 'query_things', { id: turret.id, deep: true })).things[0];
      const pq = await pawnOf(port, target.id);
      const line = [];
      const n = Math.max(Math.abs(target.x - cell.x), Math.abs(target.z - cell.z));
      for (let i = 1; i < n; i++) line.push((await call(port, 'cell_info', { x: Math.round(cell.x + ((target.x - cell.x) * i) / n), z: Math.round(cell.z + ((target.z - cell.z) * i) / n) })).things.map((t) => t.def).join('+') || '.');
      const tl = await call(port, 'turret_timeline', { id: turret.id, limit: 20 });
      throw new Error(`${e.message}\nturret ${JSON.stringify(tq?.turret)} inspect ${JSON.stringify(tq?.inspect)}\ntarget ${JSON.stringify(pq)}\nline ${line.join(' ')}\ntimeline ${JSON.stringify(tl.timeline)}`);
    }
    assert.equal(shot.target_id, target.id, `launch target_id names the pawn: ${JSON.stringify(shot)}`);
    // The pawn may already be dead here; the launch's target cell says where it stood when shot at.
    assert.deepEqual({ x: shot.tx, z: shot.tz }, { x: target.x, z: target.z }, `the held target stood on its cell: ${JSON.stringify(shot)}`);
    await call(port, 'tick', { n: 60 });
    // Flecks from the turret's first shot on (the launched projectiles above threw their own earlier).
    const flecks = (await call(port, 'telemetry_sql', { sql: `SELECT detail, COUNT(*) n FROM events WHERE type='fleck' AND tick >= ${shot.tick} GROUP BY detail ORDER BY n DESC` })).rows;
    assert.ok(flecks.length >= 1, 'fleck events after the burst began');
    assert.ok(flecks.every((r) => typeof r.detail === 'string' && r.detail.length > 0), `fleck detail is the def name: ${JSON.stringify(flecks)}`);
    const fleckSummary = flecks.map((r) => `${r.detail}:${r.n}`).join(',');
    const otherTypes = await call(port, 'telemetry_sql', { sql: "SELECT type, COUNT(*) n, SUM(target_id IS NULL) nulls FROM events WHERE type <> 'launch' GROUP BY type" });
    for (const r of otherTypes.rows) assert.equal(r.n, r.nulls, `target_id is NULL on ${r.type} events`);

    await call(port, 'telemetry_stop');

    // ---- damage_thing: Bomb damage of 50 on the turret, reduced by the building's factors only; ignite_thing.
    const bomb = (await call(port, 'def_dump', { defName: 'Bomb', type: 'DamageDef' })).tree;
    const tdef = (await call(port, 'def_dump', { defName: TURRET })).tree;
    let amount = 50;
    for (const m of tdef.damageMultipliers ?? []) if (m.damageDef === 'DamageDef:Bomb') amount = Math.round(amount * m.multiplier);
    let expected = amount * (bomb.buildingDamageFactor ?? 1);
    expected *= tdef.passability === 'Impassable' ? (bomb.buildingDamageFactorImpassable ?? 1) : (bomb.buildingDamageFactorPassable ?? 1);
    assert.ok(!bomb.scaleDamageToBuildingsBasedOnFlammability, 'Bomb does not scale by flammability (the expectation ignores it)');
    // An empty magazine cannot cook off (AMC's CompTurretAmmoCookOff rolls only with rounds loaded): with rounds left
    // after the burst, the Bomb hit could destroy the turret by a cook-off (AMC docs/TODO.md 54). This tests damage_thing.
    const emptied = await call(port, 'turret_ammo', { id: turret.id, count: 0 });
    assert.equal(emptied.ammo?.magCount, 0, `magazine emptied before the hit: ${JSON.stringify(emptied)}`);
    const dmg = await call(port, 'damage_thing', { id: turret.id, def: 'Bomb', amount: 50 });
    assert.equal(dmg.absorbed, false, JSON.stringify(dmg));
    assert.equal(dmg.destroyed, false, JSON.stringify(dmg));
    assert.ok(dmg.hpAfter < dmg.hpBefore, JSON.stringify(dmg));
    const lost = dmg.hpBefore - dmg.hpAfter;
    assert.ok(lost === Math.floor(expected) || lost === Math.ceil(expected), `lost ${lost}, expected ${expected} (rounded either way): ${JSON.stringify(dmg)}`);
    const badDef = await raw(port, 'damage_thing', { id: turret.id, def: 'NoSuchDamage', amount: 5 });
    assert.equal(badDef.ok, false);
    const fire = await call(port, 'ignite_thing', { id: turret.id });
    assert.equal(fire.burning, true, JSON.stringify(fire));

    // Nothing above logs an error; warnings are printed for a look.
    const firstLine = (e) => e.text.split('\n')[0].slice(0, 300);
    const errors = (await call(port, 'log', { since: cursor, level: 'error', limit: 50 })).entries.map(firstLine);
    assert.deepEqual(errors, [], `errors logged: ${JSON.stringify(errors)}`);
    const warnings = (await call(port, 'log', { since: cursor, level: 'warning', limit: 50 })).entries.map(firstLine);
    if (warnings.length) console.log(`warnings (${name}): ${JSON.stringify(warnings)}`);

    // ---- a hold of an earlier game does nothing in the next one: a pawn held for 100 ticks, then a new quicktest game
    // ticked past the tick the hold would have ended at logs no error (the old pawn's hold is dropped; its job is never
    // ended in the new game, where its faction has no relations).
    const staleCell = await call(port, 'find_cell', { x: cell.x - 10, z: cell.z + 6, radius: 20 });
    const stale = await call(port, 'spawn_pawn', { kindDef: TARGET_KIND, faction: 'hostile', x: staleCell.x, z: staleCell.z });
    const staleHold = await call(port, 'pawn_hold', { id: stale.id, ticks: 100 });
    assert.equal(staleHold.held, true, JSON.stringify(staleHold));
    await call(port, 'new_quicktest_game');
    for (let i = 0; i < 240; i++) {
      await new Promise((r) => setTimeout(r, 500));
      const s = await raw(port, 'status', {}).catch(() => null);
      if (s?.ok && s.result.programState === 'Playing' && !s.result.anyLongEvent) break;
    }
    const staleCursor = (await call(port, 'status')).logCount;
    const newGameTick = (await call(port, 'status')).ticksGame;
    await call(port, 'tick', { n: Math.max(0, staleHold.untilTick - newGameTick) + 300 });
    const staleErrors = (await call(port, 'log', { since: staleCursor, level: 'error', limit: 50 })).entries.map(firstLine);
    assert.deepEqual(staleErrors, [], `errors after a new game outlived an old hold: ${JSON.stringify(staleErrors)}`);

    console.log(`PASS action_commands ${name} (held ${held.id} at ${held.x},${held.z}; shot target ${shot.target_id}; flecks ${fleckSummary}; impacts ${JSON.stringify(launched)}; Bomb 50 -> ${lost}; fire ${fire.how})`);
  } finally { await quit(savedata); }
}

const only = process.argv[2];
for (const name of only ? [only] : Object.keys(MODES)) await run(name);

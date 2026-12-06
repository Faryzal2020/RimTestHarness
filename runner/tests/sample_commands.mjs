import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

// tick_sample and damage events, in both AMC backends. A loaded Turret_U20mmFlak38_Base on a cleared rectangle fires
// at held hostiles 15 cells away (four: without Combat Extended one hit kills a pawn, and the turret needs a next target
// to keep firing): one tick_sample call ticks until the third launch, reading the turret's magazine after every tick
// (rows only when it changes) and returning the launch events. A second call whose until is never met stops at
// maxTicks. damage_thing on a pawn with a telemetry run open raises one damage event with its amount and def. A
// Turret_U20mmSPzMarder_Base's bullets (APDS) and explosive shells (HE) that hit raise damage events naming it.
// Every section runs and reports; the test fails at the end if any section failed.
// Optional argument: standalone | ce (default: both, one game after the other).
const MODES = {
  standalone: { mods: [MODS.CORE, MODS.HARMONY, MODS.AMC, MODS.HARNESS], extra: '-AmcStandalone', backend: 'Standalone' },
  ce: { mods: [MODS.CORE, MODS.HARMONY, MODS.CE, MODS.AMC, MODS.HARNESS], extra: '', backend: 'CE' },
};
const TURRET = 'Turret_U20mmFlak38_Base';
const RECT = { x: 100, z: 100, w: 40, h: 21 };
const TURRET_CELL = { x: RECT.x + 8, z: RECT.z + 10 };
const TARGET_CELLS = [-3, -1, 1, 3].map((dz) => ({ x: TURRET_CELL.x + 15, z: TURRET_CELL.z + dz }));
const GUN = 'Turret_U20mmSPzMarder_Base';
// The magazine's path on the turret thing: Building_TurretGunCE.CompAmmo (CE's, and the AMC Standalone kernel's).
const MAG_PATH = 'CompAmmo.CurMagCount';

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

/** Fields of a damage event's detail: def|victim=..|before=..|outcome=..|downed=..|killed=..|destroyed=.. */
function damageDetail(detail) {
  const [def, ...kv] = detail.split('|');
  const o = { def };
  for (const p of kv) { const i = p.indexOf('='); o[p.slice(0, i)] = p.slice(i + 1); }
  return o;
}

async function run(name) {
  const mode = MODES[name];
  const savedata = runDir(`sample_commands_${name}`);
  const { port } = await launch({ mods: mode.mods, savedata, quicktest: false, wait: 'menu', extra: mode.extra });
  const results = [];
  const section = async (title, fn) => {
    try { const note = await fn(); results.push({ title, pass: true, note }); console.log(`  ok   ${name} ${title}${note ? ` (${note})` : ''}`); }
    catch (e) { results.push({ title, pass: false, error: e.message }); console.log(`  FAIL ${name} ${title}: ${e.message}`); }
  };
  let cursor = 0;
  try {
    await call(port, 'new_quicktest_game');
    await firstPlayable(port);
    assert.equal((await call(port, 'status')).backend, mode.backend);
    cursor = (await call(port, 'status')).logCount;
    await call(port, 'set_debug', { field: 'unlimitedPower', value: true });
    await call(port, 'set_debug', { field: 'enableStoryteller', value: false });
    await call(port, 'clear_area', { ...RECT, terrain: 'Concrete', keepPawns: false });
    const turret = await call(port, 'spawn_thing', { defName: TURRET, ...TURRET_CELL, faction: 'player', power: true });
    await call(port, 'turret_ammo', { id: turret.id });
    await call(port, 'turret_fcs', { id: turret.id });
    const hold = async (c) => {
      const p = await call(port, 'spawn_pawn', { kindDef: 'Drifter', faction: 'hostile', ...c, radius: 1 });
      assert.equal((await call(port, 'pawn_hold', { id: p.id, ticks: 8000 })).held, true);
      return p;
    };
    const targets = [];
    for (const c of TARGET_CELLS) targets.push(await hold(c));
    const read = [{ as: 'mag', root: `thing:${turret.id}`, path: MAG_PATH }];
    let mag0 = null;

    await section(`the magazine reads at thing:<turret>.${MAG_PATH}`, async () => {
      const r = await call(port, 'read_object', { root: `thing:${turret.id}`, path: MAG_PATH });
      assert.equal(typeof r.value, 'number', JSON.stringify(r));
      assert.ok(r.value > 3, `a full magazine: ${JSON.stringify(r)}`);
      mag0 = r.value;
      return `mag ${mag0}, type ${r.type}`;
    });

    await call(port, 'telemetry_start', { runId: `sample_commands_${name}_${Date.now()}` });

    let first = null;
    await section('tick_sample until the third launch', async () => {
      const start = (await call(port, 'status')).ticksGame;
      const r = await call(port, 'tick_sample', { maxTicks: 2000, read, events: ['launch'], until: { event: 'launch', count: 3 } });
      first = r;
      assert.equal(r.stoppedBy, 'until', JSON.stringify({ ...r, rows: r.rows.slice(0, 10) }));
      assert.equal(r.events.length, 3, `exactly 3 launch events: ${JSON.stringify(r.events)}`);
      assert.ok(r.events.every((e) => e.type === 'launch' && e.other_id === turret.id), JSON.stringify(r.events));
      assert.equal(r.ticked, r.events[2].tick - start, `ticked ${r.ticked}, third launch at ${r.events[2].tick}, start ${start}`);
      assert.equal((await call(port, 'status')).ticksGame, start + r.ticked, 'the game stands at the start tick plus ticked');
      // Rows: the start values, then one row per change; the magazine falls by one per launch, in the launch's tick.
      assert.deepEqual(r.rows[0], { tick: start, mag: mag0 }, `the first row is the start: ${JSON.stringify(r.rows[0])}`);
      const changes = r.rows.slice(1);
      assert.deepEqual(changes.map((row) => row.mag), [mag0 - 1, mag0 - 2, mag0 - 3], `mag rows: ${JSON.stringify(r.rows)}`);
      assert.deepEqual(changes.map((row) => row.tick), r.events.map((e) => e.tick), `each magazine row is in a launch's tick: rows ${JSON.stringify(r.rows)}, launches ${r.events.map((e) => e.tick)}`);
      assert.equal(r.truncated, false);
      return `start ${start}, launches at ${r.events.map((e) => e.tick).join(',')}, ticked ${r.ticked}, mag ${mag0} -> ${mag0 - 3}`;
    });

    await section('tick_sample until a value never reached stops at maxTicks', async () => {
      const start = (await call(port, 'status')).ticksGame;
      const r = await call(port, 'tick_sample', { maxTicks: 300, read, until: { as: 'mag', equals: -1 } });
      assert.equal(r.stoppedBy, 'maxTicks', JSON.stringify(r));
      assert.equal(r.ticked, 300);
      assert.equal((await call(port, 'status')).ticksGame, start + 300);
      assert.deepEqual(r.events, []);
      assert.equal(r.rows[0].tick, start);
      return `${r.rows.length} rows, last mag ${r.rows[r.rows.length - 1].mag}`;
    });

    await section('tick_sample until atLeast, and its refusals', async () => {
      const start = (await call(port, 'status')).ticksGame;
      const r = await call(port, 'tick_sample', { maxTicks: 50, read: [{ as: 't', root: 'static:Verse.Find', path: 'TickManager.TicksGame' }], until: { as: 't', atLeast: start + 7 } });
      assert.deepEqual([r.stoppedBy, r.ticked], ['until', 7], JSON.stringify(r));
      assert.equal(r.rows.length, 8, 'a row for the start and for each of the 7 ticks');
      for (const [args, re] of [
        [{ read, until: { as: 'mag', equals: 1 } }, /maxTicks/],
        [{ maxTicks: 5, read, until: { as: 'nope', equals: 1 } }, /nope/],
        [{ maxTicks: 5, read: [{ as: 'x', root: `thing:${turret.id}`, path: 'NoSuchMember' }] }, /NoSuchMember/],
        [{ maxTicks: 5, events: ['no_such_type'] }, /no_such_type/],
      ]) {
        const bad = await raw(port, 'tick_sample', args);
        assert.equal(bad.ok, false, JSON.stringify({ args, bad }));
        assert.match(bad.error, re);
      }
      assert.equal((await call(port, 'status')).ticksGame, start + 7, 'a refused call ticks nothing');
    });

    await section('damage_thing on a pawn raises one damage event', async () => {
      const victim = await call(port, 'spawn_pawn', { kindDef: 'Drifter', faction: 'hostile', x: TURRET_CELL.x - 5, z: TURRET_CELL.z + 6, radius: 2 });
      const before = (await call(port, 'events', { type: 'damage', limit: 5000 })).next;
      const dmg = await call(port, 'damage_thing', { id: victim.id, def: 'Blunt', amount: 7, armorPenetration: 0.1, instigatorId: turret.id });
      const ev = (await call(port, 'events', { type: 'damage', id: victim.id, since: before })).events;
      assert.equal(ev.length, 1, `one damage event on the pawn: ${JSON.stringify(ev)}`);
      const e = ev[0];
      const d = damageDetail(e.detail);
      assert.equal(d.def, 'Blunt', e.detail);
      assert.equal(Number(d.before), 7, e.detail);
      assert.equal(e.other_id, turret.id, 'other_id is the instigator');
      assert.ok(Math.abs(e.f1 - dmg.totalDamageDealt) < 1e-4, `f1 ${e.f1} is the amount dealt, ${dmg.totalDamageDealt}`);
      assert.ok(Math.abs(e.f2 - 0.1) < 1e-4, `f2 ${e.f2} is the armour penetration`);
      if (name === 'ce') assert.equal(d.outcome, 'null', `no three-way outcome with CE: ${e.detail}`);
      else assert.ok(['deflected', 'halved', 'full'].includes(d.outcome), e.detail);
      assert.ok(['true', 'false'].includes(d.downed) && ['true', 'false'].includes(d.killed), e.detail);
      assert.equal(d.killed, String(dmg.dead), e.detail);
      return `${e.detail}, dealt ${e.f1}`;
    });

    await section("the Flak38's hits that did damage raised damage events", async () => {
      // A hit that does no damage calls no TakeDamage, so it raises no damage event: count the targets that were hurt.
      const ids = targets.map((t) => t.id).join(',');
      const impacts = (await call(port, 'telemetry_sql', { sql: `SELECT COUNT(*) n FROM events WHERE type='impact' AND other_id IN (${ids})` })).rows[0].n;
      const hits = (await call(port, 'telemetry_sql', { sql: `SELECT id, other_id, f1, detail FROM events WHERE type='damage' AND id IN (${ids})` })).rows;
      let hurt = 0;
      for (const t of targets) {
        const q = (await call(port, 'query_things', { id: t.id })).things[0];
        if (!q || q.pawn.dead || q.pawn.health < 1) hurt++;
      }
      if (hurt > 0) assert.ok(hits.length >= 1, `${hurt} targets hurt, no damage event`);
      assert.ok(hits.every((h) => h.other_id === turret.id), JSON.stringify(hits));
      return `${impacts} impacts on the targets, ${hurt} hurt, ${hits.length} damage events: ${hits.map((h) => `${damageDetail(h.detail).def}:${h.f1.toFixed(1)}/${damageDetail(h.detail).outcome}`).join(', ')}`;
    });

    for (const [ammoDef, damageDef] of [['Ammo_20x139mm_APDS', 'Bullet'], ['Ammo_20x139mm_HE', 'Bomb']]) {
      await section(`${GUN} ${ammoDef}: its hits raise ${damageDef} damage events naming it`, async () => {
        for (const t of targets) await call(port, 'destroy_thing', { id: t.id }).catch(() => {});
        targets.length = 0;
        for (const c of TARGET_CELLS.slice(1, 3)) targets.push(await hold(c));
        const gun = await call(port, 'spawn_thing', { defName: GUN, x: TURRET_CELL.x, z: TURRET_CELL.z - 7, faction: 'player', power: true });
        await call(port, 'turret_ammo', { id: gun.id, ammoDef });
        await call(port, 'turret_fcs', { id: gun.id });
        await call(port, 'destroy_thing', { id: turret.id }).catch(() => {});
        const r = await call(port, 'tick_sample', { maxTicks: 1500, events: ['launch', 'impact', 'damage'], until: { event: 'impact', count: 6 } });
        await call(port, 'destroy_thing', { id: gun.id });
        const launches = r.events.filter((e) => e.type === 'launch' && e.other_id === gun.id);
        const ids = new Set(targets.map((t) => t.id));
        const onPawns = r.events.filter((e) => e.type === 'impact' && ids.has(e.other_id));
        const dmg = r.events.filter((e) => e.type === 'damage' && e.other_id === gun.id);
        assert.ok(launches.length >= 1, `the gun fired: ${JSON.stringify({ stoppedBy: r.stoppedBy, ticked: r.ticked })}`);
        assert.ok(dmg.length >= 1, `damage events naming the gun: ${JSON.stringify(r.events.filter((e) => e.type !== 'launch').slice(0, 20))}`);
        assert.ok(dmg.some((e) => damageDetail(e.detail).def === damageDef), JSON.stringify(dmg));
        if (name === 'ce') assert.ok(dmg.every((e) => damageDetail(e.detail).outcome === 'null'), JSON.stringify(dmg));
        return `${launches.length} launches, ${onPawns.length} impacts on the targets, ${dmg.length} damage events: ${dmg.slice(0, 8).map((e) => `${damageDetail(e.detail).def}@${damageDetail(e.detail).victim}:${e.f1.toFixed(1)}/${damageDetail(e.detail).outcome}`).join(', ')}`;
      });
    }

    await section('no damage event without a telemetry run; events need one', async () => {
      await call(port, 'telemetry_stop');
      const victim = await call(port, 'spawn_pawn', { kindDef: 'Drifter', faction: 'hostile', x: TURRET_CELL.x - 5, z: TURRET_CELL.z - 6, radius: 2 });
      await call(port, 'damage_thing', { id: victim.id, def: 'Blunt', amount: 3 });
      await call(port, 'telemetry_start', { runId: `sample_commands_${name}_b_${Date.now()}` });
      assert.equal((await call(port, 'events', { type: 'damage' })).count, 0);
      await call(port, 'telemetry_stop');
      const bad = await raw(port, 'tick_sample', { maxTicks: 5, events: ['launch'] });
      assert.equal(bad.ok, false, JSON.stringify(bad));
      assert.match(bad.error, /no telemetry run open/);
    });

    await section('no error logged', async () => {
      const errors = (await call(port, 'log', { since: cursor, level: 'error', limit: 50 })).entries.map((e) => e.text.split('\n')[0].slice(0, 300));
      assert.deepEqual(errors, [], `errors logged: ${JSON.stringify(errors)}`);
    });
  } finally { await quit(savedata); }
  const failed = results.filter((r) => !r.pass);
  console.log(`${failed.length ? 'FAIL' : 'PASS'} sample_commands ${name} (${results.length - failed.length}/${results.length} sections)`);
  return failed.length === 0;
}

const only = process.argv[2];
let allPass = true;
for (const name of only ? [only] : Object.keys(MODES)) allPass = (await run(name)) && allPass;
process.exit(allPass ? 0 : 1);

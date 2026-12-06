import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

// cookoff_chance events: AMC's CompProperties_TurretAmmoCookOff.GetCookOffChance, called by its turret comp's
// PostPostApplyDamage, writes one event per call (id = the turret, other_id = the instigator, f1 = the chance it returned,
// f2 = the hit's DamageInfo.ArmorPenetrationInt, detail = damageDef|amount=|dealt=|ammo=|hp=|lethal=).
// On a cleared rectangle a player Turret_U20mmFlak38_Base with a full magazine:
//   - at full hit points a damage_thing Bullet hit (the comp returns before asking for a chance): no event;
//   - at 40% of its hit points (under every threshold) a Bullet hit of armour penetration 0.5: one event, on the turret,
//     f2 0.5, f1 within 0-1, detail naming Bullet;
//   - a Flame hit at 40%: one event naming Flame with a chance above 0.
// Optional argument: standalone | ce (default: both, one game after the other).
const MODES = {
  standalone: { mods: [MODS.CORE, MODS.HARMONY, MODS.AMC, MODS.HARNESS], extra: '-AmcStandalone', backend: 'Standalone' },
  ce: { mods: [MODS.CORE, MODS.HARMONY, MODS.CE, MODS.AMC, MODS.HARNESS], extra: '', backend: 'CE' },
};
const RECT = { x: 100, z: 100, w: 20, h: 20 };
const TURRET = 'Turret_U20mmFlak38_Base';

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
  const savedata = runDir(`cookoff_events_${name}`);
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
    const t = await call(port, 'spawn_thing', { defName: TURRET, x: RECT.x + 10, z: RECT.z + 10, faction: 'player' });
    const ammo = await call(port, 'turret_ammo', { id: t.id });
    const max = (await call(port, 'read_object', { root: `thing:${t.id}`, path: 'MaxHitPoints' })).value;
    const events = async () => (await call(port, 'events', { type: 'cookoff_chance' })).events;
    await call(port, 'telemetry_start', { runId: `cookoff_events_${name}` });

    await section('no event while the turret is above its threshold', async () => {
      await call(port, 'damage_thing', { id: t.id, def: 'Bullet', amount: 1, armorPenetration: 0.5 });
      assert.equal((await events()).length, 0);
      return `magazine ${ammo.ammo?.magCount}`;
    });
    await section('a Bullet hit under the threshold writes one event', async () => {
      await call(port, 'set_member', { root: `thing:${t.id}`, path: 'HitPoints', value: Math.round(max * 0.4) });
      // 10, not 1: AMC's turrets take half a bullet's damage, and a hit that deals none asks for no chance.
      await call(port, 'damage_thing', { id: t.id, def: 'Bullet', amount: 10, armorPenetration: 0.5 });
      const ev = await events();
      assert.equal(ev.length, 1, JSON.stringify(ev));
      const e = ev[0];
      assert.equal(e.id, t.id);
      assert.ok(Math.abs(e.f2 - 0.5) < 1e-6, `f2 ${e.f2}`);
      assert.ok(e.f1 >= 0 && e.f1 <= 1, `f1 ${e.f1}`);
      assert.ok(String(e.detail).startsWith('Bullet|'), e.detail);
      return `chance ${e.f1}, ${e.detail}`;
    });
    await section('a Flame hit under the threshold writes one event with a chance above 0', async () => {
      await call(port, 'set_member', { root: `thing:${t.id}`, path: 'HitPoints', value: Math.round(max * 0.4) });
      const before = (await events()).length;
      const d = await call(port, 'damage_thing', { id: t.id, def: 'Flame', amount: 10 });
      const ev = (await events()).slice(before);
      assert.equal(ev.length, 1, `${JSON.stringify(ev)} after ${JSON.stringify(d)}`);
      assert.ok(String(ev[0].detail).startsWith('Flame|'), ev[0].detail);
      assert.ok(ev[0].f1 > 0, `f1 ${ev[0].f1}`);
      return `chance ${ev[0].f1}`;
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
  console.log(`cookoff_events: ${n}`);
  const r = await run(n);
  failed += r.filter((x) => !x.pass).length;
}
if (failed) { console.log(`cookoff_events: ${failed} section(s) failed`); process.exit(1); }
console.log('cookoff_events: all sections passed');

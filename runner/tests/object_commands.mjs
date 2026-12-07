import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

// Reading tools, in both AMC backends: query_things deep expands collections and adds the gun's comps; read_object
// (members of any visibility, [i], Name() methods, a static call with a thing argument), set_member, things_near.
// Optional argument: standalone | ce (default: both, one game after the other).
const MODES = {
  standalone: { mods: [MODS.CORE, MODS.HARMONY, MODS.AMC, MODS.HARNESS], extra: '-AmcStandalone', backend: 'Standalone' },
  ce: { mods: [MODS.CORE, MODS.HARMONY, MODS.CE, MODS.AMC, MODS.HARNESS], extra: '', backend: 'CE' },
};
const TURRET = 'Turret_U20mmFlak38_Base';

async function raw(port, cmd, args) {
  const res = await fetch(`http://127.0.0.1:${port}/${cmd}`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(args) });
  return res.json();
}
/** The value of the first key matching re (compState keys keep the declaring member's casing, which differs by backend). */
const keyed = (obj, re) => Object.entries(obj ?? {}).find(([k]) => re.test(k));

async function run(name) {
  const mode = MODES[name];
  const savedata = runDir(`object_commands_${name}`);
  const { port } = await launch({ mods: mode.mods, savedata, quicktest: true, wait: 'playing', extra: mode.extra });
  try {
    assert.equal((await call(port, 'status')).backend, mode.backend);
    // A wide search: near the first colonist a quicktest map may have no 9x9 clear area within the default 20 cells.
    const cell = await call(port, 'find_cell', { clearRadius: 4, radius: 50 });
    const turret = await call(port, 'spawn_thing', { defName: TURRET, x: cell.x, z: cell.z, faction: 'player', power: true });
    const id = turret.id;
    await call(port, 'turret_ammo', { id });

    // query_things deep: a collection in compState is {count, items}; the gun's comps are in gunCompState.
    const q = (await call(port, 'query_things', { id, deep: true })).things[0];
    const recoil = q.compState?.CompTurretBarrel?.barrelRecoilTicksRemaining;
    assert.ok(recoil && typeof recoil === 'object' && !Array.isArray(recoil), `recoil array as {count, items}: ${JSON.stringify(recoil)}`);
    assert.ok(recoil.count >= 1, `count >= 1: ${recoil.count}`);
    assert.equal(recoil.items.length, Math.min(recoil.count, 32));
    assert.ok(recoil.items.every((n) => typeof n === 'number'), `items are numbers: ${JSON.stringify(recoil.items)}`);
    assert.equal(typeof q.compState.CompTurretBarrel.firingTicksRemaining, 'number', 'scalars print as before');
    const fireModes = keyed(q.gunCompState, /FireModes/);
    assert.ok(fireModes, `gunCompState has a fire-modes comp: ${Object.keys(q.gunCompState ?? {})}`);
    assert.ok(keyed(fireModes[1], /^currentFireMode$/i), `fire-modes comp has currentFireMode: ${JSON.stringify(fireModes[1])}`);
    assert.ok(q.turret && q.turret.ammo, 'existing turret block unchanged');

    // read_object: a comp's field, a path through a property to a protected field, a bad path.
    const comp = `comp:${id}:CompTurretPrioritizeClosest`;
    const pc = await call(port, 'read_object', { root: comp, path: 'prioritizeClosestEnabled' });
    assert.equal(typeof pc.value, 'boolean', JSON.stringify(pc));
    const burst = await call(port, 'read_object', { root: `thing:${id}`, path: 'AttackVerb.burstShotsLeft' });
    assert.equal(typeof burst.value, 'number', JSON.stringify(burst));
    const bad = await raw(port, 'read_object', { root: `thing:${id}`, path: 'AttackVerb.noSuchMember.x' });
    assert.equal(bad.ok, false);
    assert.match(bad.error, /'noSuchMember'/);
    // A final Name() segment calls a zero-argument method; call + arg calls a static method with one thing.
    const loadId = await call(port, 'read_object', { root: `thing:${id}`, path: 'GetUniqueLoadID()' });
    assert.equal(loadId.value, `Thing_${TURRET}${id}`);
    const noFcs = await call(port, 'read_object', { call: 'AbsolutelyMoreCannons.TurretStatusOverlayDrawer.ShouldShowNoFcs', arg: `thing:${id}` });
    assert.equal(noFcs.value, true, `a powered turret without an FCS shows NO_FCS: ${JSON.stringify(noFcs)}`);
    const ticks = await call(port, 'read_object', { root: 'static:Verse.Find', path: 'TickManager.TicksGame' });
    assert.equal(typeof ticks.value, 'number', JSON.stringify(ticks));
    const recoil0 = await call(port, 'read_object', { root: `comp:${id}:CompTurretBarrel`, path: 'barrelRecoilTicksRemaining[0]' });
    assert.equal(recoil0.value, recoil.items[0]);

    // Every set_member below is read back: pause first, so no game tick runs between a set and its read. (A fresh
    // game runs in real time between harness calls until paused; this turret has no FCS item, so it is inactive and
    // its tick clears the target set below: with CE that read failed every time on 2026-12-05.)
    await call(port, 'pause');
    // set_member flips the bool and returns old and new; read_object sees it.
    const set = await call(port, 'set_member', { root: comp, path: 'prioritizeClosestEnabled', value: !pc.value });
    assert.equal(set.old, pc.value);
    assert.equal(set.new, !pc.value);
    assert.equal((await call(port, 'read_object', { root: comp, path: 'prioritizeClosestEnabled' })).value, !pc.value);
    // Without a value key nothing is written (not a silent null).
    const noValue = await raw(port, 'set_member', { root: comp, path: 'prioritizeClosestEnabled' });
    assert.equal(noValue.ok, false);
    assert.match(noValue.error, /value is required/);

    // set_member sets a LocalTargetInfo from thing:<id>, and clears it with "invalid": the turret's current target
    // (vanilla's protected currentTargetInt without CE, CE's public field with it) reads back through CurrentTarget.
    const drifter = await call(port, 'spawn_pawn', { kindDef: 'Drifter', faction: 'hostile', x: cell.x + 6, z: cell.z });
    const setTarget = await call(port, 'set_member', { root: `thing:${id}`, path: 'currentTargetInt', value: `thing:${drifter.id}` });
    assert.match(String(setTarget.type), /LocalTargetInfo/, JSON.stringify(setTarget));
    assert.equal((await call(port, 'read_object', { root: `thing:${id}`, path: 'CurrentTarget.Thing.thingIDNumber' })).value, drifter.id);
    await call(port, 'set_member', { root: `thing:${id}`, path: 'currentTargetInt', value: 'invalid' });
    assert.equal((await call(port, 'read_object', { root: `thing:${id}`, path: 'CurrentTarget.IsValid' })).value, false);
    const badTarget = await raw(port, 'set_member', { root: `thing:${id}`, path: 'currentTargetInt', value: true });
    assert.equal(badTarget.ok, false);

    // set_member sets a List<T> from a JSON array (a new list, elements converted to T); an array on a member that is
    // not a list is refused. The barrel extension is the def's: its numbers are put back and checked.
    const barrel = `comp:${id}:CompTurretBarrel`;
    const counts = (await call(port, 'read_object', { root: barrel, path: 'Extension.selectableBurstCounts' })).value;
    assert.ok(Array.isArray(counts) && counts.length > 0, `the Flak 38 has selectable burst counts: ${JSON.stringify(counts)}`);
    await call(port, 'set_member', { root: barrel, path: 'Extension.selectableBurstCounts', value: [] });
    assert.deepEqual((await call(port, 'read_object', { root: barrel, path: 'Extension.selectableBurstCounts' })).value, []);
    assert.equal((await call(port, 'read_object', { root: barrel, path: 'GetCurrentBurstCount()' })).value, -1);
    await call(port, 'set_member', { root: barrel, path: 'Extension.selectableBurstCounts', value: counts });
    assert.deepEqual((await call(port, 'read_object', { root: barrel, path: 'Extension.selectableBurstCounts' })).value, counts);
    const badList = await raw(port, 'set_member', { root: comp, path: 'prioritizeClosestEnabled', value: [true] });
    assert.equal(badList.ok, false);
    assert.match(badList.error, /List<T>/);

    // set_member takes a value from another object: {from: {root, path}}, also as a list element, assigns the object
    // read there (the same reference). The turret def's mod extensions: a new list of its last extension and its first
    // (the test's game is thrown away after it).
    const extCount = (await call(port, 'read_object', { root: `thing:${id}`, path: 'def.modExtensions.Count' })).value;
    assert.ok(extCount >= 2, `the turret def has at least two mod extensions: ${extCount}`);
    const extClass = async (i) => (await call(port, 'read_object', { root: `thing:${id}`, path: `def.modExtensions[${i}]`, depth: 0 })).type;
    const first = await extClass(0);
    const lastClass = await extClass(extCount - 1);
    const fromExt = (i) => ({ from: { root: `thing:${id}`, path: `def.modExtensions[${i}]` } });
    await call(port, 'set_member', { root: `thing:${id}`, path: 'def.modExtensions', value: [fromExt(extCount - 1), fromExt(0)] });
    assert.equal((await call(port, 'read_object', { root: `thing:${id}`, path: 'def.modExtensions.Count' })).value, 2);
    assert.deepEqual([await extClass(0), await extClass(1)], [lastClass, first]);
    // A scalar from a member; a value whose type does not fit the member is refused.
    const scalar = await call(port, 'set_member', { root: comp, path: 'prioritizeClosestEnabled', value: { from: { root: comp, path: 'prioritizeClosestEnabled' } } });
    assert.equal(scalar.new, scalar.old, 'a scalar from the same member reads back unchanged');
    const badFrom = await raw(port, 'set_member', { root: comp, path: 'prioritizeClosestEnabled', value: { from: { root: `thing:${id}`, path: 'def' } } });
    assert.equal(badFrom.ok, false);
    assert.match(badFrom.error, /cannot be assigned/);

    // A map component by type name is an object.
    const smoke = await call(port, 'read_object', { root: 'mapComponent:MapComponent_TurretSmokeManager' });
    assert.ok(smoke.value && typeof smoke.value === 'object' && !Array.isArray(smoke.value), JSON.stringify(smoke).slice(0, 300));

    // things_near reads the thing grid: filth is found.
    const ashCell = await call(port, 'find_cell', { x: cell.x + 8, z: cell.z + 8, radius: 10 });
    const ash = await call(port, 'spawn_thing', { defName: 'Filth_Ash', x: ashCell.x, z: ashCell.z });
    const near = await call(port, 'things_near', { x: ashCell.x, z: ashCell.z, radius: 1, def: 'Filth_Ash' });
    assert.equal(near.count, 1, JSON.stringify(near));
    assert.equal(near.things[0].id, ash.id);
    assert.equal(near.things[0].def, 'Filth_Ash');
    assert.equal(near.things[0].category, 'Filth');
    assert.deepEqual(near.things[0].cell, { x: ashCell.x, z: ashCell.z });
    console.log(`PASS object_commands ${name} (recoil count ${recoil.count}, prioritizeClosest ${pc.value} -> ${!pc.value}, ash ${ash.id})`);
  } finally { await quit(savedata); }
}

const only = process.argv[2];
for (const name of only ? [only] : Object.keys(MODES)) await run(name);

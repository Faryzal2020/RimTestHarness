import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';

async function raw(port, cmd, args) {
  const res = await fetch(`http://127.0.0.1:${port}/${cmd}`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(args) });
  return res.json();
}
async function spawnAt(port, defName, extra = {}) {
  const cell = await call(port, 'find_cell', { clearRadius: 3 });
  return call(port, 'spawn_thing', { defName, x: cell.x, z: cell.z, ...extra });
}
/** Every ThingFilter in a def_dump tree. */
function filters(node, out = []) {
  if (Array.isArray(node)) node.forEach(n => filters(n, out));
  else if (node && typeof node === 'object') {
    if (node.$class === 'Verse.ThingFilter') out.push(node);
    else Object.values(node).forEach(n => filters(n, out));
  }
  return out;
}

const savedata = runDir('ui_economy_commands');
const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.HARNESS], savedata, quicktest: true, wait: 'playing' });
try {
  // gizmos of a colonist: the draft toggle
  const pawn = (await call(port, 'query_things', { class: 'Pawn', limit: 500 })).things.find(t => t.pawn && t.pawn.kind === 'Colonist');
  const pid = pawn.id;
  const g = await call(port, 'gizmos', { id: pid });
  assert.equal(g.count, g.gizmos.length);
  const draft = g.gizmos.find(x => x.type === 'Command_Toggle' && x.label.length > 0);
  assert.ok(draft, 'a Command_Toggle with a label: ' + JSON.stringify(g.gizmos.map(x => [x.type, x.label])));
  assert.equal((await call(port, 'query_things', { id: pid })).things[0].pawn.drafted, false);
  const click = await call(port, 'gizmo_click', { id: pid, index: draft.index });
  assert.equal(click.clicked, true);
  assert.equal(click.type, 'Command_Toggle');
  assert.equal((await call(port, 'query_things', { id: pid })).things[0].pawn.drafted, true);
  assert.equal((await raw(port, 'gizmo_click', { id: pid, label: 'no such gizmo' })).ok, false);
  assert.equal((await raw(port, 'gizmo_click', { id: pid, index: 999 })).ok, false);

  // another faction's mechanoid: its attack command has no label and is disabled for the player
  const mc = await call(port, 'find_cell', { clearRadius: 2 });
  const mech = await call(port, 'spawn_pawn', { kindDef: 'Mech_CentipedeBurner', faction: 'hostile', x: mc.x, z: mc.z });
  const mg = await call(port, 'gizmos', { id: mech.id });
  assert.ok(mg.count >= 1);
  assert.equal(mg.gizmos[0].label, '');
  assert.equal(mg.gizmos[0].disabled, true);

  // a hydroponics basin: the plant chooser opens a float menu; choose_option picks from it
  const basin = await spawnAt(port, 'HydroponicsBasin', { power: true });
  const bg = await call(port, 'gizmos', { id: basin.id });
  assert.ok(bg.count > 0);
  const chooser = bg.gizmos.find(x => x.type === 'Command_SetPlantToGrow');
  assert.ok(chooser, 'plant chooser gizmo: ' + JSON.stringify(bg.gizmos.map(x => [x.type, x.label])));
  const bc = await call(port, 'gizmo_click', { id: basin.id, index: chooser.index });
  assert.ok(bc.floatMenu.length >= 2, 'float menu options: ' + JSON.stringify(bc));
  const pick = bc.floatMenu[bc.floatMenu.length - 1];
  assert.equal((await raw(port, 'choose_option', { label: pick })).ok, true);
  await call(port, 'windows', { close: 'all' });

  // def_dump prints a ThingFilter as its sorted allowed defs
  const dump = await call(port, 'def_dump', { defName: 'Make_ComponentIndustrial', type: 'RecipeDef', depth: 6 });
  const fs = filters(dump.tree.ingredients);
  assert.ok(fs.length > 0, 'recipe ingredient filters');
  for (const f of fs) assert.deepEqual(f.allowed, [...f.allowed].sort());
  assert.ok(fs.some(f => f.allowed.includes('Steel')), 'Steel is an allowed ingredient');

  // work priorities
  // (a colonist's backstory can disable a work type, which is an error: use the first colonist that can haul)
  const colonists = (await call(port, 'query_things', { class: 'Pawn', limit: 100 })).things.filter(t => t.pawn && t.pawn.kind === 'Colonist');
  let wp1, wpid;
  for (const c of colonists) {
    const r = await raw(port, 'work_priority', { pawnId: c.id, workType: 'Hauling', priority: 1 });
    if (r.ok) { wp1 = r.result; wpid = c.id; break; }
    assert.match(r.error, /disabled/);
  }
  assert.ok(wp1, 'a colonist that can haul');
  assert.equal(wp1.priority, 1);
  assert.equal(wp1.useWorkPriorities, true);
  const wp0 = await call(port, 'work_priority', { pawnId: wpid, workType: 'Hauling', priority: 0 });
  assert.equal(wp0.priority, 0);
  assert.equal((await raw(port, 'work_priority', { pawnId: wpid, workType: 'Bogus', priority: 1 })).ok, false);

  // benches and bills
  const recipes = await call(port, 'bench_recipes', { defName: 'FabricationBench' });
  assert.equal(recipes.count, recipes.recipes.length);
  assert.ok(recipes.recipes.includes('Make_ComponentIndustrial'));
  assert.deepEqual(recipes.recipes, [...recipes.recipes].sort());
  const bench = await spawnAt(port, 'FabricationBench');
  assert.deepEqual((await call(port, 'bench_recipes', { id: bench.id })).recipes, recipes.recipes);
  const added = await call(port, 'add_bill', { id: bench.id, recipe: 'Make_ComponentIndustrial', count: 2 });
  assert.equal(added.bills.length, 1);
  assert.equal(added.bills[0].recipe, 'Make_ComponentIndustrial');
  assert.equal(added.bills[0].repeatCount, 2);
  assert.equal(added.bills[0].working, false);
  assert.deepEqual((await call(port, 'bills', { id: bench.id })).bills, added.bills);
  assert.equal((await raw(port, 'add_bill', { id: bench.id, recipe: 'Make_Pemmican' })).ok, false);

  // trader stock
  await call(port, 'pause'); // the counts below must not drift with game time
  const stat = async member => Number((await call(port, 'get_static', { type: 'Verse.Find', member })).value);
  const counts = async () => ({ things: await stat('CurrentMap.listerThings.AllThings.Count'), worldPawns: await stat('WorldPawns.AllPawnsAliveOrDead.Count'), mapPawns: await stat('CurrentMap.mapPawns.AllPawns.Count') });
  const before = await counts();
  const s1 = await call(port, 'trader_stock', { traderKind: 'Orbital_BulkGoods', seed: 1 });
  assert.ok(s1.count > 0);
  assert.equal(s1.count, s1.things.length);
  assert.ok(s1.generatedStacks >= s1.count, 'the maker produced stacks, all of them destroyed afterwards');
  assert.equal(s1.leaked, 0, 'no generated thing left undestroyed');
  const s2 = await call(port, 'trader_stock', { traderKind: 'Orbital_BulkGoods', seed: 1 });
  assert.deepEqual(s2.things, s1.things);
  // the seed matters: some other seed gives a different list
  let differs = false;
  for (const seed of [2, 3, 4, 5]) {
    const o = await call(port, 'trader_stock', { traderKind: 'Orbital_BulkGoods', seed });
    assert.equal(o.leaked, 0);
    if (JSON.stringify(o.things) !== JSON.stringify(s1.things)) { differs = true; break; }
  }
  assert.ok(differs, 'a different seed gives a different stock');
  // a kind whose stock includes pawns (slaves and animals): nothing is left in the map or the world pawns
  const ps = await call(port, 'trader_stock', { traderKind: 'Orbital_PirateMerchant', seed: 3 });
  assert.ok(ps.things.some(t => t.def === 'Human'), 'pirate merchant stock has pawns: ' + JSON.stringify(ps.things.map(t => t.def)));
  assert.equal(ps.leaked, 0);
  const after = await counts();
  assert.deepEqual(after, before, 'trader_stock leaves the map and world pawns unchanged');
  assert.equal((await call(port, 'trader_will_trade', { traderKind: 'Orbital_BulkGoods', defName: 'Steel' })).willTrade, true);
  assert.equal((await call(port, 'trader_will_trade', { traderKind: 'Orbital_BulkGoods', defName: 'Wall' })).willTrade, false);
  assert.equal((await raw(port, 'trader_stock', { traderKind: 'Bogus' })).ok, false);

  // destroy_thing: deconstructing a wall leaves its material
  const wall = await spawnAt(port, 'Wall', { stuff: 'BlocksGranite' });
  const at = (await call(port, 'query_things', { id: wall.id })).things[0];
  const d = await call(port, 'destroy_thing', { id: wall.id, mode: 'Deconstruct' });
  assert.deepEqual(d, { destroyed: true, mode: 'Deconstruct' });
  assert.equal((await call(port, 'query_things', { id: wall.id })).count, 0);
  const cell = await call(port, 'cell_info', { x: at.x, z: at.z });
  assert.ok(cell.things.some(t => t.def === 'BlocksGranite'), 'material stack where the wall stood: ' + JSON.stringify(cell.things));
  const bogus = await raw(port, 'destroy_thing', { id: basin.id, mode: 'Bogus' });
  assert.equal(bogus.ok, false);
  assert.match(bogus.error, /Vanish/);
  assert.equal((await call(port, 'query_things', { id: basin.id })).count, 1);

  console.log('PASS ui_economy_commands');
} finally { await quit(savedata); }

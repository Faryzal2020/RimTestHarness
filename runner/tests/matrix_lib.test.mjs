import test from 'node:test';
import assert from 'node:assert/strict';
import { normalizeError, diffErrors, getPath, checkExpect, resolveProbeArgs, packageIdOf, missingMods, runMatrixPlan, launchGroups, configKey, mergedConfig } from '../matrix-lib.js';

test('normalizeError keeps the first line and masks digits', () => {
  assert.equal(normalizeError('  AsyncGPUReadback failed for tex 1234\n  at X'), 'AsyncGPUReadback failed for tex #');
});
test('diffErrors subtracts the baseline as a set', () => {
  const r = diffErrors(['GPU fail 12', 'GPU fail 99', 'new problem'], ['GPU fail 7']);
  assert.deepEqual(r, { unexpected: ['new problem'], matchFailures: [] });
});
test('diffErrors counts expected errors and reports a wrong count', () => {
  const ok = diffErrors(['[AMC] not loaded: order', 'GPU 1'], ['GPU 2'], [{ pattern: '^\\[AMC\\] not loaded', count: 1 }]);
  assert.deepEqual(ok, { unexpected: [], matchFailures: [] });
  const bad = diffErrors(['GPU 1'], ['GPU 2'], [{ pattern: '^\\[AMC\\]', count: 1 }]);
  assert.deepEqual(bad.matchFailures, ['/^\\[AMC\\]/ expected 1, got 0']);
});
test('getPath walks objects and arrays', () => {
  assert.equal(getPath({ a: { b: [{ c: 5 }] } }, 'a.b.0.c'), 5);
  assert.equal(getPath({ a: 1 }, 'a.x.y'), undefined);
  assert.equal(getPath({ a: { b: [1, 2, 3] } }, 'a.b.length'), 3, 'array length is addressable');
});
test('checkExpect supports literal, range and contains', () => {
  const probes = { mode: { found: true, value: 'CE' }, defs: { count: 3 }, wins: { windows: [{ type: 'Dialog_MessageBox' }] } };
  assert.deepEqual(checkExpect(probes, { 'mode.value': 'CE', 'defs.count': { min: 1, max: 3 }, wins: { contains: 'Dialog_MessageBox' } }), []);
  assert.equal(checkExpect(probes, { 'mode.value': 'Standalone', 'defs.count': { min: 4 } }).length, 2);
});
test('resolveProbeArgs replaces whole-string references to earlier probe results', () => {
  const probes = { turret: { id: 42, cell: { x: 3, z: 4 } }, flags: { on: true } };
  const args = { id: '${turret.id}', x: '${turret.cell.x}', label: 'turret ${turret.id}', on: '${flags.on}', nested: { z: '${turret.cell.z}' }, list: ['${turret.id}', 7] };
  assert.deepEqual(resolveProbeArgs(args, probes), { id: 42, x: 3, label: 'turret ${turret.id}', on: true, nested: { z: 4 }, list: [42, 7] });
  assert.deepEqual(args.id, '${turret.id}', 'the spec is not changed');
  assert.throws(() => resolveProbeArgs({ id: '${missing.id}' }, probes), /missing\.id/);
  assert.deepEqual(resolveProbeArgs({ x: '${turret.cell.x}+4', z: '${turret.cell.z}-1' }, probes), { x: 7, z: 3 }, 'integer offsets');
  assert.throws(() => resolveProbeArgs({ x: '${flags.on}+1' }, probes), /not a number/);
});
test('packageIdOf reads an About.xml packageId', () => {
  assert.equal(packageIdOf('<ModMetaData>\n  <name>X</name>\n  <packageId> IssacZhuang.MuzzleFlash </packageId>\n</ModMetaData>'), 'IssacZhuang.MuzzleFlash');
  assert.equal(packageIdOf('<ModMetaData><name>no id</name></ModMetaData>'), null);
});
test('missingMods compares packageIds without case', () => {
  assert.deepEqual(missingMods(['issaczhuang.muzzleflash', 'kentington.saveourship2'], ['IssacZhuang.MuzzleFlash', 'brrainz.harmony']), ['kentington.saveourship2']);
  assert.deepEqual(missingMods([], ['a']), []);
});

// ------------------------------------------------------------------ one launch per configuration (runMatrixPlan)
// A fake game: launch() counts launches and hands the body a game whose log holds `errors`; probes answer from `answers`.
function fakeGames({ errors = [], answers = {} } = {}) {
  const launches = [];
  return {
    launches,
    launch: async (cfg, label, body) => {
      const game = { cfg, label, log: [...errors], ran: [] };
      launches.push(game);
      return body(game);
    },
    runProbes: async (game, c) => {
      const probes = {};
      for (const p of c.probes ?? []) { game.ran.push(`${c.name}:${p.as}`); probes[p.as] = answers[p.cmd] ?? {}; }
      return { probes, failures: [] };
    },
    collectErrors: async (game) => [...game.log],
  };
}
const MODS = ['ludeon.rimworld', 'brrainz.harmony', 'rimtestharness.harness'];
const AMC = ['ludeon.rimworld', 'brrainz.harmony', 'faryzal2020.amcce_copy', 'rimtestharness.harness'];

test('runMatrixPlan: two cases of one configuration with sameGameAs share one launch and keep two report entries', async () => {
  const spec = {
    controls: { plain: { mods: MODS } },
    cases: [
      { name: 'load', mods: AMC, extra: '-AmcStandalone', baseline: 'plain', probes: [{ as: 'mode', cmd: 'get_static' }], expect: { unexpectedErrors: 0, probes: { 'mode.value': 'Standalone' } } },
      { name: 'reload', mods: AMC, extra: '-AmcStandalone', baseline: 'plain', sameGameAs: 'load', probes: [{ as: 'r', cmd: 'reload_playdata' }, { as: 'mode', cmd: 'get_static' }], expect: { unexpectedErrors: 0 } },
    ],
  };
  const g = fakeGames({ answers: { get_static: { value: 'Standalone' } } });
  const report = await runMatrixPlan(spec, spec.cases, g);
  // One launch for the control, one for both cases.
  assert.equal(g.launches.length, 2);
  assert.deepEqual(g.launches[1].ran, ['load:mode', 'reload:r', 'reload:mode'], 'the reload case runs last, in the same game');
  assert.deepEqual(report.cases.map((c) => [c.name, c.pass]), [['load', true], ['reload', true]]);
  assert.equal(report.cases[1].sharedGameWith, 'load');
});

test('runMatrixPlan: a control with a cached result is not launched', async () => {
  const spec = {
    controls: { plain: { mods: MODS } },
    cases: [{ name: 'a', mods: AMC, baseline: 'plain', probes: [], expect: { unexpectedErrors: 0 } }],
  };
  const store = new Map();
  const cache = { get: (k) => store.get(k), set: (k, v) => store.set(k, v) };
  const first = fakeGames({ errors: ['GPU fail 1'] });
  const r1 = await runMatrixPlan(spec, spec.cases, { ...first, cache });
  assert.equal(first.launches.length, 2, 'control and case');
  assert.equal(r1.cases[0].pass, true, 'the control error is subtracted');
  const second = fakeGames({ errors: ['GPU fail 2'] });
  const r2 = await runMatrixPlan(spec, spec.cases, { ...second, cache });
  assert.equal(second.launches.length, 1, 'only the case: the control came from the cache');
  assert.equal(r2.controls.plain.cached, true);
  assert.equal(r2.cases[0].pass, true, 'the cached control errors are subtracted');
});

test('runMatrixPlan: two controls of one configuration launch once in one invocation', async () => {
  const spec = {
    controls: { ce: { mods: MODS }, ce2: { mods: [...MODS] } },
    cases: [
      { name: 'a', mods: AMC, baseline: 'ce', probes: [] },
      { name: 'b', mods: AMC, extra: '-X', baseline: 'ce2', probes: [] },
    ],
  };
  const g = fakeGames();
  await runMatrixPlan(spec, spec.cases, g);
  assert.equal(g.launches.length, 3, 'one control launch, one per case');
});

test('launchGroups refuses a sameGameAs of another configuration, an unknown case, and a reload case that is not last', () => {
  const base = { mods: AMC, probes: [] };
  assert.throws(() => launchGroups({ cases: [{ ...base, name: 'a' }, { ...base, name: 'b', extra: '-X', sameGameAs: 'a' }] }), /configuration/);
  assert.throws(() => launchGroups({ cases: [{ ...base, name: 'a' }, { ...base, name: 'b', sameGameAs: 'zz' }] }), /zz/);
  const reload = { ...base, probes: [{ as: 'r', cmd: 'reload_playdata' }] };
  assert.throws(() => launchGroups({ cases: [{ ...reload, name: 'a' }, { ...base, name: 'b', sameGameAs: 'a' }] }), /reload/);
  const groups = launchGroups({ cases: [{ ...base, name: 'a' }, { ...base, name: 'x', extra: '-X' }, { ...base, name: 'b', sameGameAs: 'a' }] });
  assert.deepEqual(groups.map((g) => g.map((c) => c.name)), [['a', 'b'], ['x']]);
});

test('configKey: same mods, arguments and files give one key; a different file gives another', () => {
  const k = (item) => configKey(mergedConfig({}, item));
  assert.equal(k({ mods: MODS }), k({ mods: [...MODS], timeout: 999 }), 'the timeout is not part of the configuration');
  assert.notEqual(k({ mods: MODS }), k({ mods: MODS, extra: '-AmcStandalone' }));
  assert.notEqual(k({ mods: MODS, files: [{ path: 'a', content: '1' }] }), k({ mods: MODS, files: [{ path: 'a', content: '2' }] }));
});

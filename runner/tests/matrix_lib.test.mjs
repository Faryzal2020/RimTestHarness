import test from 'node:test';
import assert from 'node:assert/strict';
import { normalizeError, diffErrors, getPath, checkExpect, resolveProbeArgs, packageIdOf, missingMods } from '../matrix-lib.js';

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

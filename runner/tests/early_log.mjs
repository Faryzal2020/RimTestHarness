import assert from 'node:assert/strict';
import { launch, call, quit, MODS, runDir } from './lib.mjs';
const savedata = runDir('early_log');
const { port } = await launch({ mods: [MODS.CORE, MODS.HARMONY, MODS.HARNESS], savedata });
try {
  const r = await call(port, 'log', { contains: 'Save data folder overridden', limit: 5 });
  assert.ok(r.entries.length >= 1, 'the save-data line is logged before the harness loads');
  assert.equal(r.entries[0].early, true);
  const own = await call(port, 'log', { contains: '[RimTestHarness] listening', limit: 1 });
  assert.equal(own.entries[0].early, false);
  console.log('PASS early_log');
} finally { await quit(savedata); }

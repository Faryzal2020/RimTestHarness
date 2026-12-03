// Shared helpers for game-driven runner tests. Launches a real headless RimWorld; run one test at a time.
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const execFileP = promisify(execFile);
const RUNNER_DIR = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const RUNNER = path.join(RUNNER_DIR, 'runner.js');

export const MODS = {
  CORE: 'ludeon.rimworld',
  HARMONY: 'brrainz.harmony',
  CE: 'ceteam.combatextended',
  AMC: 'faryzal2020.amcce_copy',
  HARNESS: 'rimtestharness.harness',
};

/** runner/runs/test_<name>, emptied before use. */
export function runDir(name) {
  const dir = path.join(RUNNER_DIR, 'runs', `test_${name}`);
  fs.rmSync(dir, { recursive: true, force: true });
  fs.mkdirSync(dir, { recursive: true });
  return dir;
}

/** Launch the game via `runner.js launch`; throws on non-zero exit. */
export async function launch({ mods, savedata, port = 18620, wait = 'menu', quicktest = false, extra = '', timeout = 400 }) {
  const args = [RUNNER, 'launch', `--mods=${mods.join(',')}`, `--savedata=${savedata}`, `--port=${port}`, `--wait=${wait}`, `--timeout=${timeout}`];
  if (!quicktest) args.push('--no-quicktest');
  if (extra) args.push(`--extra=${extra}`);
  try {
    await execFileP(process.execPath, args, { maxBuffer: 64 * 1024 * 1024 });
  } catch (e) {
    throw new Error(`launch failed (exit ${e.code}): ${e.stderr || e.message}`);
  }
  return { port, savedata };
}

/** POST a command to the harness and return its result; throws on ok:false. */
export async function call(port, cmd, args = {}) {
  const res = await fetch(`http://127.0.0.1:${port}/${cmd}`, {
    method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(args),
  });
  const body = await res.json();
  if (!body.ok) throw new Error(`${cmd} failed: ${body.error}`);
  return body.result;
}

/** Ask the game to exit, then wait (max 20 s) for the supervisor's exit.json. */
export async function quit(savedata) {
  try { await execFileP(process.execPath, [RUNNER, 'quit', '0', `--savedata=${savedata}`]); } catch { /* game may already be gone */ }
  const exitFile = path.join(savedata, 'exit.json');
  const deadline = Date.now() + 20000;
  while (!fs.existsSync(exitFile) && Date.now() < deadline) await new Promise(r => setTimeout(r, 250));
}

// Pure helpers for the `matrix` subcommand (no I/O), unit-tested in tests/matrix_lib.test.mjs.
import { isDeepStrictEqual } from 'node:util';

const firstLine = (text) => String(text ?? '').split('\n')[0];

// First line, trimmed, each run of digits replaced by '#'.
export function normalizeError(text) {
  return firstLine(text).trim().replace(/\d+/g, '#');
}

// Subtracts the baseline (as a set of normalised texts) from the case errors.
// Errors whose first line matches an errorsMatching pattern are counted for it and never reported as unexpected.
export function diffErrors(caseErrors, baselineErrors, errorsMatching = []) {
  const patterns = errorsMatching.map(m => ({ ...m, re: new RegExp(m.pattern), n: 0 }));
  const baseline = new Set(baselineErrors.map(normalizeError));
  const unexpected = [];
  for (const e of caseErrors) {
    const line = firstLine(e);
    const hit = patterns.find(p => p.re.test(line));
    if (hit) { hit.n++; continue; }
    const norm = normalizeError(e);
    if (!baseline.has(norm)) unexpected.push(norm);
  }
  const matchFailures = patterns.filter(p => p.n !== p.count).map(p => `/${p.pattern}/ expected ${p.count}, got ${p.n}`);
  return { unexpected, matchFailures };
}

// Dotted path; numeric segments index arrays. undefined when anything along the way is missing.
export function getPath(obj, path) {
  let cur = obj;
  for (const seg of String(path).split('.')) {
    if (cur === null || cur === undefined || typeof cur !== 'object') return undefined;
    cur = cur[seg];
  }
  return cur;
}

// For each key (a path into probes): literal -> deep equality; {min?,max?} -> numeric range; {contains} -> JSON.stringify(value) includes it.
export function checkExpect(probes, expectProbes) {
  const failures = [];
  for (const [key, want] of Object.entries(expectProbes ?? {})) {
    const got = getPath(probes, key);
    const show = (v) => JSON.stringify(v) ?? 'undefined';
    if (want !== null && typeof want === 'object' && !Array.isArray(want) && ('contains' in want || 'min' in want || 'max' in want)) {
      if ('contains' in want) {
        const s = JSON.stringify(got) ?? '';
        if (!s.includes(String(want.contains))) failures.push(`${key}: expected to contain ${show(want.contains)}, got ${s.length > 200 ? s.slice(0, 200) + '...' : s}`);
      }
      if ('min' in want || 'max' in want) {
        if (typeof got !== 'number' || ('min' in want && got < want.min) || ('max' in want && got > want.max))
          failures.push(`${key}: expected ${'min' in want ? 'min ' + want.min : ''}${'min' in want && 'max' in want ? ' ' : ''}${'max' in want ? 'max ' + want.max : ''}, got ${show(got)}`);
      }
    } else if (!isDeepStrictEqual(got, want)) {
      failures.push(`${key}: expected ${show(want)}, got ${show(got)}`);
    }
  }
  return failures;
}

// A probe argument (at any depth) that is exactly "${<path>}" takes the value at that dotted path of the results of
// the probes run before it, e.g. "${turret.id}" for the id a spawn_thing probe named `turret` returned; "${<path>}+N"
// or "${<path>}-N" (N an integer) takes that number plus or minus N, e.g. "${cell.x}+4". Any other value is passed as
// written. The spec itself is not changed. A reference that resolves to nothing, or an offset on a non-number, throws.
export function resolveProbeArgs(args, probes) {
  const walk = (v) => {
    if (typeof v === 'string') {
      const m = /^\$\{([^}]+)\}([+-]\d+)?$/.exec(v);
      if (!m) return v;
      const got = getPath(probes, m[1]);
      if (got === undefined) throw new Error(`probe argument ${v}: no earlier probe result at ${m[1]}`);
      if (m[2] === undefined) return got;
      if (typeof got !== 'number') throw new Error(`probe argument ${v}: ${m[1]} is not a number`);
      return got + Number(m[2]);
    }
    if (Array.isArray(v)) return v.map(walk);
    if (v !== null && typeof v === 'object') return Object.fromEntries(Object.entries(v).map(([k, x]) => [k, walk(x)]));
    return v;
  };
  return walk(args ?? {});
}

// The packageId of an About.xml text, trimmed, or null.
export function packageIdOf(aboutXml) {
  const m = /<packageId>\s*([^<\s]+)\s*<\/packageId>/i.exec(String(aboutXml ?? ''));
  return m ? m[1] : null;
}

// The packageIds of `required` that `installed` lacks; packageIds compare without case, as the game compares them.
export function missingMods(required, installed) {
  const have = new Set((installed ?? []).map((p) => String(p).toLowerCase()));
  return (required ?? []).filter((p) => !have.has(String(p).toLowerCase()));
}

// ------------------------------------------------------------------ launches: one per configuration
// The `matrix` subcommand's plan, kept free of I/O: the runner passes the functions that launch a game, run a case's
// probes and read the log (tests/matrix_lib.test.mjs passes fakes and counts the launches).

export const MATRIX_DEFAULTS = { wait: 'menu', quicktest: false, timeout: 400, extra: '' };

/** A control's or case's launch settings: the spec's defaults, then the item's own mods, extra, wait, quicktest, timeout, files. */
export function mergedConfig(spec, item) {
  const cfg = { ...MATRIX_DEFAULTS, ...(spec?.defaults ?? {}) };
  for (const k of ['mods', 'extra', 'wait', 'quicktest', 'timeout', 'files']) if (item[k] !== undefined) cfg[k] = item[k];
  if (!Array.isArray(cfg.mods) || !cfg.mods.length) throw new Error('mods must be a non-empty array');
  return cfg;
}

/**
 * The configuration of a launch as one string: the mods in their order, the extra arguments, what the launch waits for
 * (menu or a quicktest map) and the files put in place. Two launches with one key start the same game; the timeout is
 * not part of it.
 */
export function configKey(cfg) {
  return JSON.stringify({
    mods: cfg.mods,
    extra: cfg.extra || '',
    wait: cfg.wait,
    quicktest: !!cfg.quicktest,
    files: (cfg.files ?? []).map((f) => ({ path: f.path, content: f.content ?? '' })),
  });
}

/** Whether a case reloads play data (a probe `reload_playdata`): such a case must be the last of a shared launch. */
export const reloadsPlayData = (c) => (c?.probes ?? []).some((p) => p?.cmd === 'reload_playdata');

/**
 * The launches of `spec.cases` (or of `cases`, a subset of them, e.g. --only): an array of groups, each one game, the
 * cases of a group in spec order. A case with `"sameGameAs": "<case>"` joins that case's group (following a chain to
 * its first case) when that case is among `cases`; otherwise it runs in a game of its own. Throws when the named case
 * does not exist, when its configuration (configKey) differs, or when a case that reloads play data is not the last of
 * its group.
 */
export function launchGroups(spec, cases = spec.cases) {
  const byName = new Map(spec.cases.map((c) => [c?.name, c]));
  const root = (c) => {
    const seen = new Set();
    let cur = c;
    while (cur.sameGameAs !== undefined) {
      if (seen.has(cur.name)) throw new Error(`case ${c.name}: sameGameAs forms a loop`);
      seen.add(cur.name);
      const next = byName.get(cur.sameGameAs);
      if (!next) throw new Error(`case ${cur.name}: sameGameAs names no case of the spec: ${cur.sameGameAs}`);
      if (configKey(mergedConfig(spec, next)) !== configKey(mergedConfig(spec, cur)))
        throw new Error(`case ${cur.name}: sameGameAs ${next.name} has another configuration (mods, extra, wait, quicktest or files)`);
      cur = next;
    }
    return cur;
  };
  const included = new Set(cases.map((c) => c?.name));
  const groups = new Map();
  for (const c of cases) {
    let r = c;
    if (c?.sameGameAs !== undefined) {
      r = root(c);
      if (!included.has(r.name)) r = c; // its first case is not run (--only): a game of its own
    }
    const key = r?.name ?? c;
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(c);
  }
  for (const g of groups.values()) {
    g.forEach((c, i) => {
      if (reloadsPlayData(c) && i !== g.length - 1)
        throw new Error(`case ${c.name} reloads play data and shares its game with ${g.slice(i + 1).map((x) => x.name).join(', ')}: a reload case must run last`);
    });
  }
  return [...groups.values()];
}

/**
 * Runs a matrix: each control needed by a case that is not skipped, once per configuration (configKey) within this
 * call, and not at all when `cache.get(key)` holds its errors (a control-cache folder shared by several invocations);
 * then each launch group of launchGroups, one game per group, its cases one after the other in that game. A case's
 * errors are every error the game logged up to the end of its probes (in a shared game, also what the cases before it
 * logged), minus its baseline control's. Returns {controls: {name: {errors, cached?} | {errors: [], error}},
 * cases: [one result per case, in the order of `cases`]}.
 *
 * `io`: launch(cfg, label, body) starts one game with cfg, returns await body(game) and quits the game whatever happens;
 * runProbes(game, case) -> {probes, failures}; collectErrors(game) -> [text]; cache {get(key), set(key, value)}
 * (optional); skipReason(case) -> string | null (optional); log(text) (optional).
 */
export async function runMatrixPlan(spec, cases, io) {
  const { launch, runProbes, collectErrors, cache = null, skipReason = () => null, log = () => {} } = io;
  const controls = {};
  const results = new Map();
  const byKey = new Map();
  const groups = launchGroups(spec, cases);

  for (const c of cases) {
    const name = c?.baseline;
    if (name === undefined || controls[name] || !spec.controls?.[name]) continue;
    if (skipReason(c)) continue; // a control only skipped cases need is not run
    let cfg, key;
    try { cfg = mergedConfig(spec, spec.controls[name]); key = configKey(cfg); }
    catch (e) { controls[name] = { errors: [], error: String(e.message || e) }; continue; }
    const known = byKey.get(key) ?? cache?.get(key);
    if (known) {
      log(`control '${name}': same configuration as a control already run${byKey.has(key) ? '' : ' (control cache)'}; not launched`);
      controls[name] = { errors: known.errors, cached: true };
      byKey.set(key, known);
      continue;
    }
    log(`control '${name}'`);
    try {
      const errors = await launch(cfg, `control ${name}`, (game) => collectErrors(game));
      controls[name] = { errors };
      byKey.set(key, { errors });
      cache?.set(key, { errors });
    } catch (e) {
      controls[name] = { errors: [], error: String(e.message || e).split('\n')[0] };
    }
  }

  const fresh = (c) => ({ name: c?.name, pass: false, failures: [], errorsTotal: 0, unexpectedErrors: [], probes: {} });
  for (const group of groups) {
    const run = [];
    for (const c of group) {
      const result = fresh(c);
      const skipped = c?.name ? skipReason(c) : null;
      if (!c?.name || typeof c.name !== 'string') { result.failures.push('case failed to run: case has no name'); results.set(c, result); continue; }
      if (skipped) { results.set(c, { ...result, pass: true, skipped }); continue; }
      if (c.baseline !== undefined) {
        const b = controls[c.baseline];
        if (!b) { result.failures.push(`case failed to run: baseline control '${c.baseline}' is not defined in the spec`); results.set(c, result); continue; }
        if (b.error) { result.failures.push(`case failed to run: baseline control '${c.baseline}' failed: ${b.error}`); results.set(c, result); continue; }
      }
      if (group[0] !== c && group.indexOf(c) > 0) result.sharedGameWith = group[0].name;
      run.push({ c, result });
    }
    if (!run.length) continue;
    try {
      const cfg = mergedConfig(spec, run[0].c);
      log(run.length > 1 ? `one game for cases ${run.map((x) => `'${x.c.name}'`).join(', ')}` : `case '${run[0].c.name}'`);
      await launch(cfg, run[0].c.name, async (game) => {
        for (const { c, result } of run) {
          try {
            const p = await runProbes(game, c);
            result.probes = p.probes;
            result.failures.push(...p.failures);
            const errors = await collectErrors(game);
            const expect = c.expect ?? {};
            result.errorsTotal = errors.length;
            const d = diffErrors(errors, c.baseline !== undefined ? controls[c.baseline].errors : [], expect.errorsMatching ?? []);
            result.unexpectedErrors = d.unexpected;
            result.failures.push(...d.matchFailures);
            if (typeof expect.unexpectedErrors === 'number' && d.unexpected.length !== expect.unexpectedErrors)
              result.failures.push(`unexpected errors: expected ${expect.unexpectedErrors}, got ${d.unexpected.length}`);
            result.failures.push(...checkExpect(result.probes, expect.probes ?? {}));
          } catch (e) {
            result.failures.push(`case failed to run: ${e.message || e}`.split('\n')[0]);
          }
          result.done = true;
        }
      });
    } catch (e) {
      for (const { result } of run) if (!result.done) result.failures.push(`case failed to run: ${e.message || e}`.split('\n')[0]);
    }
    for (const { c, result } of run) { delete result.done; results.set(c, result); }
  }

  const out = cases.map((c) => {
    const r = results.get(c);
    if (!r.skipped) r.pass = r.failures.length === 0;
    return r;
  });
  return { controls, cases: out };
}

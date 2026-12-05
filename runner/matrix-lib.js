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

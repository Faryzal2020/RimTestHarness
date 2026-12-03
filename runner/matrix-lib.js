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

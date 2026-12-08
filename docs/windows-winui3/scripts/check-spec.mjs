// Documentation integrity and baseline drift checks, not a GUI or runtime test.
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';

const directory = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const root = path.resolve(directory, '../..');
const baseline = JSON.parse(fs.readFileSync(path.join(directory, 'baseline.json'), 'utf8'));
const errors = [], warnings = [];
const documents = new Map();
// Keep historical source hashes frozen, but validate later implementation notes.
const documentNames = [...new Set([...baseline.documents,
  ...fs.readdirSync(directory).filter(name => /^\d{2}-.+\.md$/.test(name))])];
for (const name of [...documentNames, '../../AGENTS.md']) {
  const absolute = path.join(directory, name);
  if (!fs.existsSync(absolute)) { errors.push(`Missing document: ${name}`); continue; }
  const text = fs.readFileSync(absolute, 'utf8');
  documents.set(name, text);
  if (!text.startsWith('# ')) errors.push(`Missing title: ${name}`);
  if (/TODO|\bTBD\b|待补充|此处填写/.test(text)) errors.push(`Unfilled prose placeholder: ${name}`);
  for (const link of text.matchAll(/\[[^\]]*\]\(([^\s)]+)(?:\s+"[^"]*")?\)/g)) {
    if (/^(?:[a-z]+:|#)/i.test(link[1])) continue;
    const target = decodeURIComponent(link[1].split('#')[0]);
    if (!fs.existsSync(path.resolve(path.dirname(absolute), target))) errors.push(`Broken link: ${name} -> ${link[1]}`);
  }
}
for (const source of baseline.sources) {
  const absolute = path.join(root, source.path);
  if (!fs.existsSync(absolute)) {
    (source.optionalDependency ? warnings : errors).push(`Missing source: ${source.path}`);
    continue;
  }
  const actual = crypto.createHash('sha256').update(fs.readFileSync(absolute)).digest('hex');
  if (actual !== source.sha256) errors.push(`Source drift: ${source.path}`);
}
const ids = new Set();
const coverage = documents.get('08-acceptance-and-migration.md') ?? '';
for (const surface of baseline.surfaces) {
  if (ids.has(surface.id)) errors.push(`Duplicate surface: ${surface.id}`);
  ids.add(surface.id);
  const heading = new RegExp(`^## ${surface.id} `, 'm');
  if (!heading.test(documents.get(surface.document) ?? '')) errors.push(`Surface heading missing: ${surface.id}`);
  if (!new RegExp(`^\\| ${surface.id} \\|`, 'm').test(coverage)) errors.push(`Coverage row missing: ${surface.id}`);
}
const components = fs.readdirSync(path.join(root, 'client/src/components')).filter(name => name.endsWith('.tsx'));
for (const name of components) {
  if (!baseline.components.some(item => item.source === `client/src/components/${name}`)) errors.push(`Unmapped UI component: ${name}`);
}
for (const item of baseline.components) for (const name of item.documents) {
  if (!documents.has(name)) errors.push(`Component maps to missing document: ${item.source} -> ${name}`);
}
const conflicts = documents.get('07-conflicts-and-decisions.md') ?? '';
for (let number = 1; number <= 22; number++) {
  const id = `C${String(number).padStart(2, '0')}`;
  if (!new RegExp(`^\\| ${id} \\|`, 'm').test(conflicts)) errors.push(`Conflict missing: ${id}`);
}
const cases = [...coverage.matchAll(/^\| (A\d+) \|/gm)].map(match => match[1]);
if (new Set(cases).size !== cases.length || cases.length !== 38) errors.push('Acceptance case count/id mismatch');
const localeKeys = baseline.localeIndex.map(item => new Set(item.entries.map(entry => entry.key)));
for (const key of localeKeys[0]) if (!localeKeys[1].has(key)) errors.push(`English locale key missing: ${key}`);
for (const key of localeKeys[1]) if (!localeKeys[0].has(key)) errors.push(`Chinese locale key missing: ${key}`);
console.log(JSON.stringify({ status: errors.length ? 'failed' : 'passed',
  checks: 'local links, UI mapping, surface coverage, conflicts, acceptance ids, locale keys, source hashes',
  documents: documentNames.filter(name => documents.has(name)).length,
  agentInstructionFiles: documents.has('../../AGENTS.md') ? 1 : 0,
  components: components.length, surfaces: ids.size,
  conflicts: 22, acceptanceCases: cases.length, sourceHashes: baseline.sources.length,
  warnings, errors,
  runtimeOrVisualVerification: 'not performed; this result is documentation integrity only' }, null, 2));
if (errors.length) process.exitCode = 1;

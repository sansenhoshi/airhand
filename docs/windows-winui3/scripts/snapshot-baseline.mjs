// Capture repository source metadata, never runtime config or user device data.
// Run explicitly with --write after reviewing changes to the documented baseline.
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';

const directory = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const root = path.resolve(directory, '../..');
const posix = value => value.split(path.sep).join('/');
const digest = data => crypto.createHash('sha256').update(data).digest('hex');
const read = name => fs.readFileSync(path.join(root, name), 'utf8');
const walk = name => fs.readdirSync(path.join(root, name), { withFileTypes: true })
  .flatMap(entry => entry.isDirectory() ? walk(`${name}/${entry.name}`) : [`${name}/${entry.name}`]);

if (!process.argv.includes('--write')) {
  throw new Error('This command changes baseline.json. Review the source baseline, then pass --write explicitly.');
}
const frontend = walk('client/src').filter(name => /\.(?:ts|tsx|css)$/.test(name));
const native = [
  'client/src-tauri/src/lib.rs', 'client/src-tauri/src/main.rs',
  'client/src-tauri/src/tray.rs', 'client/src-tauri/src/popout.rs',
  'client/src-tauri/src/fullscreen.rs', 'client/src-tauri/src/config.rs',
  'client/src-tauri/src/console.rs', 'client/src-tauri/src/devices.rs',
  'client/src-tauri/src/status.rs', 'client/src-tauri/src/single_instance.rs',
  'client/src-tauri/src/update/mod.rs', 'client/src-tauri/src/update/install.rs',
  'client/src-tauri/src/native/mod.rs', 'client/src-tauri/src/native/viewer.cpp',
  'client/src-tauri/src/clipboard.rs', 'client/src-tauri/src/clipfiles/windows.rs',
  'client/src-tauri/src/winsvc/mod.rs', 'client/src-tauri/windows/hooks.nsh',
  'client/src-tauri/Cargo.toml', 'client/src-tauri/Cargo.lock',
  'client/src-tauri/tauri.conf.json', 'client/src-tauri/tauri.windows.conf.json',
  'client/package.json', 'client/package-lock.json',
  'crates/airhand-link/src/controller/mod.rs',
  'crates/airhand-link/src/controller/session.rs',
  'build-windows.ps1', '.github/workflows/release.yml',
];
const tests = walk('client/tests').filter(name => /\.(?:ts|md|cpp)$/.test(name));
const optional = 'client/node_modules/@heroui/styles/dist/themes/default/variables.css';
const names = [...new Set([...frontend, ...native, ...tests])].sort();
const missing = names.filter(name => !fs.existsSync(path.join(root, name)));
if (missing.length) throw new Error(`Baseline source paths missing: ${missing.join(', ')}`);
if (fs.existsSync(path.join(root, optional))) names.push(optional);
const sources = names.map(name => {
  const data = fs.readFileSync(path.join(root, name));
  return { path: posix(name), sha256: digest(data), bytes: data.length,
    lines: data.toString('utf8').split(/\r?\n/).length,
    ...(name === optional ? { optionalDependency: true } : {}) };
});

const uiDocs = [
  '01-visual-system.md', '02-console-and-devices.md',
  '03-settings-and-server.md', '04-session-and-control-center.md',
  '05-input-media-and-files.md', '06-terminal-and-lifecycle.md',
];
const surfaces = uiDocs.flatMap(document => {
  const content = fs.readFileSync(path.join(directory, document), 'utf8');
  return [...content.matchAll(/^## ((?:V|CON|SET|SRV|UPD|DLG|SES|CC|IN|AV|IO|PAD|TERM|LIFE|SHELL)\d+) (.+)$/gm)]
    .map(match => ({ id: match[1], title: match[2], document,
      sourceStatus: 'documented-from-source', runtimeStatus: 'not-verified', winuiStatus: 'not-started' }));
});
if (new Set(surfaces.map(item => item.id)).size !== surfaces.length) throw new Error('Duplicate surface id');

const componentDocuments = {
  'App.tsx': ['README.md', '02-console-and-devices.md', '06-terminal-and-lifecycle.md'],
  'components/AppMenu.tsx': ['03-settings-and-server.md'],
  'components/ConfirmDialog.tsx': ['03-settings-and-server.md'],
  'components/ConnectView.tsx': ['02-console-and-devices.md', '03-settings-and-server.md'],
  'components/CustomQuality.tsx': ['03-settings-and-server.md'],
  'components/GridView.tsx': ['04-session-and-control-center.md', '06-terminal-and-lifecycle.md'],
  'components/Icons.tsx': ['01-visual-system.md'],
  'components/Logo.tsx': ['01-visual-system.md'],
  'components/Popover.tsx': ['01-visual-system.md', '04-session-and-control-center.md'],
  'components/PopoutView.tsx': ['04-session-and-control-center.md'],
  'components/QualityPanel.tsx': ['04-session-and-control-center.md'],
  'components/SessionView.tsx': ['04-session-and-control-center.md', '05-input-media-and-files.md'],
  'components/TerminalView.tsx': ['06-terminal-and-lifecycle.md'],
  'components/TitleBar.tsx': ['01-visual-system.md', '02-console-and-devices.md', '06-terminal-and-lifecycle.md'],
  'components/ui.tsx': ['01-visual-system.md'],
  'components/WebUnsupported.tsx': ['06-terminal-and-lifecycle.md'],
};
const components = Object.entries(componentDocuments).map(([name, documents]) => {
  const source = `client/src/${name}`;
  const content = read(source);
  const declarations = [...content.matchAll(/^(?:export\s+)?(?:async\s+)?function\s+(\w+)/gm)]
    .map(match => ({ name: match[1], line: content.slice(0, match.index).split('\n').length }));
  const literalMessageKeys = [...new Set([...content.matchAll(/\bt\(\s*["']([^"']+)["']/g)].map(match => match[1]))].sort();
  return { source, documents, declarations, literalMessageKeys,
    dynamicMessageKeys: 'Resolve template/conditional keys against the full locale index; literal keys alone are not complete coverage.' };
});

const localeIndex = ['zh', 'en'].map(language => {
  const source = `client/src/locales/${language}.ts`;
  const content = read(source);
  const entries = [...content.matchAll(/^\s*"([^"]+)"\s*:/gm)]
    .map(match => ({ key: match[1], line: content.slice(0, match.index).split('\n').length }));
  return { language, source, entries };
});
const testIndex = tests.filter(name => name.endsWith('.test.ts')).map(source => {
  const content = read(source);
  return { source, cases: [...content.matchAll(/\btest\(\s*(["'`])([^\r\n]*?)\1/g)]
    .map(match => ({ name: match[2], line: content.slice(0, match.index).split('\n').length })),
    executionStatus: 'not-run-for-this-documentation-task' };
});
const dirty = execFileSync('git', ['status', '--porcelain=v1', '--untracked-files=no'], { cwd: root, encoding: 'utf8' })
  .split(/\r?\n/).filter(Boolean).map(line => ({ status: line.slice(0, 2), path: posix(line.slice(3)) }));
const output = {
  schemaVersion: 1, baselineDate: '2026-12-04', timeZone: 'Asia/Shanghai',
  gitHead: execFileSync('git', ['rev-parse', 'HEAD'], { cwd: root, encoding: 'utf8' }).trim(),
  packageVersion: JSON.parse(read('client/package.json')).version,
  evidence: { basis: 'working-tree source and existing test definitions',
    screenshotsCaptured: false, runtimeBehaviorVerified: false, performanceMeasured: false,
    winuiImplementationStarted: false },
  trackedChangesAtCapture: dirty,
  documents: ['README.md', ...uiDocs, '07-conflicts-and-decisions.md', '08-acceptance-and-migration.md', '09-implementation-handoff.md'],
  surfaces, components, localeIndex, testIndex, sources,
};
fs.writeFileSync(path.join(directory, 'baseline.json'), JSON.stringify(output, null, 2) + '\n', 'utf8');
console.log(JSON.stringify({ generated: 'docs/windows-winui3/baseline.json',
  sources: sources.length, components: components.length, surfaces: surfaces.length,
  localeKeys: Object.fromEntries(localeIndex.map(item => [item.language, item.entries.length])),
  testFiles: testIndex.length, existingTrackedChanges: dirty.length }, null, 2));

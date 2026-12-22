import { access, readFile, readdir } from 'node:fs/promises';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root = new URL('../', import.meta.url);
const map = new URL('doc/architecture/development-map.md', root);
const text = await readFile(map, 'utf8');
const failures = [];

for (const [, target] of text.matchAll(/\]\(([^\s)]+)\)/g)) {
  const url = new URL(target, map);
  if (url.protocol !== 'file:') continue;
  try {
    await access(url);
  } catch {
    failures.push(`Missing link in development map: ${target}`);
  }
}

for (const [, suite] of text.matchAll(/`([\w]+(?:WebTests|BrowserTests)\.mjs)`/g)) {
  try {
    await access(new URL(`QuicPunchTests/Tests/${suite}`, root));
  } catch {
    failures.push(`Unknown JavaScript suite in development map: ${suite}`);
  }
}

// Living documentation must point at files that exist. doc/audits/ is a dated record and is exempt.
const documents = ['AGENTS.md', 'README.md', 'scripts/README.md', ...(await readdir(new URL('doc/', root), { recursive: true }))
  .map(path => 'doc/' + path.replaceAll('\\', '/'))
  .filter(path => path.endsWith('.md') && !path.startsWith('doc/audits/'))];
for (const document of documents) {
  const base = new URL(document, root);
  for (const [, target] of (await readFile(base, 'utf8')).matchAll(/\]\(<?([^\s)>#]+)/g)) {
    const url = new URL(target, base);
    if (url.protocol !== 'file:') continue;
    await access(url).catch(() => failures.push(
      `${document}: broken link ${target}. Point it at the current file, or drop the paragraph if the feature was retired.`));
  }
}

// An unlisted script is hard to find, and usually a leftover from a one-off task.
const scriptIndex = await readFile(new URL('scripts/README.md', root), 'utf8');
for (const entry of await readdir(new URL('scripts/', root), { withFileTypes: true })) {
  if (entry.name === 'README.md' || entry.name === '__pycache__') continue;
  if (!scriptIndex.includes('`' + entry.name + (entry.isDirectory() ? '/' : '') + '`')) failures.push(
    `scripts/README.md does not list ${entry.name}. Add it, or remove the script if its task is finished.`);
}

// Agents load AGENTS.md in every session: keep it a short map, with the detail in doc/.
const agentLines = (await readFile(new URL('AGENTS.md', root), 'utf8')).trimEnd().split('\n').length;
if (agentLines > 60) failures.push(`AGENTS.md has ${agentLines} lines (limit 60). Move the detail to doc/ and link it.`);

// Stray redirections and logs used to accumulate here.
const rootFiles = new Set(['.gitattributes', '.gitignore', 'AGENTS.md', 'CHANGELOG.md', 'LICENSE.txt', 'README.md', 'Release.props',
  'global.json', 'package.json', 'package-lock.json', 'QuicPunch.slnx', 'Publicar-Beta-QuicNet.cmd', 'Publicar-QuicNet.cmd']);
const listed = spawnSync('git', ['-c', 'core.quotepath=off', 'ls-files', '-co', '--exclude-standard', '--', ':(glob)*'],
  { cwd: fileURLToPath(root), encoding: 'utf8' });
if (listed.status !== 0) failures.push('Could not list root files: ' + (listed.error?.message ?? listed.stderr.trim()));
for (const file of (listed.stdout ?? '').split('\n').filter(Boolean)) {
  if (!rootFiles.has(file)) failures.push(
    `Unexpected file in the repository root: ${file}. Move temporary output to .artifacts/, or add it to rootFiles in this script if it belongs here.`);
}

const [harness, ...extraArgs] = process.argv.slice(2);
if (extraArgs.length) {
  console.error('Usage: node scripts/check-development-guide.mjs [path-to-QuicPunchTests.dll]');
  process.exit(2);
}
if (harness) {
  const list = spawnSync('dotnet', [harness, '--list'], { cwd: fileURLToPath(root), encoding: 'utf8' });
  if (list.status !== 0) {
    failures.push(`Could not list C# suites: ${list.error?.message ?? list.stderr.trim()}`);
  } else {
    const flags = new Set(list.stdout.trim().split(/\r?\n/));
    for (const [, suite] of text.matchAll(/`(--test-[a-z0-9-]+)`/g)) {
      if (!flags.has(suite)) failures.push(`Unknown C# suite in development map: ${suite}`);
    }
  }
}

for (const failure of failures) console.error(failure);
if (!failures.length) console.log('OK development guide: map, documentation links, AGENTS.md, scripts and root files' + (harness ? ', C# suites' : ''));
process.exitCode = failures.length ? 1 : 0;


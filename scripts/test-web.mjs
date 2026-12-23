// Shared Node entry point for fast VM tests and isolated real-browser suites.
import {readdir, mkdir, writeFile} from 'node:fs/promises';
import {spawn, spawnSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {resolve} from 'node:path';
import {randomUUID} from 'node:crypto';
import {availableParallelism} from 'node:os';

const root = fileURLToPath(new URL('../', import.meta.url));
// .artifacts es un enlace a %TEMP% para no sincronizar resultados (ver use-local-artifacts.ps1).
if (process.platform === 'win32') spawnSync('pwsh', ['-NoProfile', '-File', resolve(root, 'scripts/use-local-artifacts.ps1')], {stdio:'inherit'});
const args = process.argv.slice(2);
const web = args.includes('--web'), browser = args.includes('--browser');
const verbose = args.includes('--verbose'), list = args.includes('--list');
const noBuild = args.includes('--no-build');
const filters = args.filter(arg => arg.startsWith('--filter=')).map(arg => arg.slice(9).toLowerCase());
const cores = availableParallelism();
const jobsArg = args.find(arg => arg.startsWith('--jobs='));
// Verbose output and small CI machines stay serial; browsers need more room than VM tests.
const jobs = jobsArg ? Number(jobsArg.slice(7)) : verbose ? 1 : Math.max(1, Math.min(6, Math.floor(cores / (browser ? 4 : 2))));
const unknown = args.filter(arg => !['--web','--browser','--verbose','--list','--no-build'].includes(arg) && !arg.startsWith('--filter=') && arg !== jobsArg);
if ((!web && !browser) || unknown.length || filters.includes('') || !Number.isInteger(jobs) || jobs < 1) {
  console.error('Usage: node scripts/test-web.mjs --web|--browser [--filter=Name ...] [--list] [--no-build] [--jobs=N] [--verbose]');
  process.exit(2);
}
const directory = resolve(root, 'QuicPunchTests/Tests');
const available = (await readdir(directory)).filter(name =>
  (web && name.endsWith('WebTests.mjs')) || (browser && name.endsWith('BrowserTests.mjs'))).sort();
const unmatched = filters.filter(filter => !available.some(name => name.toLowerCase().includes(filter)));
if (unmatched.length) { console.error('No matching test suites for: ' + unmatched.join(', ')); process.exit(2); }
const files = filters.length ? available.filter(name => filters.some(filter => name.toLowerCase().includes(filter))) : available;
if (!files.length) { console.error('No matching test suites.'); process.exit(2); }
if (list) { console.log(files.join('\n')); process.exit(0); }
const logs = resolve(root, '.artifacts/test-output');
await mkdir(logs, {recursive: true});
const run = randomUUID();
const env = {...process.env, QUICNET_TEST_NO_BUILD: noBuild ? '1' : '0'};
let failed = 0;
function execute(command, args) {
  return new Promise(resolveResult => {
    let output = '';
    const child = spawn(command, args, {cwd: root, env, windowsHide: true, stdio: ['ignore','pipe','pipe']});
    child.stdout.on('data', data => {output += data; if (verbose) process.stdout.write(data);});
    child.stderr.on('data', data => {output += data; if (verbose) process.stderr.write(data);});
    child.once('error', error => {output += error.stack;});
    child.once('close', code => resolveResult({code, output}));
  });
}
async function runSuite(file) {
  const start = performance.now();
  const result = await execute(process.execPath, [resolve(directory, file)]);
  return {file, ...result, duration: ((performance.now() - start) / 1000).toFixed(1)};
}
async function report({file, code, output, duration}, note = '') {
  const path = resolve(logs, `${file.slice(0,-4)}-${run}.log`);
  await writeFile(path, output);
  if (code === 0) console.log(`OK ${file.slice(0,-4)} (${duration}s)${note}`);
  else {
    failed++;
    console.error(`FAIL ${file.slice(0,-4)} (${duration}s, exit=${code})`);
    if (!verbose) console.error(output.split(/\r?\n/).filter(line => /Error|Assertion|^\s+at /.test(line)).slice(0,3).join('\n'));
    console.error(`Log: ${path}`);
  }
}
const pending = [...files], retry = [];
await Promise.all(Array.from({length: Math.min(jobs, files.length)}, async () => {
  while (pending.length) {
    const result = await runSuite(pending.shift());
    // A failure under load is not a verdict: repeat it alone before reporting it.
    if (result.code !== 0 && jobs > 1 && files.length > 1) {
      await writeFile(resolve(logs, `${result.file.slice(0,-4)}-${run}-parallel.log`), result.output);
      retry.push(result.file);
    } else await report(result);
  }
}));
for (const file of retry) await report(await runSuite(file), ' [failed in parallel, passed alone: load-sensitive]');
console.log(`${files.length - failed}/${files.length} suites passed.`);
process.exitCode = failed ? 1 : 0;

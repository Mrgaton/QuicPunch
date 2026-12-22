// Copy data assets only from the official flag-icons npm package. No package code runs.
import { execFileSync } from 'node:child_process';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { mkdir, writeFile, readFile, mkdtemp, rm } from 'node:fs/promises';
import { gunzipSync } from 'node:zlib';
import { createHash } from 'node:crypto';
import { fileURLToPath } from 'node:url';
const root = new URL('../QuicNet.Shared/wwwroot/flags/', import.meta.url);
const pinPath = new URL('../QuicNet.Shared/wwwroot/flags/source.json', import.meta.url);
let pin;
try { pin = JSON.parse(await readFile(pinPath, 'utf8')); }
catch (error) { if (error.code !== 'ENOENT') throw error; }
const project = fileURLToPath(new URL('../QuicNet.ReleaseTools/QuicNet.ReleaseTools.csproj', import.meta.url));
execFileSync('dotnet', ['build', project, '-c', 'Release', '--nologo', '-v:q'], { stdio: 'inherit' });
async function download(url) {
 const directory = await mkdtemp(join(tmpdir(), 'quicnet-flags-'));
 try {
  const file = join(directory, 'response');
  execFileSync('dotnet', ['run', '--project', project, '-c', 'Release', '--no-build', '--', 'fetch', url, file, '60']);
  return await readFile(file);
 } finally {
  await rm(directory, { recursive: true, force: true });
 }
}
const metadata = JSON.parse(await download('https://registry.npmjs.org/flag-icons/' + (pin?.version || 'latest')));
if (!/^https:\/\/registry\.npmjs\.org\/flag-icons\/-\/flag-icons-[\d.]+\.tgz$/.test(metadata.dist.tarball)) throw Error('Unexpected package location');
const compressed = await download(metadata.dist.tarball);
const integrity = 'sha512-' + createHash('sha512').update(compressed).digest('base64');
if (integrity !== metadata.dist.integrity || (pin && integrity !== pin.integrity)) throw Error('Flag package checksum does not match');
const tar = gunzipSync(compressed);
await mkdir(root, { recursive: true });
const codes = [];
let licensed = false;
for (let offset = 0; offset + 512 <= tar.length;) {
 const header = tar.subarray(offset, offset + 512);
 if (header.every(byte => byte === 0)) break;
 const name = header.subarray(0,100).toString().replace(/\0.*$/, '');
 const size = parseInt(header.subarray(124,136).toString().replace(/\0.*$/, '').trim(),8);
 if (!Number.isSafeInteger(size) || size < 0 || offset + 512 + size > tar.length) throw Error('Invalid package entry');
 const content = tar.subarray(offset + 512, offset + 512 + size);
 const match = name.match(/^package\/flags\/4x3\/([a-z]{2})\.svg$/);
 if (match) {
  const svg = content.toString('utf8');
  if (/<script\b|\bon\w+\s*=|(?:href|src)\s*=\s*["'](?:https?:|\/\/|javascript:)/i.test(svg)) throw Error('Non-local flag SVG: ' + name);
  await writeFile(new URL(match[1] + '.svg', root), content); codes.push(match[1]);
 } else if (name === 'package/LICENSE') { await writeFile(new URL('LICENSE', root), content); licensed = true; }
 offset += 512 + Math.ceil(size / 512) * 512;
}
if (!licensed || codes.length < 249) throw Error('Incomplete country flag package');
codes.sort();
await writeFile(new URL('codes.json', root), JSON.stringify(codes));
await writeFile(pinPath, JSON.stringify({ package: 'flag-icons', version: metadata.version, integrity, source: 'https://github.com/lipis/flag-icons', license: 'MIT' }, null, 2) + '\n');
console.log(`Vendored ${codes.length} local country flags from flag-icons ${metadata.version} into ${fileURLToPath(root)}`);

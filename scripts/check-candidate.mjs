// Read-only promotion check. Reports come from the trusted build and lab jobs.
// No artifact is executed, rebuilt, signed or uploaded by this script.
import {createHash} from 'node:crypto';
import {createReadStream} from 'node:fs';
import {readFile, lstat} from 'node:fs/promises';
import {join} from 'node:path';
import {pathToFileURL} from 'node:url';

const desktop = ['aot-identity', 'release-smoke', 'native-mount', 'unmount-retry'];
export const platforms = {
  'win-x64': ['QuicNet-win-x64.exe', desktop],
  'linux-x64': ['QuicNet-linux-x64.bin', desktop],
  'android-arm64': ['QuicNet-android-arm64.apk', ['apk-identity', 'physical-device', 'documents', 'suspend-resume']]
};
// Added platforms: a candidate without them is still valid, but one that includes them needs the same evidence.
export const optional = {
  'linux-arm64': ['QuicNet-linux-arm64.bin', desktop]
};
export const common = ['lan-pooling', 'vpn-policy', 'multiplexer', 'session-recovery', 'resumable-files',
  'critical-reliability', 'virtual-disk', 'webui-security', 'webui-status', 'aot-json', 'updates',
  'nostr-mailbox', 'nostr-trust', 'tor-privacy', 'watch-reliability', 'screen-audio', 'virtual-devices',
  'ChatIsolation', 'ChatOutbox', 'ChatReceipts', 'ChatSocial', 'ChatUsability', 'VirtualDisk', 'PhoneLayout'];

async function digest(path) {
  const info = await lstat(path);
  if (!info.isFile() || !info.size) throw new Error('Empty or invalid candidate file');
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(path)) hash.update(chunk);
  return hash.digest('hex');
}

function requireChecks(report, required) {
  for (const name of required) {
    if (report.checks?.[name] !== 'passed') throw new Error(`Missing or unsuccessful check: ${name}`);
  }
}

export async function checkCandidate(folder, revision, version, build) {
  if (!/^[a-f0-9]{40}$/.test(revision) || !/^\d+\.\d+\.\d+$/.test(version) || !Number.isSafeInteger(build) || build < 2 || build > 2100000000)
    throw new Error('Invalid candidate identity');
  const read = async name => JSON.parse(await readFile(join(folder, name + '.json'), 'utf8'));
  const manifest = await read('candidate');
  function verifyIdentity(report) {
    if (report.revision !== revision || report.version !== version || report.build !== build ||
        report.dirty !== false || report.configuration !== 'Release' || report.channel !== 'stable')
      throw new Error('Candidate revision, source state or build mismatch');
  }
  verifyIdentity(manifest);
  requireChecks(manifest, common);
  const present = Object.entries(optional).filter(([platform]) => manifest.artifacts?.[platform]);
  for (const [platform, [file, checks]] of [...Object.entries(platforms), ...present]) {
    const report = await read(platform);
    verifyIdentity(report);
    const sha256 = await digest(join(folder, file));
    if (report.platform !== platform || report.sha256 !== sha256 || manifest.artifacts?.[platform] !== sha256)
      throw new Error(`Artifact mismatch: ${platform}`);
    requireChecks(report, checks);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [, , folder, revision, version, build] = process.argv;
  await checkCandidate(folder, revision, version, Number(build));
  console.log('Candidate evidence matches the local packages.');
}

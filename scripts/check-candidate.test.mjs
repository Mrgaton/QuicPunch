import {test} from 'node:test';
import assert from 'node:assert/strict';
import {mkdtemp, writeFile, rm} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {createHash} from 'node:crypto';
import {checkCandidate, common, platforms} from './check-candidate.mjs';

test('candidate evidence requires complete reports and the exact tested bytes', async t => {
  const folder = await mkdtemp(join(tmpdir(), 'quicnet-evidence-'));
  t.after(() => rm(folder, {recursive:true, force:true}));
  const identity = {revision:'a'.repeat(40), version:'1.0.0', build:2, channel:'stable', dirty:false, configuration:'Release'};
  const checks = names => Object.fromEntries(names.map(name => [name, 'passed']));
  const manifest = {...identity, artifacts:{}, checks:checks(common)};
  const save = (name, data) => writeFile(join(folder, name + '.json'), JSON.stringify(data));
  const verify = () => checkCandidate(folder, identity.revision, identity.version, identity.build);
  let mobile;
  for (const [platform, [file, required]] of Object.entries(platforms)) {
    const bytes = 'synthetic-' + platform;
    await writeFile(join(folder, file), bytes);
    const sha256 = createHash('sha256').update(bytes).digest('hex');
    manifest.artifacts[platform] = sha256;
    const report = {...identity, platform, sha256, checks:checks(required)};
    if (platform === 'android-arm64') mobile = report;
    else await save(platform, report);
  }
  await save('candidate', manifest);
  await assert.rejects(verify, {code:'ENOENT'});
  await save('android-arm64', mobile);
  await verify();
  await save('candidate', {...manifest, checks:{...manifest.checks, 'lan-pooling':'skipped'}});
  await assert.rejects(verify, /lan-pooling/);
  await save('candidate', manifest);
  await writeFile(join(folder, platforms['linux-x64'][0]), 'changed');
  await assert.rejects(verify, /Artifact mismatch/);
});

import {readFileSync} from 'node:fs';
import {Script, createContext} from 'node:vm';
import assert from 'node:assert/strict';
import {attachApp} from '../Fixtures/WebAppRuntime.mjs';

const ids = ['savedObserved', 'savedDestination', 'savedCertHash', 'savedPorts', 'savedPortsHelp', 'savedPortMode', 'savedPeerModalError', 'savedName', 'savedAddresses', 'savedAddressesHelp', 'savedAddressMode', 'savedAddressFields', 'savedOnion', 'savedOnionField', 'savedNetworkType', 'savedAutoConnect', 'savedContinuousWanSearch', 'savedContinuousWanOption', 'savedLockEndpoints', 'savedPeerAdvanced', 'saveSavedPeerBtn', 'savedPeerModal', 'savedPeerModalTitle'];
const nodes = new Map(ids.map(id => {
  const classes = new Set();
  return [id, {value: '', textContent: '', disabled: false,
    classList: {add: name => classes.add(name), remove: name => classes.delete(name), contains: name => classes.has(name)}, focus() {}}];
}));
const card = {setAttribute() {}, removeAttribute() {}, focus() {}};
nodes.get('savedPeerModal').querySelector = () => card;
nodes.get('savedPeerModal').querySelectorAll = () => ids.filter(id => id !== 'savedPeerModal').map(id => nodes.get(id));
const requests = [];
const context = createContext({setTimeout() {}, document: {addEventListener() {}, getElementById: id => nodes.get(id)}, QP: {
  async api(path, options) { requests.push({path, body: JSON.parse(options.body)}); }, toast() {}
}});
attachApp(context);
new Script(readFileSync(new URL('../../QuicNet.Shared/wwwroot/dashboard.js', import.meta.url), 'utf8') + '\nrefreshDashboard = () => {};').runInContext(context);

context.openSavedPeerEditor({certHash: 'ab'.repeat(32), addresses: ['192.0.2.1'], ports: [443]});
for (const invalid of ['443abc', '1.5', '+443', '-443', '443-', '443--445', '1e3', '0', '65536', '450–443', '443-445abc', '', '9'.repeat(400)]) {
  nodes.get('savedPorts').value = invalid;
  nodes.get('savedPeerModalError').textContent = '';
  await context.saveSavedPeerEditor();
  assert.equal(requests.length, 0, 'Invalid ports submitted: ' + invalid);
  assert.match(nodes.get('savedPeerModalError').textContent, /puerto|Puerto/);
}
for (const [mode, text, expected] of [
  ['Range', '443 – 445', [443, 445]],
  ['Range', '1-65535', [1, 65535]],
  ['Multiple', '80, 443; 443 1000', [80, 443, 1000]],
  ['Multiple', '00080 65535', [80, 65535]],
  ['Single', '65535', [65535]]
]) {
  nodes.get('savedPortMode').value = mode;
  nodes.get('savedPorts').value = text;
  await context.saveSavedPeerEditor();
  assert.deepEqual(requests.at(-1).body.ports, expected);
  assert.equal(requests.at(-1).body.portMode, mode);
  assert.equal(nodes.get('saveSavedPeerBtn').disabled, false);
}
const sparsePorts = [80, 443, 2000, 6000, 9000];
context.openSavedPeerEditor({certHash: 'ab'.repeat(32), addresses: ['192.0.2.1', '2001:db8::1'], ports: sparsePorts, portMode: 'Multiple', lockEndpoints: true, autoConnect: true, continuousWanSearch: true});
assert.equal(nodes.get('savedPeerAdvanced').open, false);
await context.saveSavedPeerEditor();
assert.deepEqual(requests.at(-1).body.ports, sparsePorts, 'Saving a contact must keep a sparse list exact');
assert.equal(requests.at(-1).body.addressMode, 'Multiple');
assert.equal(requests.at(-1).body.lockEndpoints, true);
assert.equal(requests.at(-1).body.continuousWanSearch, true);
context.openSavedPeerEditor({certHash: 'cd'.repeat(32), ports: [443, 445], portMode: 'Range', networkType: 'Tor', onionAddress: 'fixture.onion', autoConnect: true, continuousWanSearch: true});
assert.equal(nodes.get('savedContinuousWanOption').hidden, true);
assert.equal(nodes.get('savedAddressFields').hidden, true);
assert.equal(nodes.get('savedPorts').value, '443-445');
await context.saveSavedPeerEditor();
assert.equal(requests.at(-1).body.continuousWanSearch, false);
assert.equal(requests.at(-1).body.addressMode, undefined);
assert.equal(requests.at(-1).body.portMode, 'Range');
console.log('PASS saved contact ports: exact integers, boundaries, invalid forms, deduplication and displayed range round-trip');

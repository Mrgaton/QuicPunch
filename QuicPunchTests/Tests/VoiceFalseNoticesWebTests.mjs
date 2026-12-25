// A rejected change must be shown as rejected: never as muted, stopped or saved.
import {readVoiceSource} from '../Fixtures/VoiceSource.mjs';
import {Script, createContext} from 'node:vm';
import assert from 'node:assert/strict';

const toasts = [];
let fail = true;
const context = createContext({
  document: { addEventListener() {}, getElementById: () => null, querySelectorAll: () => [], querySelector: () => null },
  window: {}, navigator: {}, console, crypto: globalThis.crypto, setTimeout, clearTimeout, performance,
  QP: {
    toast(text, kind) { toasts.push({text, kind}); },
    async api() { if (fail) throw new Error('fallo de prueba'); return {}; }
  }
});
// These belong to the page around the controls: the video tiles and the browser capture.
const source = readVoiceSource().replaceAll("removeScreenTile('local');", 'void 0;').replaceAll('clearDecoderWarnings(true);', 'void 0;')
  .replaceAll('stopScreenAudioCapture();', 'void 0;');
new Script(source.replace(/\}\)\(\);\s*$/, `
  renderVoice = () => {}; refreshVoice = async () => {};
  stopCanvasFrameExtraction = async () => {}; resolvePeerName = () => 'Ana';
  globalThis.test = { toggleOutboundMute, togglePeerMute, setPeerVolume, setMasterVolume, stopScreenShareCore,
    share(kind) { nativeSharing = true; localVideoKind = kind; voiceState = {isScreenSharing: true, masterVolume: 1}; },
    get state() { return {nativeSharing, sharing: voiceState.isScreenSharing, kind: localVideoKind, master: voiceState.masterVolume,
      outbound: localOutboundMutes.get('a'), muted: localPeerMutes.get('a'), volume: localPeerVolumes.get('a')}; } };
})();`)).runInContext(context);
const {test} = context;

test.share('camera');
await test.toggleOutboundMute('a');
assert.equal(test.state.outbound, false, 'the microphone is still being sent');
assert.match(toasts.at(-1).text, /sigue activo/);
await test.togglePeerMute('a');
assert.equal(test.state.muted, false);
await test.setPeerVolume('a', 0.2);
assert.equal(test.state.volume, undefined);
await test.setMasterVolume(0.3);
assert.equal(test.state.master, 1);
await test.stopScreenShareCore();
assert.deepEqual([test.state.nativeSharing, test.state.sharing, test.state.kind], [true, true, 'camera'], 'the camera is still shown as on');
assert.ok(toasts.every(toast => toast.kind === 'error'), 'no success notice after a failure');

fail = false; toasts.length = 0;
await test.toggleOutboundMute('a');
await test.stopScreenShareCore();
assert.equal(test.state.outbound, true);
assert.equal(test.state.sharing, false);
assert.deepEqual(toasts.map(toast => toast.text), ['Tu micrófono está silenciado para Ana', 'Cámara desactivada']);
console.log('PASS rejected call controls keep and announce their real state.');

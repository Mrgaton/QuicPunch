import assert from 'node:assert/strict';
import '../../QuicNet.Shared/wwwroot/call-codecs.js';
import '../../QuicNet.Shared/wwwroot/call-screen-quality.js';

const { screenCodecDefinitions, codecMaskBit } = QuicNetMedia.callCodecs;
const all = screenCodecDefinitions.reduce((mask, codec) => mask | codecMaskBit(codec.id), 0);
const h264 = codecMaskBit(1);
const calls = [
  { peerId: 'a', screenDecoderCodecMask: all, screenDecoderHardwarePreferenceMask: all },
  { peerId: 'b', screenDecoderCodecMask: all, screenDecoderHardwarePreferenceMask: h264 }
];
const encoders = screenCodecDefinitions.map(({name}) => ({
  Codec: name, Id: name, Available: true, Hardware: ['h264', 'hevc'].includes(name)
}));
const config = { content: 'auto', codec: 'h264', codecExplicit: false };
const roomState = { screenShareConfig: config, voiceState: { activeCalls: calls }, nativeCapabilities: { nativeEncoders: encoders } };
const { screenTransmission, cameraTransmission } = QuicNetMedia.createScreenQuality({
  roomState, activeCallsList: () => [], normalizePeerId: id => id, resolvePeerName: id => id,
  localScreenAllowed: new Map(), screenReception: new Map(), remoteScreenCodecCapabilities: new Map()
});
const send = target => screenTransmission(target, {width: 1920, height: 1080});
assert.equal(send().codec, 'hevc', 'One GPU receiver suffices even if H.264 accelerates on both');
assert.equal(send().fps, 30, 'The software receiver still limits automatic FPS');
assert.equal(send('b').codec, 'h264', 'Only the targeted receiver counts');
encoders.find(e => e.Codec === 'av1').Hardware = true;
assert.equal(cameraTransmission().codec, 'av1');
calls[1].screenDecoderCodecMask = h264;
assert.equal(send().codec, 'h264', 'Never exclude a receiver for efficiency');
calls[1].screenShareAllowed = false;
assert.equal(send().codec, 'av1');
calls[0].screenDecoderHardwarePreferenceMask = null;
assert.equal(send().codec, 'h264', 'Conservative fallback without GPU evidence');
roomState.mediaEvidence = { peers: [{peerId: 'a', capabilities: {hardwareMask: all}}] };
assert.equal(send().codec, 'av1');
config.codecExplicit = true;
assert.equal(send().codec, 'h264', 'Manual choice takes precedence');

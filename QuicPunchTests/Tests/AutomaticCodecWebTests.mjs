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

// Above 60 FPS everything on the way has to keep up: the shared screen, its encoder and the screen of whoever watches.
{
  const call = peerId => ({ peerId, screenDecoderCodecMask: h264, screenDecoderHardwarePreferenceMask: h264 });
  const pixels = (width, height, fps) => width * height * fps;
  const nvenc = { Codec: 'h264', Id: 'h264_nvenc', Available: true, Hardware: true, PixelRate: pixels(1920, 1080, 400) };
  function recommend({ refresh = 144, displays = [144], encoder = {}, peers = [], loss = 0, size = { width: 1920, height: 1080 }, reception, share = { content: 'auto' } } = {}) {
    const activeCalls = displays.map((_, i) => ({ ...call('p' + i), network: { lossPercent: loss } }));
    const { planTransmission } = QuicNetMedia.createScreenQuality({
      roomState: { screenShareConfig: { codec: 'h264', codecExplicit: false, ...share }, voiceState: { activeCalls }, nativeCapabilities: { nativeEncoders: [{ ...nvenc, ...encoder }] },
        mediaEvidence: { peers: displays.map((displayFps, i) => ({ peerId: 'p' + i, name: 'P' + i, capabilities: { displayFps }, ...peers[i] })) } },
      activeCallsList: () => [], normalizePeerId: id => id, resolvePeerName: id => id, localScreenAllowed: new Map(),
      screenReception: new Map(reception ? [['p0', { at: performance.now(), status: reception }]] : []), remoteScreenCodecCapabilities: new Map() });
    const plan = planTransmission('', { ...size, fps: refresh ?? undefined, exact: true });
    return { text: `${plan.profile.height}@${plan.profile.fps}`, plan };
  }
  const check = (expected, options, reason) => assert.equal(recommend(options).text, expected, reason);
  check('1080@144', {}, 'Everything reaches 144');
  check('1080@144', { refresh: 143 }, 'Windows reports 143 for 143.9 Hz');
  check('1080@120', { displays: [120] }, 'The screen of the viewer limits the rate');
  check('1080@120', { displays: [240, 119] }, 'The slowest viewer decides');
  check('1080@60', { displays: [60] }, 'A 60 Hz viewer gains nothing');
  check('1080@60', { displays: [144, undefined] }, 'A version that does not say its rate keeps 60');
  check('1080@60', { displays: [] }, 'Nobody is watching yet');
  check('1080@60', { refresh: 60 }, 'The shared screen has no more pictures');
  check('1080@60', { refresh: null }, 'A window has no known rate');
  check('1080@60', { encoder: { PixelRate: undefined } }, 'The encoder has not been measured');
  check('1080@60', { encoder: { PixelRate: pixels(1920, 1080, 130) } }, 'The encoder has no room to spare');
  check('1080@90', { encoder: { PixelRate: pixels(1920, 1080, 160) } }, 'The encoder reaches part of the way');
  check('1080@60', { loss: 1.5 }, 'A connection with losses is not asked for more');
  check('1080@60', { peers: [{ comfortableFps: 60 }] }, 'It already fell behind in this call');
  check('1080@60', { reception: { bottleneck: 'presentation', sample: { ingressFps: 120 } } }, 'Falling behind at 120 returns to 60, not to 30');
  check('720@30', { reception: { bottleneck: 'decoding', sample: { ingressFps: 60 } } }, 'Falling behind at 60 still lowers more');
  const announced = profile => [{ capabilities: { displayFps: 120, profiles: [{ codecId: 1, mode: 'hardware', source: 'mediacodec', ...profile }] } }];
  check('1080@60', { peers: announced({ width: 1920, height: 1080, fps: 60 }) }, 'A phone says what its decoder reaches');
  check('1080@120', { peers: announced({ width: 1920, height: 1080, fps: 120 }) }, 'Decoder and screen of a phone');
  const wide = { width: 2560, height: 1440 }, seen = fps => [{ verifiedProfiles: [{ codecId: 1, width: 2560, height: 1440, fps }] }];
  check('1080@144', { size: wide }, 'Nobody has shown 1440p yet');
  check('1440@60', { size: wide, peers: seen(60) }, 'A proven larger picture comes before the rate');
  check('1440@144', { size: wide, peers: seen(144), encoder: { PixelRate: pixels(2560, 1440, 250) } }, 'Both, once proven');
  check('1080@60', { share: { content: 'motion' } }, 'The other priorities stay as they say');
  assert.equal(recommend().plan.profile.automaticFps, true);
  assert.equal(recommend({ share: { content: 'custom', resolution: '1080', fps: 144 } }).plan.profile.automaticFps, false, 'A chosen rate is never lowered by itself');
  assert.deepEqual(recommend({ displays: [60] }).plan.limitedBy.map(peer => peer.name), ['P0'], 'The reason is explained');
  assert.deepEqual(recommend({ displays: [undefined] }).plan.limitedBy, [], 'Not knowing is not a reason');
}

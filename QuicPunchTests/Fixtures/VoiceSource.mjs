import {readFileSync} from 'node:fs';

// VM tests and instrumented browser routes use the same script order as index.html.
export function readVoiceSource() {
  return ['screen-audio-capture.js', 'screen-audio-playback.js', 'call-choices.js', /* Native surface bridge loads separately from index.html. */ 'screen-source-picker.js',
    'call-codecs.js', 'call-codec-diagnostics.js', 'call-screen-quality.js', 'call-settings.js', 'call-capture-setup.js',
    'call-screen-viewer.js', 'call-video-delay.js', 'call-remote-screen.js', 'call-devices.js', 'call-floating.js', 'call-incoming.js', 'call-shares.js',
    'voice.js']
    .map(file => readFileSync(new URL('../../QuicNet.Shared/wwwroot/' + file, import.meta.url), 'utf8')).join('\n');
}

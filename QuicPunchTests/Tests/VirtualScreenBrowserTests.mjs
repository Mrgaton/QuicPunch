// The screen with the shape of the phone: asking the other computer to install it, moving there and turning the phone.
import assert from 'node:assert/strict';
import { readVoiceSource } from '../Fixtures/VoiceSource.mjs';
import { closeBrowserFixture, launchBrowser, startPreviewServer } from '../Fixtures/BrowserFixture.mjs';

const peerId = '00000000-0000-0000-0000-000000000001', id = '00000000-0000-0000-0000-000000000099';
const server = startPreviewServer([]);
let browser;
try {
  browser = await launchBrowser();
  const page = await browser.newPage({ viewport: { width: 412, height: 915 }, isMobile: true, hasTouch: true });
  const errors = [], sent = [], scales = [];
  page.on('pageerror', error => errors.push(error.message));
  let live = true;
  await page.routeWebSocket(/.*/, socket => {
    const upstream = socket.connectToServer();
    upstream.onMessage(message => { if (live) socket.send(message); });
  });
  const session = { id, peerId, peerName: 'Ana', incoming: false, active: true, fullKeyboard: true, scaling: { levels: 3, level: 0, percents: [100, 150, 175] } };
  let state = { revision: 0, session: null };
  await page.route('**/voice.js', route => route.fulfill({ contentType: 'text/javascript', body: readVoiceSource().replace(/\}\)\(\);\s*$/,
    `window.showTestScreen = () => {
      onScreenShareStarted({ peerId: '${peerId}', peerName: 'Ana', width: 1920, height: 1080, codecId: 1, fps: 60, kind: 'screen', streamId: 'test' });
      activeScreenStreams.get(normalizePeerId('${peerId}')).loadingEl.classList.add('hidden');
    };})();`) }));
  await page.route('**/api/voice/remote-input', async route => {
    if (route.request().method() === 'POST') {
      const data = route.request().postDataJSON();
      if (data.action === 'request') state = { revision: state.revision + 1, session: { ...session } };
      if (data.action === 'scale') scales.push(data.level);
    }
    await route.fulfill({ json: state });
  });
  const current = { Codec: 'h264', Width: 1920, Height: 1080, Fps: 60, Bitrate: 12000000, Encoder: 'h264_nvenc', Preset: 'balanced',
    RateControl: 'vbr', Quality: 23, KeyFrameIntervalMs: 0, BufferMs: 100, Source: 'desktop' };
  let virtual = 'missing', revision = 1;
  await page.route('**/api/voice/screen-share/remote', async route => {
    const data = route.request().postDataJSON();
    if (data.action !== 'capabilities') sent.push(data);
    if (data.action === 'install-virtual-screen') virtual = 'asking';
    if (data.action === 'configure') {
      current.Source = data.settings.Source;
      revision++;
      // The new picture ends the previous control, as in the real computer.
      state = { revision: state.revision + 1, session: null };
      await page.evaluate(value => QP.emit('remote_input_state', value), state);
    }
    await route.fulfill({ json: { Success: true, Code: 'Completed', Capabilities: { Version: 1, Revision: revision, Backend: 'native', Sharing: true,
      CanStart: true, CanConfigure: true, AdministersScreen: true, Codecs: ['h264'], Encoders: ['h264_nvenc'], Heights: [720, 1080, 1440, 2160],
      FrameRates: [30, 60], MinBitrate: 500000, MaxBitrate: 100000000, Presets: ['balanced'], RateControls: ['cbr', 'vbr', 'crf'], MinQuality: 0,
      MaxQuality: 51, MinKeyFrameIntervalMs: 0, MaxKeyFrameIntervalMs: 5000, MinBufferMs: 16, MaxBufferMs: 250, Current: { ...current }, HeightLimit: 1080,
      VirtualScreen: virtual, Displays: [{ Id: 'desktop', Name: 'Todas las pantallas', Width: 1920, Height: 1080 },
        { Id: 'display:1', Name: 'Pantalla 1 · principal', Width: 1920, Height: 1080 }] } } });
  });
  await page.goto(await server.ready + 'call.html');
  await page.waitForFunction(() => window.showTestScreen && QP.state.status);
  await page.route('**/api/voice/state', route => route.fulfill({ json: { activeCalls: [{ peerId, peerName: 'Ana' }] } }));
  live = false;
  await page.evaluate(peerId => {
    QP.state.status.activeVoiceCalls = [{ peerId, peerName: 'Ana' }];
    QP.navigate('voice');
    QP.emit('status_updated', QP.state.status);
    showTestScreen();
  }, peerId);
  const tile = page.locator(`.screen-tile[data-stream-peer-id="${peerId}"]`), select = tile.getByRole('combobox', { name: 'Cambiar de pantalla' });
  await tile.getByRole('button', { name: 'Solicitar control' }).click();
  await tile.locator('.remote-bar').waitFor();
  await select.waitFor();
  const options = await select.locator('option').allTextContents();
  assert.deepEqual(options, ['Pantalla del equipo · 1920×1080', 'Adaptada a este dispositivo'], 'One monitor and the adapted screen are the two modes');
  if (process.env.QUICNET_SHOTS) await page.screenshot({ path: process.env.QUICNET_SHOTS + '/virtual-missing.png' });

  // The first time it is not there: the question goes to the other computer and the picture does not change yet.
  await select.selectOption({ label: 'Adaptada a este dispositivo' });
  await page.locator('.toast').filter({ hasText: 'Acepta la instalación' }).waitFor();
  assert.deepEqual(sent.map(item => item.action), ['install-virtual-screen']);
  assert.equal(await select.inputValue(), 'desktop');
  await page.waitForTimeout(2500);
  assert.equal(sent.length, 1, 'Nothing changes while the question is on the screen');
  virtual = 'ready';
  const until = async (condition, message) => { for (let i = 0; i < 80 && !condition(); i++) await page.waitForTimeout(100); assert.ok(condition(), message); };
  await until(() => sent.length === 2, 'The phone moves there by itself once installed');
  const settings = sent[1].settings, shape = /^virtual:(\d+)x(\d+)$/.exec(settings.Source);
  assert.ok(shape && Math.abs(shape[1] / shape[2] / (412 / 915) - 1) < 0.01, `The shape is not the one of the phone: ${settings.Source}`);
  assert.equal(settings.Width, settings.Height * 16 / 9);
  assert.ok(settings.Height >= 1080);
  await until(() => scales.at(-1) === 2, 'The text of an adapted screen is readable on a phone');
  await tile.locator('.remote-bar').waitFor();
  await until(() => state.session?.active, 'The control continues');
  await page.waitForFunction(() => document.querySelector('[aria-label="Cambiar de pantalla"]').value.startsWith('virtual:'));
  if (process.env.QUICNET_SHOTS) await page.screenshot({ path: process.env.QUICNET_SHOTS + '/virtual-tall.png' });

  await page.setViewportSize({ width: 915, height: 412 });
  await page.evaluate(() => {
    if (screen.width < screen.height) Object.defineProperties(screen, { width: { value: 915, configurable: true }, height: { value: 412, configurable: true } });
    screen.orientation.dispatchEvent(new Event('change'));
  });
  await until(() => sent.length === 3, 'Turning the phone turns the screen');
  assert.match(sent[2].settings.Source, /^virtual:\d{4}x1080$/);
  await until(() => state.session?.active, 'The control continues after turning');
  if (process.env.QUICNET_SHOTS) await page.screenshot({ path: process.env.QUICNET_SHOTS + '/virtual-wide.png' });

  // Back to the real one.
  await page.waitForFunction(() => { const s = document.querySelector('[aria-label="Cambiar de pantalla"]'); return !s.disabled && s.value.startsWith('virtual:'); });
  const folded = tile.getByRole('button', { name: 'Mostrar controles', exact: true });
  if (await folded.isVisible()) await folded.tap();
  scales.length = 0;
  await select.selectOption({ label: 'Pantalla del equipo · 1920×1080' });
  await until(() => sent.length === 4 && sent[3].settings.Source === 'desktop', 'The other mode is one choice away');
  await page.waitForTimeout(500);
  assert.deepEqual(scales, [], 'The text of the monitors keeps its size');
  assert.deepEqual(errors, []);
  console.log('PASS virtual screen: installation, shape, readable text, turning, way back');
} finally {
  await closeBrowserFixture(browser, server);
}

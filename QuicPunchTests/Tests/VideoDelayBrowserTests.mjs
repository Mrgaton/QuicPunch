// The delay of a shared screen: opened from the menu of the video, over the picture, with what each side measures.
import assert from 'node:assert/strict';
import { mkdirSync } from 'node:fs';
import { readVoiceSource } from '../Fixtures/VoiceSource.mjs';
import { closeBrowserFixture, launchBrowser, startPreviewServer } from '../Fixtures/BrowserFixture.mjs';

const ana = '00000000-0000-0000-0000-000000000001', luis = '00000000-0000-0000-0000-000000000002';
const time = p50Ms => ({ samples: 100, p50Ms, p95Ms: p50Ms * 2 });
const stream = { peerId: ana, mode: 'hardware', width: 1920, height: 1080, presented: 10, codecId: 1, fps: 120, bitrate: 1e7,
  timing: { decodedFps: 120, presentedFps: 120, receiveQueue: time(12.4), decode: time(2), presentation: time(3) } };
const server = startPreviewServer([]);
let browser;
try {
  browser = await launchBrowser();
  const page = await browser.newPage({ viewport: { width: 1200, height: 800 } });
  const errors = [], layouts = [];
  let snapshot, asked = 0;
  page.on('pageerror', error => errors.push(error.message));
  await page.routeWebSocket(/.*/, socket => { socket.connectToServer().onMessage(() => {}); }); // The preview has no call and would end this one.
  await page.route('**/api/voice/native-video*', route => { asked++; return route.fulfill({ json: snapshot }); });
  await page.route('**/api/voice/native-video/layout', route => { layouts.push(route.request().postDataJSON()); return route.fulfill({ json: { success: true } }); });
  await page.route('**/voice.js', route => route.fulfill({ contentType: 'text/javascript', body: readVoiceSource().replace(/\}\)\(\);\s*$/, `window.showTestScreen = (peerId, local) => {
    voiceState.activeCalls = [{ peerId: '${ana}', peerName: 'Ana', network: { rttMs: 30 } }];
    if (local) createOrUpdateScreenTile('local', 'Tú · Pantalla', 1920, 1080, 1, 60, true);
    else onScreenShareStarted({ peerId, peerName: 'Ana', width: 1920, height: 1080, codecId: 1, fps: 120, kind: 'screen', streamId: 'test' });
  };})();`) }));
  const local = { available: true, decoders: [] };
  snapshot = { local, peers: [{ peerId: ana, name: 'Ana', receivedTiming: { generation: 1, encodeMs: 6, queueMs: 1, networkMs: 31 } }], streams: [stream] };
  await page.goto(await server.ready + 'call.html');
  await page.waitForFunction(() => window.showTestScreen);
  await page.evaluate(id => window.showTestScreen(id), ana);
  const tile = id => page.locator(`.screen-tile[data-stream-peer-id="${id}"]`), panel = page.locator('.video-delay-panel');
  const choose = async id => {
    await tile(id).locator('.screen-tile-body').click({ button: 'right' });
    await page.locator('.context-menu').getByText('Ver retardo', { exact: true }).click();
  };
  const rows = () => panel.locator('dl').evaluate(list => [...list.querySelectorAll('dd')].map(item => item.textContent));
  const titled = text => page.waitForFunction(value => document.querySelector('.video-delay-panel strong')?.textContent === value, text);

  await page.waitForTimeout(300);
  const before = asked;
  await page.waitForTimeout(1300);
  assert.equal(asked, before, 'Nothing is asked for while it is closed');
  await choose(ana);
  await titled('Retardo: 55 ms');
  assert.deepEqual(await rows(), ['6 ms', '1 ms', '31 ms', '12 ms', '5 ms']);
  assert.equal(await panel.locator('p').textContent(), 'Va bien: casi no se nota.');
  await page.waitForFunction(() => document.querySelector('.video-delay-panel .video-delay-bar').getBoundingClientRect().width > 0);
  const box = await panel.boundingBox();
  await page.waitForTimeout(200);
  const hole = layouts.filter(item => item.peerId === ana).at(-1)?.overlays?.find(item => Math.abs(item.x - box.x) < 1 && Math.abs(item.y - box.y) < 1);
  assert.ok(hole && Math.abs(hole.width - box.width) < 1, 'The native picture would cover the panel');

  // It follows the measurements and says what to do about the slowest stage.
  stream.timing.receiveQueue = time(350);
  await titled('Retardo: 393 ms');
  assert.match(await panel.locator('p').textContent(), /margen que evita los cortes/);
  mkdirSync('.artifacts/video-delay', { recursive: true });
  await page.screenshot({ path: '.artifacts/video-delay/desktop.png' });

  // An older version does not send its part: the rest is still useful and nothing is invented.
  delete snapshot.peers[0].receivedTiming; stream.timing.receiveQueue = time(12);
  await titled('Retardo: al menos 32 ms');
  assert.deepEqual(await rows(), ['Sin medir', 'Sin medir', '15 ms', '12 ms', '5 ms']);
  assert.equal(await panel.locator('p').textContent(), 'Ana no envía sus tiempos: falta lo que tarda su equipo.');

  for (const width of [390, 320]) {
    await page.setViewportSize({ width, height: 700 });
    await page.waitForTimeout(150);
    const [inside, outside] = [await panel.boundingBox(), await tile(ana).boundingBox()];
    assert.ok(inside.x >= outside.x && inside.x + inside.width <= outside.x + outside.width && inside.y >= outside.y, `The panel leaves the video at ${width}px`);
    await page.screenshot({ path: `.artifacts/video-delay/${width}.png` });
  }
  await page.setViewportSize({ width: 1200, height: 800 });
  await panel.getByRole('button', { name: 'Cerrar el retardo del vídeo' }).click();
  assert.equal(await panel.count(), 0);

  // What we send: the person it reaches last.
  const sent = (peerId, name, networkMs, sample) => ({ peerId, name, sentTiming: { generation: 1, encodeMs: 4, queueMs: 0, networkMs }, reception: { sample } });
  snapshot = { local, peers: [sent(ana, 'Ana', 10, { waitMs: 5, showMs: 3 }), sent(luis, 'Luis', 90, { waitMs: 20, showMs: 6 })], streams: [] };
  await page.evaluate(() => window.showTestScreen('local', true));
  await choose('local');
  await titled('Retardo: 120 ms');
  assert.equal(await panel.locator('p').textContent(), 'Con Luis, a quien le llega más tarde. Lo que más tarda es la conexión entre los dos equipos.');
  snapshot = { local, peers: [], streams: [] };
  await page.waitForFunction(() => document.querySelector('.video-delay-panel p').textContent === 'Nadie está viendo este vídeo.');
  await choose('local');
  assert.equal(await panel.count(), 0, 'The same entry closes it');
  assert.deepEqual(errors, []);
  console.log('PASS video delay: menu, hole in the native picture, advice, older versions, narrow screens and the slowest viewer');
} finally { await closeBrowserFixture(browser, server); }

// Mouse of a computer that controls another one: several buttons, both wheels and the captured mode.
import assert from 'node:assert/strict';
import { readVoiceSource } from '../Fixtures/VoiceSource.mjs';
import { closeBrowserFixture, launchBrowser, startPreviewServer } from '../Fixtures/BrowserFixture.mjs';

const peerId = '00000000-0000-0000-0000-000000000001', id = '00000000-0000-0000-0000-000000000099';
const server = startPreviewServer([]);
let browser;
try {
  browser = await launchBrowser();
  const page = await browser.newPage({ viewport: { width: 1200, height: 800 } });
  const errors = [], packets = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.routeWebSocket(/.*/, socket => {
    const upstream = socket.connectToServer();
    upstream.onMessage(() => {}); // The preview has no call and would end this one.
    socket.onMessage(message => {
      const packet = typeof message === 'string' ? JSON.parse(message) : {};
      if (packet.command !== 'remote-input') { upstream.send(message); return; }
      packets.push({ at: Date.now(), inputs: packet.data.inputs });
      socket.send(JSON.stringify({ type: 'response', id: packet.id, success: true, data: {} }));
    });
  });
  await page.route('**/voice.js', route => route.fulfill({ contentType: 'text/javascript',
    body: readVoiceSource().replace(/\}\)\(\);\s*$/, `window.showTestScreen = () => {
      onScreenShareStarted({ peerId: '${peerId}', peerName: 'Ana', width: 1280, height: 720, codecId: 1, fps: 60, kind: 'screen', streamId: 'test' });
      activeScreenStreams.get(normalizePeerId('${peerId}')).loadingEl.classList.add('hidden');
    };})();`) }));
  let state = { revision: 0, session: null };
  await page.route('**/api/voice/remote-input', route => route.fulfill({ json: state }));
  const emit = async session => {
    state = { revision: state.revision + 1, session };
    await page.evaluate(value => QP.emit('remote_input_state', value), state);
  };
  await page.goto(await server.ready + 'call.html');
  await page.waitForFunction(() => window.showTestScreen);
  await page.evaluate(() => window.showTestScreen());
  const session = { id, peerId, peerName: 'Ana', incoming: false, active: true, automatic: false, fullKeyboard: true };
  await emit(session);
  const tile = page.locator('.screen-tile').first(), body = tile.locator('.screen-tile-body');
  const button = name => tile.getByRole('button', { name, exact: true });
  await button('Controlar').click();
  await page.waitForFunction(() => document.querySelector('.is-driving-screen'));

  // What was sent since the last call, once it has had time to leave.
  let seen = 0;
  const sent = async () => {
    await page.waitForTimeout(120);
    const inputs = packets.slice(seen).flatMap(packet => packet.inputs);
    seen = packets.length;
    return inputs;
  };
  const pressed = inputs => inputs.filter(input => input.kind !== 'move').map(input => [input.kind, input.button]);
  const box = await body.boundingBox(), x = box.x + box.width / 2, y = box.y + box.height / 2;
  await page.mouse.move(x, y);

  // An older computer gets what it has always understood.
  await sent();
  await page.mouse.wheel(30, 0);
  await page.mouse.wheel(0, 30);
  const old = await sent();
  assert.deepEqual(old.filter(input => input.kind === 'scroll').map(input => [input.delta, input.horizontal]), [[120, undefined]]);
  assert.equal(await button('Capturar ratón').isVisible(), false, 'Older computers cannot use steps without a position');

  await emit({ ...session, mouse: 2 });
  await page.mouse.down();
  await page.mouse.down({ button: 'right' });
  await page.mouse.move(x + 20, y);
  await page.mouse.up();
  await page.mouse.up({ button: 'right' });
  const both = await sent();
  assert.deepEqual(pressed(both), [['down', 0], ['down', 2], ['up', 0], ['up', 2]], 'A second button counts while the first is held');
  assert.ok(both.every(input => input.x > 0 && input.x < 1 && !input.relative));

  const cdp = await page.context().newCDPSession(page);
  const side = (type, name, buttons) => cdp.send('Input.dispatchMouseEvent', { type, button: name, buttons, x, y, clickCount: 1 });
  const address = page.url();
  await side('mousePressed', 'back', 8);
  await side('mouseReleased', 'back', 0);
  await side('mousePressed', 'forward', 16);
  await side('mouseReleased', 'forward', 0);
  assert.deepEqual(pressed(await sent()), [['down', 3], ['up', 3], ['down', 4], ['up', 4]]);
  assert.equal(page.url(), address, 'The side buttons must not leave the call');

  await page.mouse.wheel(0, 120);
  await page.mouse.wheel(60, 0);
  // The browser of the tests turns every wheel event into a whole step, so a touchpad has to be imitated here.
  await body.evaluate((node, [clientX, clientY]) => node.dispatchEvent(new WheelEvent('wheel', { deltaY: -12, clientX, clientY, bubbles: true, cancelable: true })), [x, y]);
  const wheels = (await sent()).filter(input => input.kind === 'scroll');
  assert.ok(wheels.some(input => input.delta > 0 && !input.horizontal) && wheels.some(input => input.delta > 0 && input.horizontal) &&
    wheels.some(input => input.delta < 0 && input.delta > -120), 'Both wheels and parts of a step: ' + JSON.stringify(wheels));

  // Movement leaves in a few milliseconds and stays below what the other computer accepts.
  await page.evaluate(() => new Promise(done => {
    const target = document.querySelector('.is-driving-screen .screen-tile-body'), end = performance.now() + 1000;
    let i = 0;
    const step = setInterval(() => {
      target.dispatchEvent(new PointerEvent('pointermove', { pointerId: 77, pointerType: 'mouse', clientX: 300 + ++i % 300, clientY: 400, bubbles: true }));
      if (performance.now() > end) { clearInterval(step); done(); }
    }, 1);
  }));
  const moves = (await sent()).length;
  assert.ok(moves > 70 && moves < 400, 'Movement is paced: ' + moves);

  // Captured: steps instead of positions, with the keys held down as well.
  await button('Capturar ratón').click();
  await page.waitForFunction(() => document.pointerLockElement);
  const fullKeyboard = on => tile.locator(`button[aria-pressed=${on}]`, { hasText: 'Teclado completo' }).waitFor({ timeout: 5000 });
  await fullKeyboard(true);
  await sent();
  for (const delta of [[10, 0], [25, 5], [-5, 5]]) await cdp.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: x + delta[0], y: y + delta[1] });
  await side('mousePressed', 'left', 1);
  await side('mouseReleased', 'left', 0);
  await page.keyboard.down('w');
  await page.keyboard.up('w');
  const captured = await sent();
  assert.ok(captured.some(input => input.kind === 'move' && (input.dx || input.dy)), 'Steps: ' + JSON.stringify(captured));
  assert.ok(captured.filter(input => ['move', 'down', 'up'].includes(input.kind)).every(input => input.relative && input.x === undefined));
  assert.deepEqual(captured.filter(input => input.key).map(input => [input.kind, input.key]), [['keydown', 'KeyW'], ['keyup', 'KeyW']]);

  await side('mousePressed', 'left', 1);
  await page.keyboard.press('Control+Alt+Shift+Escape');
  await page.waitForFunction(() => !document.pointerLockElement);
  const before = seen;
  const released = () => packets.slice(before).some(packet => packet.inputs.some(input => input.kind === 'release'));
  for (let i = 0; i < 50 && !released(); i++) await page.waitForTimeout(100);
  assert.ok(released(), 'Nothing may stay pressed after leaving');
  await fullKeyboard(false);
  assert.equal(await tile.evaluate(node => node.classList.contains('is-driving-screen')), true, 'The control goes on');

  await button('Capturar ratón').click();
  await page.waitForFunction(() => document.pointerLockElement);
  await emit(null);
  await page.waitForFunction(() => !document.pointerLockElement);
  assert.deepEqual(errors, []);
  console.log('PASS remote mouse: several buttons, side buttons, wheels, pacing and captured mode');
} finally {
  await closeBrowserFixture(browser, server);
}

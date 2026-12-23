import assert from 'node:assert/strict';
import { readVoiceSource } from '../Fixtures/VoiceSource.mjs';
import { closeBrowserFixture, launchBrowser, startPreviewServer } from '../Fixtures/BrowserFixture.mjs';

const peerId = '00000000-0000-0000-0000-000000000001';
const id = '00000000-0000-0000-0000-000000000099';
const server = startPreviewServer([]);
let browser;
try {
  browser = await launchBrowser();
  const page = await browser.newPage({ viewport: { width: 430, height: 860 }, isMobile: true, hasTouch: true });
  const errors = [], posts = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.addInitScript(() => {
    window.testClipboard = '';
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
      readText: async () => window.testClipboard, writeText: async text => { window.testClipboard = text; }
    } });
  });
  let state = { revision: 0, session: null };
  const setup = `window.showTestScreen = () => {
    const entry = createOrUpdateScreenTile('${peerId}', 'Ana', 1280, 720, 1, 30, false);
    entry.loadingEl.classList.add('hidden');
  };})();`;
  await page.route('**/voice.js', route => route.fulfill({
    contentType: 'text/javascript', body: readVoiceSource().replace(/\}\)\(\);\s*$/, setup)
  }));
  await page.route('**/api/voice/remote-input', async route => {
    if (route.request().method() === 'POST') {
      const data = route.request().postDataJSON();
      posts.push(data);
      if (data.action === 'request' || data.action === 'request-with-capture') state = {
        revision: state.revision + 1, session: { id, peerId, peerName: 'Ana', active: false, incoming: false }
      };
      if (data.action === 'accept') state = { revision: state.revision + 1, session: { ...state.session, active: true } };
      if (data.action === 'clipboard-toggle') state = {
        revision: state.revision + 1, session: { ...state.session, clipboardEnabled: data.enabled }
      };
      if (data.action === 'stop') state = { revision: state.revision + 1, session: null };
    }
    await route.fulfill({ json: state });
  });
  const emit = async session => {
    state = { revision: state.revision + 1, session };
    await page.evaluate(value => QP.emit('remote_input_state', value), state);
  };
  const notice = (incoming, active, administrator = false) => ({ id, peerId, peerName: 'Ana', incoming, active, administrator });
  const inputRequest = async kind => (await page.waitForResponse(response => {
    const request = response.request();
    return request.method() === 'POST' &&
    request.url().endsWith('/api/voice/remote-input') &&
      request.postDataJSON().inputs?.some(event => event.kind === kind);
  })).request().postDataJSON();
  const url = await server.ready;
  await page.goto(url + 'call.html');
  await page.waitForFunction(() => window.showTestScreen);
  const dialog = page.locator('#remoteInputConsent'), allow = page.locator('#remoteInputAccept'), stop = page.locator('#remoteInputStop');

  await emit(notice(true, false));
  assert.equal(await dialog.isVisible(), false);
  await page.locator('#remoteInputReview').click();
  assert.equal(await allow.isDisabled(), true);
  assert.equal(await page.locator('#remoteInputClose').evaluate(button => button === document.activeElement), true);
  assert.deepEqual(posts, []);
  await page.locator('#remoteInputPermission').check();
  await allow.click();
  await dialog.waitFor({ state: 'hidden' });
  assert.deepEqual(posts.at(-1), { action: 'accept', id, confirmed: true });
  assert.match(await page.locator('#remoteInputStatus').textContent(), /Ctrl \+ Alt \+ F12/);
  await stop.click();
  await stop.waitFor({ state: 'hidden' });

  await emit(notice(true, true, true));
  assert.equal(await dialog.isVisible(), false);
  assert.equal(await page.locator('#remoteInputReview').isVisible(), false);
  assert.match(await page.locator('#remoteInputStatus').textContent(), /Ana controla tu equipo/);
  assert.equal(posts.filter(post => post.action === 'accept').length, 1);
  await stop.click();
  await stop.waitFor({ state: 'hidden' });

  await page.waitForFunction(() => QP.state.status);
  await page.route('**/api/voice/state', route => route.fulfill({ json: {activeCalls:[{peerId,peerName:'Ana'}]} }));
  await page.evaluate(peerId => {
    QP.state.status.activeVoiceCalls = [{ peerId, peerName: 'Ana' }];
    QP.navigate('voice');
    QP.emit('status_updated', QP.state.status);
  }, peerId);
  await page.locator(`#activeCalls [data-call-peer-id="${peerId}"] summary`).click();
  assert.equal(await page.getByRole('button', { name: 'Solicitar control remoto', exact: true }).count(), 0, 'There is nothing to control before seeing the screen');
  await page.getByRole('button', { name: 'Pedir que comparta pantalla', exact: true }).click();
  await page.locator('#screenCaptureControl input').check();
  await page.locator('#screenNativeCaptureStart').click();
  await page.waitForFunction(() => document.querySelector('#remoteInputStatus').textContent.includes('Esperando'));
  assert.deepEqual(posts.at(-1), { action: 'request-with-capture', peerId });
  await stop.click();
  await stop.waitFor({ state: 'hidden' });
  await page.locator('.toast').filter({ hasText: 'Solicitando control remoto' }).waitFor({ state: 'hidden', timeout: 7000 });

  await page.evaluate(() => showTestScreen());
  const tile = page.locator('.screen-tile[data-stream-peer-id="' + peerId + '"]'), body = tile.locator('.screen-tile-body');
  await tile.getByRole('button', { name: 'Solicitar control' }).click();
  await tile.getByRole('button', { name: 'Esperando permiso…' }).waitFor();
  assert.equal(posts.some(post => post.action === 'input'), false);
  await emit({ ...notice(false, true), fullKeyboard: true, clipboardAllowed: true, monitors: [
    { name: 'Pantalla 1', x: 0, y: 0, width: 0.5, height: 1 },
    { name: 'Pantalla 2', x: 0.5, y: 0, width: 0.5, height: 1 }
  ] });
  const action = name => tile.getByRole('button', { name, exact: true });
  const bar = tile.locator('.remote-bar');
  const settings = action('Opciones de la pantalla');
  assert.equal(await page.getByRole('button', { name: 'Detener control', exact: true }).count(), 1);
  // Granting it starts the control.
  await bar.waitFor();
  assert.equal(await tile.locator('.screen-tile-header').isVisible(), false);
  assert.equal(await page.getByRole('button', { name: 'Detener control', exact: true }).count(), 1);
  await action('Plegar controles').tap();
  for (const [width, height] of [[700,318], [800,360], [1400,636], [360,800], [430,860]]) {
    await page.setViewportSize({width,height});
    const area = await body.boundingBox(), tools = await bar.boundingBox();
    assert.ok(area.width >= width - 2 && area.height >= height - 2, 'The viewport should fill the device');
    assert.ok(tools.width * tools.height < width * height * 0.05, 'Collapsed controls must cover less than 5%');
    assert.ok(tools.x >= 0 && tools.x + tools.width <= width && tools.y >= 0 && tools.y + tools.height <= height);
  }
  await action('Mostrar controles').tap();
  const layouts = [];
  page.on('request', request => {
    if (request.method() === 'POST' && request.url().endsWith('/native-video/layout')) layouts.push(request.postDataJSON());
  });
  const cdp = await page.context().newCDPSession(page);
  const touch = (type, ...points) => cdp.send('Input.dispatchTouchEvent', {
    type, touchPoints: points.map(([x,y],id) => ({x,y,id}))
  });
  const inputs = () => posts.flatMap(p => p.inputs || []);
  await touch('touchStart', [150,430]);
  await touch('touchStart', [150,430], [280,430]);
  await touch('touchMove', [90,430], [340,430]);
  await touch('touchEnd');
  await page.waitForFunction(() => document.querySelector('.screen-tile-body.is-zoomed'));
  await page.waitForTimeout(80);
  assert.deepEqual(inputs(), [], 'A pinch must not send a remote press');
  await settings.tap();
  await tile.getByRole('button', { name: /^Ajustar imagen/ }).tap();
  const downAt = inputs().length;
  await touch('touchStart', [215,430]);
  await touch('touchCancel');
  await page.waitForTimeout(80);
  assert.equal(inputs().length, downAt);
  const downRequest = inputRequest('down'), clickRequest = inputRequest('up');
  await body.tap();
  const click = await clickRequest;
  const up = click.inputs.find(event => event.kind === 'up');
  assert.ok(Math.abs(up.x - 0.5) < 0.02 && Math.abs(up.y - 0.5) < 0.02, 'Touch must be normalized to the displayed video');
  assert.equal(up.button, 0);
  assert.equal((await downRequest).inputs.find(event => event.kind === 'down').button, 0);
  const wheel = inputRequest('scroll');
  await touch('touchStart', [150,430], [280,430]);
  await page.waitForTimeout(410);
  await touch('touchMove', [150,475], [280,475]);
  await touch('touchEnd');
  assert.ok((await wheel).inputs.some(e => e.kind === 'scroll' && e.delta > 0));
  const startDrag = inputRequest('down');
  await touch('touchStart', [180,430]);
  await touch('touchMove', [230,430]);
  await startDrag;
  const cancelledDrag = inputRequest('release');
  await touch('touchCancel');
  await cancelledDrag;
  const beforeHold = inputs().length;
  const rightRequest = inputRequest('up');
  await touch('touchStart', [215,430]);
  await rightRequest;
  await touch('touchEnd');
  await page.waitForTimeout(80);
  assert.deepEqual(inputs().slice(beforeHold).map(e => [e.kind,e.button]), [['down',2],['up',2]]);
  await action('Usar trackpad').tap();
  const moveRequest = inputRequest('move');
  await touch('touchStart', [80,430]);
  await touch('touchMove', [140,430]);
  const moved = (await moveRequest).inputs.find(e => e.kind === 'move');
  await touch('touchEnd');
  assert.ok(moved.x > 0.6 && moved.x < 0.7);
  await page.waitForTimeout(80);
  const projected = layouts.findLast(l => l.peerId === peerId && l.visible && l.overlays?.some(o => o.cursor));
  assert.ok(projected && projected.clipY === 0 && projected.clipHeight === projected.height, 'Android must display video behind the toolbar');
  const padRequest = inputRequest('up');
  await page.touchscreen.tap(60,400);
  const pad = (await padRequest).inputs.find(e => e.kind === 'up');
  assert.equal(pad.x, moved.x);
  assert.equal(pad.y, moved.y);
  await action('Usar toque directo').tap();
  const keyRequest = inputRequest('text');
  await body.press('a');
  assert.equal((await keyRequest).inputs.find(event => event.kind === 'text').text, 'a');
  await tile.getByRole('button', { name: 'Teclado', exact: true }).click();
  const textRequest = inputRequest('text');
  const editor = tile.getByRole('textbox', { name: 'Escribir en el equipo remoto' });
  assert.equal(await editor.evaluate(el => document.activeElement === el && el.offsetWidth <= 2), true);
  await page.keyboard.insertText('¡Hola! ☃');
  assert.equal((await textRequest).inputs.find(event => event.kind === 'text').text, '¡Hola! ☃');
  const cursorClick = inputRequest('up');
  await body.tap();
  await cursorClick;
  assert.equal(await editor.evaluate(el => document.activeElement === el), true, 'Positioning the caret must keep the IME focused');
  const compose = inputRequest('text');
  await editor.evaluate(el => {
    el.value = 'ñ';
    el.dispatchEvent(new CompositionEvent('compositionend', {data:'ñ'}));
    el.dispatchEvent(new InputEvent('input', {data:'ñ'}));
  });
  assert.equal((await compose).inputs.filter(e => e.text === 'ñ').length, 1);
  await action('Teclas').tap();
  await action('Ctrl').tap();
  const shortcut = inputRequest('keyup');
  await action('C').tap();
  assert.deepEqual((await shortcut).inputs.map(e => [e.kind,e.key]), [
    ['keydown','ControlLeft'],['keydown','KeyC'],['keyup','KeyC'],['keyup','ControlLeft']
  ]);
  assert.equal(await editor.evaluate(el => el === document.activeElement), true);
  await settings.click();
  await tile.getByRole('combobox', { name: 'Pantalla remota' }).selectOption({ label: 'Pantalla 2' });
  await settings.click();
  const selectedMonitor = inputRequest('up');
  await body.tap();
  const monitorPoint = (await selectedMonitor).inputs.find(event => event.kind === 'up');
  assert.ok(Math.abs(monitorPoint.x - 0.75) < 0.02, 'The selected monitor must map into the original desktop');

  await settings.click();
  await tile.getByRole('button', { name: 'Teclado completo', exact: true }).click();
  const physicalDown = inputRequest('keydown'), physicalUp = inputRequest('keyup');
  await page.keyboard.press('Control+a');
  assert.ok((await physicalDown).inputs.some(event => event.kind === 'keydown' && event.key === 'ControlLeft'));
  assert.ok((await physicalUp).inputs.some(event => event.kind === 'keyup' && event.key === 'KeyA'));
  await settings.click();
  await tile.getByRole('button', { name: 'Portapapeles', exact: true }).click();
  await page.evaluate(() => { window.testClipboard = 'texto local'; });
  const clipboardSent = page.waitForResponse(response => response.request().method() === 'POST' &&
    response.url().endsWith('/api/voice/remote-input') && response.request().postDataJSON().action === 'clipboard');
  await tile.getByRole('button', { name: 'Enviar texto copiado' }).click();
  assert.equal((await clipboardSent).request().postDataJSON().text, 'texto local');
  await page.evaluate(requestId => QP.emit('remote_input_clipboard', { id: requestId, text: 'texto remoto' }), id);
  await page.waitForFunction(() => window.testClipboard === 'texto remoto');

  await page.evaluate(() => QP.dismissRemoteViewer());
  assert.equal(await tile.locator('.remote-panel').isVisible(), false);
  await action('Plegar controles').tap();
  await touch('touchStart', [215,430]);
  await emit(null);
  await bar.waitFor({ state: 'hidden' });
  await touch('touchEnd');
  const inputCount = posts.filter(post => post.action === 'input').length;
  await body.tap();
  await page.waitForTimeout(100);
  assert.equal(posts.filter(post => post.action === 'input').length, inputCount, 'Revocation must stop sending input');
  assert.deepEqual(errors, []);
  console.log('PASS remote-input consent, automatic administrator grant, call action, tap projection, mobile keyboard, revocation');
} finally {
  await closeBrowserFixture(browser, server);
}

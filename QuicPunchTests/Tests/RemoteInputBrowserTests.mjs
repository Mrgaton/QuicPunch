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
  const errors = [], posts = [], cursors = [], waiting = new Set();
  let overHttp = 0;
  const received = (data, live = false) => {
    posts.push(data);
    if (data.action === 'input' && !live) overHttp++;
    for (const check of waiting) check(data);
  };
  page.on('pageerror', error => errors.push(error.message));
  await page.addInitScript(() => {
    window.testClipboard = '';
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
      readText: async () => window.testClipboard, writeText: async text => { window.testClipboard = text; }
    } });
  });
  // The live state of the preview has no call and would end this one halfway through.
  let live = true;
  await page.routeWebSocket(/.*/, socket => {
    const upstream = socket.connectToServer();
    upstream.onMessage(message => { if (live) socket.send(message); });
    // The input travels on this connection: a request for each movement leaves a phone with pauses.
    socket.onMessage(message => {
      const packet = typeof message === 'string' ? JSON.parse(message) : {};
      if (packet.type === 'video_cursor') cursors.push(packet.data);
      else if (packet.command === 'remote-input') {
        received({ action: 'input', ...packet.data }, true);
        socket.send(JSON.stringify({ type: 'response', id: packet.id, success: true, data: {} }));
      } else upstream.send(message);
    });
  });
  let state = { revision: 0, session: null };
  const setup = `window.showTestScreen = () => {
    onScreenShareStarted({ peerId: '${peerId}', peerName: 'Ana', width: 1280, height: 720, codecId: 1, fps: 30, kind: 'screen', streamId: 'test' });
    activeScreenStreams.get(normalizePeerId('${peerId}')).loadingEl.classList.add('hidden');
  };})();`;
  await page.route('**/voice.js', route => route.fulfill({
    contentType: 'text/javascript', body: readVoiceSource().replace(/\}\)\(\);\s*$/, setup)
  }));
  await page.route('**/api/voice/remote-input', async route => {
    if (route.request().method() === 'POST') {
      const data = route.request().postDataJSON();
      received(data);
      if (data.action === 'request' || data.action === 'request-with-capture') state = {
        revision: state.revision + 1, session: { id, peerId, peerName: 'Ana', active: false, incoming: false }
      };
      if (data.action === 'accept') state = { revision: state.revision + 1, session: { ...state.session, active: true } };
      if (data.action === 'clipboard-toggle') state = {
        revision: state.revision + 1,
        session: { ...state.session, [state.session.incoming ? 'clipboardAllowed' : 'clipboardEnabled']: data.enabled }
      };
      if (data.action === 'stop') state = { revision: state.revision + 1, session: null };
    }
    await route.fulfill({ json: state });
  });
  const emit = async session => {
    state = { revision: state.revision + 1, session };
    await page.evaluate(value => QP.emit('remote_input_state', value), state);
  };
  const notice = (incoming, active, automatic = false) => ({ id, peerId, peerName: 'Ana', incoming, active, automatic });
  const inputRequest = kind => new Promise((resolve, reject) => {
    const finish = (settle, value) => { clearTimeout(timer); waiting.delete(check); settle(value); };
    const check = data => { if (data.inputs?.some(event => event.kind === kind)) finish(resolve, data); };
    const timer = setTimeout(() => finish(reject, new Error('Nobody received the input: ' + kind)), 15000);
    waiting.add(check);
  });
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
  // The notice takes a strip of its own: the video is a native surface that would hide a floating one.
  const [notch, content] = [await page.locator('#remoteInputBanner').boundingBox(), await page.locator('#spaContainer').boundingBox()];
  assert.ok(notch.y + notch.height <= content.y + 0.5, 'The control notice must not cover the page');
  await emit({ ...notice(true, true, true), fullKeyboard: true });
  const share = page.locator('#remoteInputClipboard');
  assert.equal(await share.textContent(), 'Compartir portapapeles');
  await share.click();
  await page.locator('.toast').filter({ hasText: 'Ana tiene que activar' }).waitFor();
  assert.deepEqual([await share.textContent(), await share.getAttribute('aria-pressed')], ['Portapapeles permitido', 'true']);
  await stop.click();
  await stop.waitFor({ state: 'hidden' });

  await page.waitForFunction(() => QP.state.status);
  await page.route('**/api/voice/state', route => route.fulfill({ json: {activeCalls:[{peerId,peerName:'Ana'}]} }));
  live = false;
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
  const zoomLevel = tile.getByRole('button', { name: /^Ajustar imagen/ });
  await zoomLevel.tap();
  assert.equal(await zoomLevel.textContent(), '100 %');
  // The zoom can also be changed without a pinch, and it is always there to be found.
  await tile.getByRole('button', { name: 'Ampliar la imagen' }).tap();
  assert.equal(await zoomLevel.textContent(), '125 %');
  await page.waitForFunction(() => document.querySelector('.screen-tile-body.is-zoomed'));
  await tile.getByRole('button', { name: 'Alejar la imagen' }).tap();
  assert.equal(await zoomLevel.textContent(), '100 %');
  if (process.env.QUICNET_SHOTS) await page.screenshot({ path: process.env.QUICNET_SHOTS + '/remote-menu.png' });
  await settings.evaluate(button => button.click());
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
  assert.ok((await wheel).inputs.some(e => e.kind === 'scroll' && e.delta < 0), 'The page follows the fingers, as on any touch screen');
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
  const slide = async (from, to, steps, delay) => {
    const start = inputs().length;
    await touch('touchStart', [from,430]);
    for (let i = 1; i <= steps; i++) {
      await page.waitForTimeout(delay);
      await touch('touchMove', [from + (to - from) * i / steps,430]);
    }
    await touch('touchEnd');
    await page.waitForTimeout(120);
    return inputs().slice(start);
  };
  const cursorAt = async x => {
    await page.waitForTimeout(320);
    await page.evaluate(([id, x]) => QP.emit('remote_input_cursor', { id, x, y: 0.5 }), [id, x]);
    await page.waitForTimeout(50);
  };
  await cursorAt(0.5);
  const slow = await slide(80, 110, 10, 60), slowTravel = slow.at(-1).x - 0.5;
  assert.ok(slow.length > 3 && slow.every(e => e.kind === 'move'), 'A slow slide only moves the pointer');
  assert.ok(slowTravel > 0 && slowTravel < 30 / 430, 'A slow slide is more precise than the finger');
  await cursorAt(0.2);
  const fast = await slide(80, 200, 4, 0);
  assert.ok(fast.every(e => e.kind === 'move') && fast.at(-1).x - 0.2 > 120 / 430, 'A fast slide travels further than the finger');
  assert.equal(await page.evaluate(() => JSON.parse(localStorage.getItem('qp_remote_pointer')).trackpad), true, 'The chosen mode is remembered');

  const beforeRest = inputs().length;
  await touch('touchStart', [215,430]);
  await page.waitForTimeout(700);
  await touch('touchEnd');
  await page.waitForTimeout(80);
  assert.equal(inputs().length, beforeRest, 'A finger resting on the trackpad does nothing');
  await cursorAt(0.4);
  await touch('touchStart', [180,430]);
  await touch('touchStart', [180,430], [250,430]);
  await touch('touchEnd');
  await page.waitForTimeout(80);
  const secondary = inputs().slice(beforeRest);
  assert.deepEqual(secondary.map(e => [e.kind,e.button]), [['down',2],['up',2]], 'Two fingers are the right button');
  assert.ok(Math.abs(secondary[0].x - 0.4) < 1e-6, 'A click lands where the other computer says its pointer is');

  // Scrolling and then sliding with the finger that stays down must not need a new touch.
  const beforeWheel = inputs().length;
  // The protocol of the browser cannot lift a single finger, so these events are made in the page.
  await page.evaluate(async () => {
    const body = document.querySelector('.is-driving-screen .screen-tile-body');
    const frame = () => new Promise(requestAnimationFrame);
    const fire = (type, pointerId, clientX, clientY) => body.dispatchEvent(new PointerEvent(type,
      { pointerId, pointerType: 'touch', clientX, clientY, bubbles: true, cancelable: true }));
    body.setPointerCapture = () => {};
    fire('pointerdown', 71, 150, 430); fire('pointerdown', 72, 280, 430);
    fire('pointermove', 71, 150, 480); fire('pointermove', 72, 280, 480);
    await frame(); await frame();
    fire('pointerup', 72, 280, 480);
    for (let x = 160; x <= 220; x += 10) { await frame(); fire('pointermove', 71, x, 480); }
    fire('pointerup', 71, 220, 480);
    delete body.setPointerCapture;
  });
  await page.waitForTimeout(80);
  assert.deepEqual([...new Set(inputs().slice(beforeWheel).map(e => e.kind))], ['scroll','move']);

  // A 120 Hz screen for a second must stay below what any version of the other computer accepts.
  const beforeBurst = inputs().length, burst = Date.now();
  await page.evaluate(() => {
    const body = document.querySelector('.is-driving-screen .screen-tile-body');
    const fire = (type, x) => body.dispatchEvent(new PointerEvent(type, { pointerId: 77, pointerType: 'mouse', clientX: x, clientY: 430, bubbles: true }));
    return new Promise(done => {
      const end = performance.now() + 1000;
      let i = 0;
      const step = setInterval(() => {
        for (let n = 0; n < 4; n++) fire('pointermove', 100 + ++i % 200);
        if (performance.now() > end) { clearInterval(step); done(i); }
      }, 8);
    });
  });
  const sent = inputs().length - beforeBurst;
  assert.ok(sent > 10 && sent / ((Date.now() - burst) / 1000) < 70, 'Movement is paced: ' + sent);

  await cursorAt(0.5);
  const layoutsBefore = layouts.length, cursorsBefore = cursors.length;
  const moved = (await slide(80, 140, 6, 16)).at(-1);
  assert.ok(cursors.length > cursorsBefore, 'Android must hear about the pointer');
  assert.equal(layouts.length, layoutsBefore, 'Moving the pointer must not send the whole layout again');
  assert.equal(overHttp, 0, 'The input must not need a request for each movement');
  const projected = layouts.findLast(l => l.peerId === peerId && l.visible && l.overlays?.some(o => o.cursor));
  assert.ok(projected && projected.clipY === 0 && projected.clipHeight === projected.height, 'Android must display video behind the toolbar');
  const padRequest = inputRequest('up');
  await page.touchscreen.tap(60,400);
  const pad = (await padRequest).inputs.find(e => e.kind === 'up');
  assert.equal(pad.x, moved.x);
  assert.equal(pad.y, moved.y);
  // The bar folds by itself when nothing touches it.
  if (await action('Mostrar controles').isVisible()) await action('Mostrar controles').tap();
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
  await page.keyboard.insertText('c');
  assert.deepEqual((await shortcut).inputs.map(e => [e.kind,e.key]), [
    ['keydown','ControlLeft'],['keydown','KeyC'],['keyup','KeyC'],['keyup','ControlLeft']
  ]);
  assert.equal(await editor.evaluate(el => el === document.activeElement), true);
  // The bar folds by itself after a few seconds without use.
  const toggleSettings = async () => {
    if (await action('Mostrar controles').isVisible()) await action('Mostrar controles').tap();
    await settings.click();
  };
  const size = tile.getByRole('radiogroup', { name: 'Tamaño del texto y las ventanas' }), sizes = size.getByRole('radio');
  const chosenSize = () => size.locator('[aria-checked=true]').textContent();
  await toggleSettings();
  assert.equal(await size.count(), 0, 'A computer that offers no sizes shows no option');
  await emit({ ...state.session, scaling: { level: 0, levels: 3, percents: [100, 150, 175] } });
  assert.deepEqual(await sizes.allTextContents(), ['Normal100 %', 'Grande150 %', 'Máximo175 %']);
  const sizeBox = await sizes.first().boundingBox();
  assert.ok(sizeBox.height >= 44 && sizeBox.x >= 0 && sizeBox.x + sizeBox.width <= 430, 'The size must be easy to touch');
  if (process.env.REMOTE_SCALE_SHOT) await page.screenshot({ path: process.env.REMOTE_SCALE_SHOT });
  await sizes.nth(1).tap();
  await page.waitForFunction(() => document.querySelector('.remote-scale button').disabled);
  assert.deepEqual(posts.findLast(post => post.action === 'scale'), { action: 'scale', id, level: 1 });
  await emit({ ...state.session, scaling: { level: 1, levels: 3, percents: [100, 150, 175] } });
  assert.deepEqual([await sizes.first().isDisabled(), await chosenSize()], [false, 'Grande150 %']);
  await sizes.nth(2).tap();
  await emit({ ...state.session });
  assert.equal(await chosenSize(), 'Grande150 %', 'A size the other computer did not apply is not shown as chosen');
  await emit({ ...state.session, scaling: null });
  assert.equal(await size.count(), 0, 'Without permission the option goes away');
  await toggleSettings();
  await toggleSettings();
  assert.equal(await tile.getByRole('radio', { name: 'Toque directo' }).getAttribute('aria-checked'), 'true');
  assert.equal(await tile.getByRole('slider', { name: 'Velocidad del puntero' }).isVisible(), false, 'With direct touch the pointer has no speed');
  await tile.getByRole('radio', { name: 'Trackpad' }).tap();
  await tile.getByRole('slider', { name: 'Velocidad del puntero' }).waitFor();
  if (process.env.QUICNET_SHOTS) await page.screenshot({ path: process.env.QUICNET_SHOTS + '/remote-menu-trackpad.png' });
  await tile.getByRole('radio', { name: 'Toque directo' }).tap();
  await toggleSettings();
  await tile.getByRole('combobox', { name: 'Recortar a una pantalla' }).selectOption({ label: 'Pantalla 2' });
  const selectedMonitor = inputRequest('up');
  await body.tap();
  const monitorPoint = (await selectedMonitor).inputs.find(event => event.kind === 'up');
  assert.ok(Math.abs(monitorPoint.x - 0.75) < 0.02, 'The selected monitor must map into the original desktop');

  await toggleSettings();
  await tile.getByText('Gestos y más opciones', { exact: true }).click();
  if (process.env.QUICNET_SHOTS) {
    await tile.getByRole('button', { name: 'Volver a la llamada' }).scrollIntoViewIfNeeded();
    await page.screenshot({ path: process.env.QUICNET_SHOTS + '/remote-menu-more.png' });
  }
  await tile.getByRole('button', { name: 'Teclado completo', exact: true }).click();
  const physicalDown = inputRequest('keydown'), physicalUp = inputRequest('keyup');
  await page.keyboard.press('Control+a');
  assert.ok((await physicalDown).inputs.some(event => event.kind === 'keydown' && event.key === 'ControlLeft'));
  assert.ok((await physicalUp).inputs.some(event => event.kind === 'keyup' && event.key === 'KeyA'));
  await toggleSettings();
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

  // What the contact sends can be changed without leaving the control.
  const quality = bar.getByRole('button', { name: 'Pantalla, resolución y códec', exact: true });
  assert.equal(await quality.isVisible(), false, 'Without permission the bar does not offer it');
  const current = { Codec: 'hevc', Width: 1920, Height: 1080, Fps: 60, Bitrate: 10000000, Encoder: 'hevc_nvenc', Preset: 'balanced',
    RateControl: 'vbr', Quality: 23, KeyFrameIntervalMs: 0, BufferMs: 100, Source: 'display:1', EncoderPreset: 'p4' };
  const nvenc = ['p1', 'p2', 'p3', 'p4', 'p5', 'p6', 'p7'];
  await page.route('**/api/voice/screen-share/remote', route => route.fulfill({ json: { Success: true, Capabilities: { Version: 1, Revision: 3,
    Backend: 'native', Sharing: true, CanStart: true, CanConfigure: true, AdministersScreen: true, Codecs: ['h264', 'hevc'], Encoders: ['h264_nvenc', 'hevc_nvenc'],
    Heights: [720, 1080, 1440], FrameRates: [30, 60], MinBitrate: 500000, MaxBitrate: 100000000, Presets: ['balanced'], EncoderPresets: { h264_nvenc: nvenc, hevc_nvenc: nvenc }, RateControls: ['cbr', 'vbr', 'crf'],
    MinQuality: 0, MaxQuality: 51, MinKeyFrameIntervalMs: 0, MaxKeyFrameIntervalMs: 5000, MinBufferMs: 16, MaxBufferMs: 250, Current: current, HeightLimit: 1080,
    Displays: [{ Id: 'desktop', Name: 'Todas las pantallas', Width: 5760, Height: 1080 }, { Id: 'display:1', Name: 'Pantalla 1 · principal', Width: 1920, Height: 1080 }] } } }));
  await toggleSettings();
  await tile.getByRole('button', { name: /Cambiar lo que me envía/ }).waitFor();
  await quality.waitFor();
  await toggleSettings();
  await quality.tap();
  const picker = tile.locator('#screenNativeCaptureModal');
  await picker.locator('[data-source-id="display:1"][aria-selected=true]').waitFor();
  const encoding = picker.locator('#mediaVideoPanel'), effort = encoding.locator('#screenEffortRow');
  // A computer that lists its presets offers all of them, and says which one is in use.
  assert.deepEqual(await effort.locator('input').evaluate(input => [input.min, input.max, input.value]), ['0', '6', '3']);
  assert.equal(await effort.locator('output').textContent(), 'P4');
  if (process.env.QUICNET_SHOTS) {
    await effort.scrollIntoViewIfNeeded();
    await page.screenshot({ path: process.env.QUICNET_SHOTS + '/remote-picker.png' });
  }
  assert.equal(await encoding.locator('[data-media=codec][value=hevc]').isVisible(), true, 'The codec can be chosen from the control');
  assert.equal(await encoding.locator('output[for=screenGopInput]').textContent(), 'Solo si hace falta');
  await picker.getByRole('button', { name: 'Cancelar' }).click();
  await picker.waitFor({ state: 'detached' });
  await bar.waitFor();

  // Losing the connection with the application for a moment does not end the control, but nothing may stay pressed.
  await page.evaluate(() => {
    const real = QP.wsRequest;
    QP.wsRequest = () => { QP.wsRequest = real; return Promise.reject(Object.assign(new Error('Fixture'), { disconnected: true })); };
  });
  const recovered = inputRequest('release');
  await body.tap();
  await recovered;
  assert.equal(await bar.isVisible(), true);

  if (await action('Plegar controles').isVisible()) await action('Plegar controles').tap();
  await touch('touchStart', [215,430]);
  await emit(null);
  await bar.waitFor({ state: 'hidden' });
  await touch('touchEnd');
  const inputCount = posts.filter(post => post.action === 'input').length;
  await body.tap();
  await page.waitForTimeout(100);
  assert.equal(posts.filter(post => post.action === 'input').length, inputCount, 'Revocation must stop sending input');
  assert.deepEqual(errors, []);
  console.log('PASS remote-input consent, automatic grant, call action, tap projection, mobile keyboard, revocation');
} finally {
  await closeBrowserFixture(browser, server);
}

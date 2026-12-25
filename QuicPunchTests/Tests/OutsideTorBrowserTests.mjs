// Aviso al abrir algo fuera de Tor: ningún enlace sale sin la cuenta atrás y ningún contenido recibido carga nada remoto.
import {launchBrowser, startPreviewServer, closeBrowserFixture, mapStatusMessage} from '../Fixtures/BrowserFixture.mjs';

import {mkdirSync, readFileSync} from 'node:fs';
import {createServer} from 'node:http';
import {createSocket} from 'node:dgram';
import {networkInterfaces} from 'node:os';
import assert from 'node:assert/strict';

const peer = '00000000-0000-0000-0000-000000000001';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready, origin = new URL(url).origin;
  browser = await launchBrowser();
  const context = await browser.newContext({viewport:{width:1100,height:900}});
  const outside = [], opened = [], errors = [], calls = [];
  let tor = true, tickets = new Map(), downloadRequired = false, downloads = 0;
  await context.route(address => address.origin !== origin && /^https?:$/.test(address.protocol), route => { outside.push(route.request().url()); return route.abort(); });
  context.on('page', popup => popup.on('pageerror', error => errors.push(error.message)));

  // El mismo contrato que OutsideTorGate.cs, cuyas reglas comprueba la suite egress.
  const gate = (route, kind, target, accept, always = false, answer = {success:true}) => {
    const body = route.request().postDataJSON() || {};
    calls.push({path:new URL(route.request().url()).pathname, ...body});
    const ticket = tickets.get(body.outsideTor);
    tickets.delete(body.outsideTor);
    if ((tor || always) && !(ticket?.key === kind + target && Date.now() - ticket.at >= 3000)) {
      const id = 't' + Math.random();
      tickets.set(id, {key:kind + target, at:Date.now()});
      return route.fulfill({status:409, json:{success:false, error:'Confirma', outsideTor:{ticket:id, waitMs:3000, kind, target}}});
    }
    accept(body);
    return route.fulfill({json:answer});
  };
  await context.route('**/api/external/open', route => { const target = route.request().postDataJSON().url; return gate(route, 'link', target, () => opened.push(target)); });
  await context.route('**/api/chat/open-file', route => {
    if (route.request().postDataJSON().openFolder) { calls.push({folder:true}); return route.fulfill({json:{success:true}}); }
    return gate(route, 'file', 'f1\ninforme.pdf', () => opened.push('file'));
  });
  await context.route('**/api/tor-download', route => gate(route, 'tor-download', 'https://archive.torproject.org/', () => { downloads++; }, true, {id:901, target:'tor', phase:'applying'}));

  const page = await context.newPage();
  page.on('pageerror', error => errors.push(error.message));
  await page.routeWebSocket('**/ws?*', socket => {
    const backend = socket.connectToServer(); socket.onMessage(message => backend.send(message));
    backend.onMessage(message => socket.send(mapStatusMessage(message, status => {
      if (downloadRequired) {
        status.wan = {...status.wan, desiredEnabled:false, isStarted:false};
        status.tor = {...status.tor, desiredEnabled:true, isStarted:false, downloadRequired:true, lastError:'Tor no está instalado en este equipo.'};
        status.connectionMode = {id:900, target:'tor', phase:'failed', error:status.tor.lastError};
      }
      return status;
    })));
  });
  const dialog = page.locator('dialog.outside-tor-dialog');
  const accept = dialog.locator('.btn.danger');
  const cancel = dialog.getByRole('button', {name:'Cancelar', exact:true});
  const closed = async () => { await dialog.waitFor({state:'detached'}); assert.equal(await dialog.count(), 0); };

  await page.goto(url + 'chat.html?peer=' + peer);
  await page.waitForFunction(() => QP.state.status && QP.isWsConnected);
  const emit = (id, text) => page.evaluate(msg => QP.emit('chat_msg', msg), {peerId:peer, msgId:id, message:text, sender:'Ana', isMe:false, timestampMs:Date.now(), isConfirmed:true});
  const long = 'https://sitio.example/ruta?dato=' + 'a'.repeat(200);
  await emit('links', `Mira ${long} y http://abcdefghij.onion/x y [correo](mailto:ana@example.com)`);
  const links = page.locator('[data-message-id="links"] a');
  await links.first().waitFor();

  // Clic normal: dominio, dirección completa, foco en Cancelar y cuenta atrás visible.
  await links.first().click();
  await dialog.waitFor();
  assert.equal(await dialog.locator('.outside-tor-host').textContent(), 'sitio.example');
  assert.equal(await dialog.locator('.outside-tor-url').textContent(), long);
  assert.match(await dialog.textContent(), /no usa Tor.*dirección IP real/s);
  assert.equal(await cancel.evaluate(node => node === document.activeElement), true, 'Cancel has the initial focus');
  assert.equal(await accept.isDisabled(), true);
  assert.match(await accept.textContent(), /^Abrir fuera de Tor \(3\)$/);
  mkdirSync('.artifacts', {recursive:true}); await dialog.screenshot({path:'.artifacts/outside-tor-warning.png'});
  await accept.evaluate(node => { node.disabled = false; node.click(); });
  assert.equal(await dialog.count(), 1, 'Forcing the button does not skip the countdown');
  const shownAt = Date.now();
  await page.waitForFunction(() => /\(1\)$/.test(document.querySelector('.outside-tor-dialog .danger').textContent));
  await page.waitForFunction(() => !document.querySelector('.outside-tor-dialog .danger').disabled && !/\(/.test(document.querySelector('.outside-tor-dialog .danger').textContent));
  assert.ok(Date.now() - shownAt > 1500, 'The countdown takes about three seconds');
  assert.deepEqual(opened, []);
  await accept.click(); await closed();
  await page.waitForFunction(() => !document.querySelector('.toast.error'));
  assert.deepEqual(opened, [long]);

  // Ctrl+clic, botón central, teclado, window.open y navegación por código: el mismo aviso y nada abierto.
  const attempts = {
    ctrl: () => links.first().click({modifiers:['Control']}),
    shift: () => links.first().click({modifiers:['Shift']}),
    middle: () => links.first().click({button:'middle'}),
    keyboard: async () => { await links.first().focus(); await page.keyboard.press('Enter'); },
    newTabKey: async () => { await links.first().focus(); await page.keyboard.press('Control+Enter'); },
    windowOpen: () => page.evaluate(() => { window.open('https://ventana.example/'); }),
    location: () => page.evaluate(() => { location.href = 'https://salto.example/'; }),
    form: () => page.evaluate(() => { const link = document.createElement('a'); link.href = 'https://creado.example/'; link.target = '_blank'; document.body.append(link); link.click(); link.remove(); })
  };
  for (const [name, attempt] of Object.entries(attempts)) {
    await attempt();
    await dialog.waitFor({timeout:3000}).catch(() => { throw new Error('No warning for ' + name); });
    assert.equal(await dialog.count(), 1, name + ' shows one warning');
    await page.keyboard.press('Escape'); await closed();
    assert.equal(context.pages().length, 1, name + ' opened a window');
  }
  assert.equal(page.url().startsWith(url), true);
  assert.equal(opened.length, 1);

  // .onion: solo explica y deja copiar. No llega al servidor.
  const before = calls.length;
  await links.nth(1).click(); await dialog.waitFor();
  assert.match(await dialog.textContent(), /\.onion.*Tor Browser/s);
  assert.equal(await accept.count(), 0);
  assert.equal(await dialog.getByRole('button', {name:'Copiar enlace'}).count(), 1);
  await dialog.getByRole('button', {name:'Cerrar'}).click(); await closed();
  assert.equal(calls.length, before);
  await links.nth(2).click(); await dialog.waitFor();
  assert.match(await dialog.textContent(), /ana@example\.com.*programa de correo/s);
  await cancel.click(); await closed();

  // Un archivo recibido avisa; mostrar su carpeta, no.
  await page.evaluate(() => { window.result = QuicNetExternal.post('/api/chat/open-file', {fileId:'f1', openFolder:false}); });
  await dialog.waitFor();
  assert.match(await dialog.textContent(), /informe\.pdf.*contenido de Internet/s);
  await cancel.click(); await closed();
  assert.equal(await page.evaluate(() => window.result), null);
  assert.deepEqual(await page.evaluate(() => QuicNetExternal.post('/api/chat/open-file', {fileId:'f1', openFolder:true})), {success:true});

  // Nada recibido se carga de Internet sin un clic, aunque el mensaje lo pida.
  const remote = 'https://espia.example/';
  for (const [index, text] of [
    ...['image', 'audio', 'video', 'file', 'file_offer'].map(type => JSON.stringify({type, name:'x', fileId:'', data:remote + type})),
    JSON.stringify({type:'image', data:'//espia.example/a.png'}), JSON.stringify({type:'image', data:'/api/status'}),
    `![x](${remote}md.png) <img src="${remote}html.png"> [a](javascript:alert(1)) <iframe src="${remote}"></iframe>`,
    JSON.stringify({type:'text', text:`<link rel="prefetch" href="${remote}p"><video poster="${remote}v">`})
  ].entries()) await emit('remote-' + index, text);
  await page.locator('[data-message-id="remote-8"]').waitFor();
  await page.waitForTimeout(500);
  assert.equal(await page.locator('#messages :is(img, video, audio, source, iframe, link, object, embed)').evaluateAll((nodes, origin) =>
    nodes.filter(node => ['src', 'href', 'poster'].some(name => node[name] && !/^(?:data|blob):/.test(node[name]) && new URL(node[name], location).origin !== origin)).length, origin), 0);
  assert.equal(await page.locator('[data-message-id="remote-6"] img').count(), 0, 'A message cannot point an image at a local API');

  // Sin Tor activado se abre al momento, por el mismo camino.
  tor = false;
  await links.first().click();
  await page.waitForFunction(() => true); await page.waitForTimeout(300);
  assert.equal(await dialog.count(), 0); assert.equal(opened.length, 2);
  tor = true;

  // Ver juntos usa el aviso de la ventana principal.
  const inFrame = await page.evaluate(async () => {
    const frame = document.createElement('iframe'); frame.src = '/onboarding.html'; document.body.append(frame);
    await new Promise(resolve => frame.onload = resolve);
    const shared = frame.contentWindow.QuicNetExternal === window.QuicNetExternal;
    const link = frame.contentDocument.createElement('a'); link.href = 'https://marco.example/'; frame.contentDocument.body.append(link); link.click();
    return shared;
  });
  assert.equal(inFrame, true); await dialog.waitFor(); await cancel.click(); await closed();

  // Tor no está instalado: se pregunta una vez y solo se descarga al aceptar.
  downloadRequired = true;
  await page.reload(); await dialog.waitFor();
  assert.match(await dialog.textContent(), /¿Descargar Tor\?.*archive\.torproject\.org.*conexión directa/s);
  assert.equal(downloads, 0);
  await page.waitForFunction(() => !document.querySelector('.outside-tor-dialog .danger').disabled);
  await accept.click(); await closed(); await page.waitForTimeout(200);
  assert.equal(downloads, 1);

  // La configuración inicial no tiene QP y usa el mismo aviso.
  await context.route('**/api/onboarding', route => route.fulfill({json:{required:true, displayName:'', deviceName:'Mi equipo', torName:'t', startupSupported:true}}));
  const setup = await context.newPage();
  await setup.goto(url + 'onboarding.html');
  await setup.evaluate(() => { const link = document.createElement('a'); link.href = 'https://cdn.example/'; link.textContent = 'x'; document.body.append(link); link.click(); });
  await setup.locator('dialog.outside-tor-dialog').waitFor();
  await setup.close();

  // Teléfono: los botones caben y el aviso no se desborda.
  await page.setViewportSize({width:360,height:640});
  await page.evaluate(address => { void QuicNetExternal.open(address); }, long + '/movil'); await dialog.waitFor();
  assert.equal(await dialog.evaluate(node => node.scrollWidth <= node.clientWidth && node.getBoundingClientRect().right <= innerWidth), true);
  await dialog.screenshot({path:'.artifacts/outside-tor-warning-mobile.png'});
  await cancel.click(); await closed();

  assert.deepEqual(outside, [], 'The interface contacted another host');
  assert.deepEqual(errors, []);
  console.log('PASS outside Tor warning');

  // Las opciones del motor web de Windows: la interfaz local funciona y ninguna otra dirección recibe ni una conexión.
  const source = readFileSync(new URL('../../QuicNet/WebEngineIsolation.cs', import.meta.url), 'utf8');
  const proxy = source.match(/DeadProxy = "([^"]+)"/)[1];
  const args = [...source.match(/ChromiumArguments =\s*\[([^\]]+)\]/)[1].matchAll(/"((?:[^"\\]|\\.)*)"( \+ DeadProxy)?/g)]
    .map(([, value, usesProxy]) => (value + (usesProxy ? proxy : '')).replaceAll('\\"', ''));
  assert.ok(args.length >= 6 && args[0] === '--proxy-server=' + proxy, 'The engine options changed shape: ' + args.join(' '));
  const address = Object.values(networkInterfaces()).flat().find(item => item.family === 'IPv4' && !item.internal)?.address;
  let hits = 0;
  const probe = createServer((_, response) => { hits++; response.setHeader('Access-Control-Allow-Origin', '*'); response.end('ok'); });
  probe.on('connection', () => { hits++; });
  let datagrams = 0;
  const udp = createSocket('udp4', () => { datagrams++; });
  await new Promise(resolve => probe.listen(0, '0.0.0.0', resolve));
  await new Promise(resolve => udp.bind(probe.address().port, '0.0.0.0', resolve));
  const attempt = async launch => {
    const isolated = await launchBrowser(launch);
    try {
      const view = await isolated.newPage();
      await view.goto(url); await view.waitForFunction(() => QP.isWsConnected);
      // WebRTC va por UDP y no pasa por el proxy: tiene su propia opción.
      await view.evaluate(async server => {
        const connection = new RTCPeerConnection({iceServers:[{urls:'stun:' + server}]});
        connection.createDataChannel('x');
        await connection.setLocalDescription();
        await new Promise(resolve => setTimeout(resolve, 1500));
        connection.close();
      }, `${address}:${udp.address().port}`);
      return await view.evaluate(target => fetch(target).then(response => response.text(), () => 'blocked'), `http://${address}:${probe.address().port}/`);
    } finally { await isolated.close(); }
  };
  try {
    if (!address) console.log('SKIP engine isolation: this device has no network address');
    else {
      assert.equal(await attempt({}), 'ok', 'Control: without the options the address answers');
      assert.ok(datagrams > 0, 'Control: without the options WebRTC sends datagrams');
      hits = datagrams = 0;
      assert.equal(await attempt({args}), 'blocked');
      assert.equal(hits, 0, 'The isolated engine reached another address');
      assert.equal(datagrams, 0, 'WebRTC sent datagrams outside the isolated engine');
      console.log('PASS web engine isolation');
    }
  } finally { probe.close(); udp.close(); }
} finally { await closeBrowserFixture(browser, server); }

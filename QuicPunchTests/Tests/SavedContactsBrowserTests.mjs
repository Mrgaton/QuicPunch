import {launchBrowser, startPreviewServer, closeBrowserFixture, mapStatusMessage} from '../Fixtures/BrowserFixture.mjs';
// Ajustes, Contactos guardados: estado real de cada contacto, guardar, limpiar y contactos de la red desactivada.
import assert from 'node:assert/strict';

const server = startPreviewServer(['--interactive']);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport: {width: 1280, height: 900}});
  const errors = []; page.on('pageerror', error => errors.push(error.message));
  const hash = value => Buffer.alloc(32, value).toString('base64');
  const contact = (value, name, extra = {}) => ({id: '00000000-0000-0000-0000-0000000001' + value, certHash: hash(value), name, networkType: 'Wan',
    addresses: ['203.0.113.' + value], ports: [5000], portMode: 'Single', isTrusted: true, isSaved: true, autoConnect: true, ...extra});
  const live = (peer, extra = {}) => ({...peer, identityVerified: true, connectionState: 'available', unresponsiveSeconds: 0, lastSeenSecondsAgo: 0, ...extra});
  const quic = contact(11, 'Zoe'), udp = contact(12, 'Bruno', {lastConnectedUtc: '2025-03-04T10:00:00Z'}), pending = contact(13, 'Carla'),
    old = contact(14, 'Equipo antiguo', {needsNewInvitation: true, addresses: []}), stranger = contact(15, 'Diego', {isTrusted: false}),
    tor = contact(16, 'Oculto', {networkType: 'Tor', isTor: true, addresses: [], onionAddress: 'a'.repeat(56) + '.onion'}),
    loose = contact(17, 'Sin guardar', {isSaved: false});
  const fixture = status => ({...status, wan: {...status.wan, desiredEnabled: true, isStarted: true}, tor: {...status.tor, desiredEnabled: false, isStarted: false},
    savedPeers: [quic, udp, pending, old, stranger, tor], discoveredPeers: [], verifiedContacts: [],
    activeInterrogations: [{id: 'i1', certHash: pending.certHash, peerName: pending.name, probeRounds: 4}],
    peers: [live(quic, {isQuicConnected: true, connectionState: 'connected', ping: 20}), live(udp), live(loose, {isQuicConnected: true, connectionState: 'connected'})]});
  await page.routeWebSocket('**/ws?*', socket => {
    const backend = socket.connectToServer();
    socket.onMessage(message => backend.send(message));
    backend.onMessage(message => socket.send(mapStatusMessage(message, fixture)));
  });
  const posts = [];
  const capture = (path, reply) => page.route('**' + path, route => {
    const body = route.request().postDataJSON();
    posts.push([path, body]);
    return route.fulfill({json: reply(body)});
  });
  await capture('/api/save-peer', () => ({success: true}));
  await capture('/api/peer/trust', () => ({success: true}));
  await capture('/api/saved-peers-clear-offline', body => body.certHashes ? {removedCount: body.certHashes.length}
    : {offline: [udp, old, tor].map(item => ({certHash: item.certHash, name: item.name}))});

  await page.goto(url + 'settings.html?section=contacts');
  const rows = page.locator('#savedPeersBody > li'), row = name => rows.filter({hasText: name});
  await row('Zoe').waitFor();
  const caption = name => row(name).locator('.ci-caption').textContent();
  assert.deepEqual(await rows.locator('.ci-name').allTextContents(), ['Bruno', 'Carla', 'Diego', 'Zoe', 'Equipo antiguo']);
  assert.equal(await caption('Zoe'), 'Conectado · 20 ms');
  assert.doesNotMatch(await caption('Bruno'), /Conectado/, 'UDP responsiveness must never imply QUIC connection');
  assert.match(await caption('Bruno'), /Última conexión: .*2025/);
  assert.equal(await caption('Carla'), 'Conectando… · sin respuesta por UDP');

  // Cada fila ofrece solo lo que sirve en su estado.
  assert.ok(await row('Diego').getByRole('button', {name: 'Revisar identidad de Diego'}).isVisible());
  assert.equal(await row('Diego').locator('[data-permissions]').count(), 0, 'An untrusted contact has no permissions to edit');
  assert.equal(await row('Equipo antiguo').getByRole('switch').count(), 0);
  assert.ok(await row('Equipo antiguo').getByRole('button', {name: 'Añadir de nuevo'}).isVisible());

  // La red desactivada no se mezcla con la activa hasta que se pide.
  assert.equal(await row('Oculto').count(), 0);
  assert.equal(await page.locator('#hiddenSavedText').textContent(), '1 contacto usa Tor, que ahora está desactivado.');
  await page.getByRole('button', {name: 'Mostrar', exact: true}).click();
  assert.equal(await caption('Oculto'), 'Tor · conexión desactivada');
  const search = page.getByRole('searchbox', {name: 'Buscar contacto guardado'});
  await search.fill('bru');
  assert.deepEqual(await rows.locator('.ci-name').allTextContents(), ['Bruno']);
  await search.fill('');
  await page.getByRole('button', {name: 'Ocultar', exact: true}).click();
  assert.equal(await search.isVisible(), false, 'A short list needs no search field');

  // El menú de la fila es el mismo que el del contacto en Inicio.
  await row('Zoe').getByRole('button', {name: 'Más opciones de Zoe'}).click();
  const menu = page.getByRole('menu');
  for (const name of ['Enviar mensaje', 'Desconectar', 'Copiar dirección', 'Editar conexión', 'Eliminar contacto'])
    assert.ok(await menu.getByRole('menuitem', {name, exact: true}).isVisible(), 'Missing action: ' + name);
  await page.keyboard.press('Escape');

  // Actualizar el estado conserva la fila y el foco.
  const toggle = row('Zoe').getByRole('switch', {name: 'Conectar automáticamente con Zoe'});
  await toggle.focus();
  await page.evaluate(() => { const next = structuredClone(QP.state.status); next.savedPeers[0].name = 'Ada'; next.peers[0].name = 'Ada'; QP.emit('status_updated', next); });
  assert.equal(await rows.locator('.ci-name').first().textContent(), 'Ada');
  assert.equal(await page.evaluate(() => document.activeElement.getAttribute('aria-label')), 'Conectar automáticamente con Ada');

  // Conectados sin guardar.
  const unsaved = page.locator('#unsavedPeersBody > li');
  assert.equal(await unsaved.count(), 1);
  assert.equal(await page.locator('#saveAllBtn').isVisible(), false);
  await unsaved.getByRole('button', {name: 'Retirar la confianza a Sin guardar'}).click();
  const untrust = page.getByRole('dialog', {name: '¿Retirar la confianza?'});
  await untrust.getByRole('button', {name: 'Cancelar'}).click();
  assert.deepEqual(posts, [], 'Cancelling must not change the trust');
  await unsaved.getByRole('button', {name: 'Guardar a Sin guardar'}).click();
  await page.locator('.toast', {hasText: 'Contacto guardado.'}).waitFor();
  assert.deepEqual(posts.splice(0), [['/api/save-peer', {peerId: loose.id, save: true, autoConnect: true}]]);

  // Limpieza: nada marcado de serie, sin contactos de la red oculta, y solo se borra lo elegido.
  await page.locator('#contactCleanupBtn').click();
  const cleanup = page.getByRole('dialog', {name: 'Elige qué contactos eliminar'});
  await cleanup.waitFor(); // The list comes from the server.
  assert.deepEqual(await cleanup.locator('strong').allTextContents(), ['Equipo antiguo', 'Bruno']);
  assert.equal(await cleanup.locator('input:checked').count(), 0);
  assert.ok(await cleanup.getByRole('button', {name: 'Eliminar', exact: true}).isDisabled());
  await cleanup.getByRole('checkbox', {name: /Bruno/}).check();
  await cleanup.getByRole('button', {name: 'Eliminar 1 contacto'}).click();
  await cleanup.waitFor({state: 'hidden'});
  assert.deepEqual(posts, [['/api/saved-peers-clear-offline', {}], ['/api/saved-peers-clear-offline', {certHashes: [udp.certHash]}]]);

  for (const width of [844, 390, 320]) {
    await page.setViewportSize({width, height: 844});
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'Contacts overflow at ' + width);
    assert.ok(await page.locator('#savedPeersBody button:visible').evaluateAll(buttons => buttons.every(button => button.scrollWidth <= button.clientWidth + 1)), 'Clipped action at ' + width);
  }
  assert.deepEqual(errors, []);
  console.log('PASS saved contacts: connection states, hidden network, menu, focus, save, trust, cleanup and phone layout');
} finally { await closeBrowserFixture(browser, server); }

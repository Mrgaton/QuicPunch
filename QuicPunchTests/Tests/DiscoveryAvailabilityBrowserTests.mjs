import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

import assert from 'node:assert/strict';

const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport: {width: 1280, height: 900}});
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  let fixtureActive = false;
  await page.routeWebSocket('**/ws?*', socket => {
    const backend = socket.connectToServer();
    socket.onMessage(message => backend.send(message));
    backend.onMessage(message => {
      if (!fixtureActive || typeof message !== 'string' || JSON.parse(message).type !== 'status_updated') socket.send(message);
    });
  });
  await page.goto(url);
  await page.waitForFunction(() => QP.state.status && QP.isWsConnected);
  fixtureActive = true;
  await page.evaluate(() => {
    const peer = (id, extra = {}) => ({id, certHash: btoa(id.padEnd(32, '_')), name: id, isSaved: true, isTrusted: true, isQuicConnected: false, networkType: 'Wan', discoveryAvailableUntilUtc: null, ...extra});
    const future = new Date(Date.now() + 60000).toISOString();
    const past = new Date(Date.now() - 60000).toISOString();
    window.availabilityFixture = {...QP.state.status,
      activeInterrogations: [{id: 'manual-attempt', certHash: peer('Buscando').certHash}],
      peerPresence: {Conectado: {isAfk: false, acceptsNotifications: true}},
      savedPeers: [peer('Reciente'), peer('Antiguo', {discoveryAvailableUntilUtc: past}), peer('Conectado'), peer('Buscando')],
      discoveredPeers: [peer('Reciente', {discoveryAvailableUntilUtc: future}),
        peer('Nuevo', {isSaved: false, isTrusted: false, reviewEligible: true, discoveryAvailableUntilUtc: future})],
      peers: [peer('Reciente'), peer('Conectado', {isQuicConnected: true, discoveryAvailableUntilUtc: past})]};
    window.pushAvailability = () => {QP.state.status = availabilityFixture; QP.emit('status_updated', availabilityFixture);};
    pushAvailability();
  });
  const hash = id => Buffer.from(id.padEnd(32, '_')).toString('base64');
  const card = id => page.locator(`.contact-card[data-contact-key="${hash(id)}"]`);
  const groupFor = id => card(id).locator('..').locator('..').getAttribute('data-contact-state');
  assert.equal(await groupFor('Reciente'), 'available');
  assert.equal(await groupFor('Antiguo'), 'disconnected');
  assert.equal(await groupFor('Conectado'), 'connected');
  assert.equal(await card('Conectado').locator('.ci-avatar').getAttribute('data-user-presence'), 'available');
  assert.equal(await card('Reciente').locator('.ci-avatar').getAttribute('data-user-presence'), 'discovered');
  assert.equal(await card('Reciente').locator('.contact-discovery-signal').textContent(), 'Anuncio reciente');
  assert.equal(await card('Reciente').getByText('Anuncio reciente', {exact: true}).isVisible(), true);
  assert.equal(await card('Buscando').getByText('Conectando…', {exact: true}).isVisible(), true);
  assert.equal(await card('Buscando').locator('.contact-discovery-signal').count(), 0);
  for (const [width, height] of [[1280, 900], [390, 844], [320, 844]]) {
    await page.setViewportSize({width, height});
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    if (width > 320) await page.screenshot({path: `.artifacts/agenda-descubrimiento-${width}.png`});
  }
  await page.setViewportSize({width: 1280, height: 900});
  assert.equal(await card('Nuevo').count(), 0, 'An unauthorized announcement must not appear under Todos');
  await page.locator('[data-contact-filter="review"]').click();
  assert.equal(await card('Nuevo').getByRole('button', {name: /^(Revisar|Confiar)/}).count(), 0,
    'An announcement alone cannot authorize an identity decision');
  assert.equal(await groupFor('Nuevo'), 'available');
  assert.equal(await card('Nuevo').locator('.ci-avatar').getAttribute('data-user-presence'), 'discovered');
  assert.equal(await card('Nuevo').getByText('Anuncio reciente', {exact: true}).isVisible(), true);
  await page.locator('[data-contact-filter="all"]').click();
  assert.equal(await page.locator('#homeConnectedFilterCount').textContent(), 'Conectados (1)');
  assert.equal(await page.locator('#homeAvailableFilterCount').textContent(), 'Detectados (1)');
  await page.locator('.contact-options > summary').click();
  await page.selectOption('#contactConnectionFilter', 'available');
  assert.deepEqual(await page.locator('.contact-card').evaluateAll(cards => cards.map(card => card.dataset.contactKey)), [hash('Reciente')]);
  await page.selectOption('#contactConnectionFilter', 'disconnected');
  assert.deepEqual(await page.locator('.contact-card').evaluateAll(cards => cards.map(card => card.dataset.contactKey)), [hash('Antiguo')]);
  await page.selectOption('#contactConnectionFilter', 'all');
  await page.evaluate(() => {
    availabilityFixture.discoveredPeers[0].discoveryAvailableUntilUtc = new Date(Date.now() + 800).toISOString();
    pushAvailability();
  });
  await card('Reciente').locator('.ci-avatar[data-user-presence="offline"]').waitFor();
  assert.equal(await groupFor('Reciente'), 'disconnected');
  assert.equal(await card('Reciente').locator('.contact-discovery-signal').count(), 0);
  assert.equal(await page.locator('#homeAvailableFilterCount').textContent(), 'Detectados (0)');
  await page.evaluate(() => {
    availabilityFixture.discoveredPeers[0].discoveryAvailableUntilUtc = new Date(Date.now() + 1000).toISOString();
    availabilityFixture.activeInterrogations.push({id: 'attempt', certHash: availabilityFixture.discoveredPeers[0].certHash});
    pushAvailability();
  });
  assert.equal(await groupFor('Reciente'), 'connecting');
  assert.equal(await card('Reciente').locator('.ci-avatar').getAttribute('data-user-presence'), 'connecting');
  assert.equal(await card('Reciente').locator('.contact-connection-signal').textContent(), 'Conectando…');
  await card('Reciente').locator('.contact-discovery-signal').waitFor({state: 'detached'});
  assert.equal(await groupFor('Reciente'), 'connecting');
  assert.equal(await card('Reciente').locator('.contact-connection-signal').textContent(), 'Conectando…');
  assert.deepEqual(errors, []);
  console.log('PASS Nostr availability: saved/discovered/live merge, available group/filter/count, original expiry without refresh, offline indicator, real connection precedence');
} finally {await closeBrowserFixture(browser, server);}

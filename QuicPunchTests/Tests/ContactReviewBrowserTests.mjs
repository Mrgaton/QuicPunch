import {launchBrowser, startPreviewServer, closeBrowserFixture, mapStatusMessage} from '../Fixtures/BrowserFixture.mjs';
// Real home UI against the isolated fixture host; no real contacts or trust changes.

import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({ viewport: { width: 1280, height: 900 } });
  const errors = []; page.on('pageerror', error => errors.push(error.message));
  let eligible = false;
  await page.routeWebSocket('**/ws?*', socket => {
    const backend = socket.connectToServer();
    socket.onMessage(message => backend.send(message));
    backend.onMessage(message => socket.send(mapStatusMessage(message, status => ({
      ...status, peers: status.peers.map(peer => ({...peer, reviewEligible: !peer.isTrusted && eligible}))
    }))));
  });
  await page.goto(url);
  const all = page.locator('[data-contact-filter="all"]');
  const review = page.locator('[data-contact-filter="review"]');
  const reviewNotice = page.locator('#untrustedAlert');
  const reviewNoticeTitle = page.locator('#untrustedAlertTitle');
  const newContact = page.locator('#homeContacts .contact-card').filter({hasText:'Dispositivo nuevo'});
  await page.locator('#homeContactCount').filter({hasText:'2'}).waitFor();
  assert.equal(await newContact.count(), 0);
  assert.equal(await reviewNotice.isVisible(), false);
  assert.equal(await page.locator('#untrustedNavCount').isVisible(), false);
  assert.equal(await page.locator('#homeReviewCount').isVisible(), false);
  await review.click();
  await newContact.waitFor();
  assert.match(await newContact.textContent(), /Sin confianza/);
  assert.equal(await newContact.evaluate(card => card.classList.contains('needs-review')), false);
  assert.equal(await page.locator('#homeContactDetail').getByRole('button', {name:'No confiar: Dispositivo nuevo'}).isVisible(), true);
  await all.click();
  assert.equal(await newContact.count(), 0);

  await page.evaluate(() => QP.navigate('/settings.html?section=contacts'));
  const advancedReview = page.locator('[data-subtab="tab-untrusted-peers"]');
  assert.equal(await page.locator('#untrustedTabCount').isVisible(), false);
  await advancedReview.click();
  await page.locator('#untrustedPeers tr').filter({hasText:'Dispositivo nuevo'}).waitFor();
  await page.evaluate(() => QP.navigate('/'));

  eligible = true;
  await page.evaluate(async () => { await refreshDashboard(); });
  await page.locator('#homeContactCount').filter({hasText:'3'}).waitFor();
  assert.equal(await page.locator('.connection-overview').count(), 0);
  assert.deepEqual(await page.locator('[data-contact-filter]').evaluateAll(nodes => nodes.map(n => n.dataset.contactFilter)), ['all','saved','review']);
  assert.equal(await newContact.count(), 0, 'Todos excludes contacts pending review');
  assert.equal(await page.locator('#homeAllFilterCount').textContent(), '2');
  assert.equal(await page.locator('#homeReviewCount').textContent(), '1');
  assert.equal(await page.locator('#untrustedNavCount').textContent(), '1');
  await page.locator('#contactSearch').fill('Dispositivo nuevo');
  assert.equal(await newContact.count(), 0, 'Search in Todos keeps the filter');
  await page.locator('#contactSearch').clear();
  await page.locator('#openUntrustedBtn').press('Enter');
  assert.equal(await review.getAttribute('aria-pressed'), 'true');
  assert.equal(await newContact.count(), 1);
  assert.equal(await reviewNoticeTitle.textContent(), 'Hay 1 contacto nuevo sin revisar');
  assert.equal(await page.locator('#openUntrustedBtn').isVisible(), false, 'Por revisar must expose contact decisions without a second review step');
  await page.screenshot({path:'.artifacts/contact-review-direct-desktop.png',fullPage:true});
  await page.getByRole('button', {name:'Revisar contacto: Dispositivo nuevo',exact:true}).click();
  const reviewDialog = page.getByRole('dialog', {name:'Revisar identidad'});
  await reviewDialog.waitFor();
  const fingerprint = reviewDialog.locator('.identity-fingerprint');
  const expected = await page.evaluate(() => QP.identity.normalize(QP.state.status.peers.find(peer => !peer.isTrusted)).toUpperCase());
  assert.equal((await fingerprint.textContent()).replaceAll(' ', ''), expected);
  await page.screenshot({path:'.artifacts/contact-identity-review-desktop.png'});
  await page.getByRole('button', {name:'Ahora no',exact:true}).click();
  assert.equal(await reviewNotice.isVisible(), true, 'Deferring review must keep the pending indicator');
  // Failed saves must leave the contact pending and the decision retryable.
  let fail = true;
  await page.route('**/api/peer/trust', async route => {
    if (fail) { fail = false; await route.fulfill({status:500,json:{error:'Revisión no guardada'}}); }
    else await route.continue();
  });
  await page.getByRole('button', {name:'No confiar: Dispositivo nuevo',exact:true}).click();
  await page.locator('#openNotificationHistory').click();
  await page.locator('#notificationHistoryList [data-kind="error"]').getByText('Revisión no guardada', {exact:true}).waitFor();
  await page.keyboard.press('Escape');
  assert.equal(await page.getByRole('button', {name:'No confiar: Dispositivo nuevo',exact:true}).isEnabled(), true);
  assert.equal(await reviewNotice.isVisible(), true);
  await page.getByRole('button', {name:'No confiar: Dispositivo nuevo',exact:true}).click();
  await reviewNotice.waitFor({state:'hidden'});
  assert.equal(await page.locator('#homeContacts .contact-card').count(), 1);
  assert.match(await page.locator('#homeContacts').textContent(), /Sin confianza · revisado/);
  assert.equal(await review.evaluate(node => node.classList.contains('needs-attention')), false);
  assert.equal(await page.locator('#untrustedAlert').isVisible(), false);
  await page.reload(); await page.locator('#homeContactCount').filter({hasText:'2'}).waitFor();
  if(!await page.locator('.contact-options').evaluate(e=>e.open)) await page.locator('.contact-options > summary').click();
  await page.locator('#contactConnectionFilter').selectOption('all'); await review.click();
  assert.equal(await reviewNotice.isVisible(), false, 'Reload revived a reviewed contact');
  // A new connection ID for the same certificate stays reviewed; a different identity is new.
  await page.evaluate(() => {
    const status = structuredClone(QP.state.status);
    const peer = status.peers.find(p => !p.isTrusted);
    peer.id = '00000000-0000-0000-0000-000000000004';
    status.peers.push({...peer,id:'00000000-0000-0000-0000-000000000005',certHash:btoa('x'.repeat(32)),name:'Otra identidad',isQuicConnected:true});
    status.peers.find(p => p.name === 'Mi ordenador').connectionState = 'connecting';
    status.activeInterrogations = [{id:'fixture-attempt',certHash:btoa('y'.repeat(32)),name:'Invitación en curso',networkType:'Wan'}];
    QP.emit('status_updated', status);
  });
  assert.equal(await reviewNoticeTitle.textContent(), 'Hay 1 contacto nuevo sin revisar');
  assert.equal(await page.locator('#homeReviewCount').textContent(), '1');
  assert.equal(await page.locator('#homeContacts .needs-review').count(), 1);
  assert.match(await page.locator('#homeContacts').textContent(), /Otra identidad/);
  await all.click();
  assert.equal(await newContact.count(), 0, 'Reviewed contacts without trust stay out of Todos');
  assert.doesNotMatch(await page.locator('#homeContacts').textContent(), /Otra identidad/);
  assert.equal(await page.locator('#homeAllFilterCount').textContent(), '3');
  assert.equal(await page.locator('#homeConnectedFilterCount').textContent(), 'Conectados (1)');
  await page.locator('#contactConnectionFilter').selectOption('connecting');
  assert.equal(await page.locator('#homeContacts .contact-card').count(), 2);
  assert.match(await page.locator('#homeContacts').textContent(), /Mi ordenador/);
  await page.getByRole('button', {name:'Seleccionar a Invitación en curso',exact:true}).click();
  await page.getByRole('button', {name:'Cancelar búsqueda: Invitación en curso',exact:true}).waitFor();
  assert.doesNotMatch(await page.locator('#homeContacts').textContent(), /Sin confianza|pendiente de revisión/);
  await page.evaluate(() => {
    const status = structuredClone(QP.state.status);
    const reviewed = status.peers.find(p => !p.isTrusted);
    status.savedPeers.push({...reviewed,isSaved:true});
    status.peers = status.peers.filter(p => p.id !== reviewed.id);
    QP.emit('status_updated', status);
  });
  if(!await page.locator('.contact-options').evaluate(e=>e.open)) await page.locator('.contact-options > summary').click();
  await page.locator('#contactConnectionFilter').selectOption('all'); await review.click();
  assert.equal(await page.locator('#homeContacts .contact-card').count(), 1, 'Saved untrusted contacts must remain in Sin confianza while offline');
  assert.match(await page.locator('#homeContacts').textContent(), /Sin confianza · revisado/);
  assert.equal(await reviewNotice.isVisible(), false);
  await page.setViewportSize({width:390,height:844}); await page.locator('#contactConnectionFilter').selectOption('all'); await review.click();
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'Home overflows on phones');
  await page.screenshot({path:'.artifacts/contact-review-mobile.png',fullPage:true});
  // Acceptance is directly available in Por revisar, with duplicate decisions blocked in flight.
  await page.reload(); await page.locator('#homeContactCount').filter({hasText:'2'}).waitFor(); await review.click();
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'Direct review actions overflow on phones');
  await page.screenshot({path:'.artifacts/contact-review-direct-mobile.png',fullPage:true});
  let finishTrust, decisions = [];
  await page.route('**/api/peer/trust', async route => {
    decisions.push(route.request().postDataJSON());
    await new Promise(resolve => finishTrust = resolve);
    await route.continue();
  });
  await page.getByRole('button', {name:'Aceptar contacto: Dispositivo nuevo',exact:true}).click();
  await page.waitForFunction(() => document.querySelector('[data-action-key$=":trust"]').disabled);
  assert.equal(decisions.length, 1);
  assert.equal(await page.locator('dialog.contact-review').count(), 0, 'Acceptance must not require an extra dialog');
  assert.equal(await page.getByRole('button', {name:'Revisar contacto: Dispositivo nuevo',exact:true}).isDisabled(), true);
  finishTrust(); await page.locator('#homeContacts .contact-card').waitFor({state:'detached'});
  assert.equal(decisions[0].trust, true);
  assert.equal(await page.locator('#homeReviewCount').textContent(), '0');
  await all.click();
  await newContact.waitFor();
  assert.equal(await page.locator('#homeAllFilterCount').textContent(), '3');
  assert.equal(await page.getByRole('button', {name:'Aceptar contacto: Dispositivo nuevo',exact:true}).count(), 0);
  assert.equal(errors.length, 0, errors.join('\n'));
  console.log('PASS home contacts: direct accept/decline, duplicate decision blocking, independent filters, pending attention, optional identity review, save failure/retry, reload, stable identity and mobile layout');
} finally { await closeBrowserFixture(browser, server); }

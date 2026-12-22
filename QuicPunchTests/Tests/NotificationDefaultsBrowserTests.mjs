import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
import {mkdirSync} from 'node:fs';
import assert from 'node:assert/strict';

const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  mkdirSync('.artifacts/notification-defaults', {recursive:true});
  const page = await browser.newPage({viewport:{width:1280,height:1000}}), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.addInitScript(() => {
    window.nativeMessages = [];
    Object.defineProperty(window, 'external', {value:{
      receiveMessage: callback => { window.receiveNativeMessage = callback; },
      sendMessage: message => window.nativeMessages.push(message)
    }});
  });
  const hash = '01'.repeat(32);
  let settings = {startWithSystem:true,runInBackground:true,notifications:{
    enabled:true,desktop:true,inApp:true,sound:true,preview:true,whileFocused:true,
    doNotDisturb:false,quietHours:false,quietStart:1320,quietEnd:480,volume:60,tone:'soft',features:{},contacts:{}
  }};
  let reject = false, saves = 0;
  await page.route('**/api/app/preferences', async route => {
    if (route.request().method() === 'POST') {
      saves++;
      if (reject) { reject = false; return route.fulfill({status:503,json:{error:'Prueba de reintento'}}); }
      settings = route.request().postDataJSON();
    }
    return route.fulfill({json:{success:true,settings,startupSupported:true,platformHelp:'Prueba aislada'}});
  });
  // Keep the preview server's periodic snapshot from replacing the 1,000-contact fixture.
  let synthetic = false;
  await page.routeWebSocket(/\/ws\?/, socket => {
    const backend = socket.connectToServer();
    backend.onMessage(message => { if (!synthetic) socket.send(message); });
  });
  await page.goto(url+'settings.html?section=notifications');
  await page.waitForFunction(()=>!document.getElementById('appBehaviorFields').disabled);
  await page.click('#noticeExceptions > summary');
  const applied = () => page.locator('#appBehaviorStatus').filter({hasText:'Todos los cambios aplicados'}).waitFor();
  const contact = page.locator(`[data-contact="${hash}"]`);
  const setting = field => page.locator(`#noticeContact-${hash}-${field}`);
  assert.equal(await contact.locator('.notice-contact-badge').textContent(), 'Predeterminados');
  await page.locator('#noticeContactDefault-enabled').uncheck(); await applied();
  assert.equal(settings.notifications.contactDefaults.enabled, false);
  assert.deepEqual(settings.notifications.contacts, {}, 'Changing defaults must not materialize contact overrides');
  assert.ok((await page.locator('.notice-contact-copy small').allTextContents()).every(text=>text==='Sin avisos'));
  await contact.locator('summary').click();
  await setting('enabled').selectOption('true'); await applied();
  assert.deepEqual(settings.notifications.contacts[hash], {enabled:true}, 'Explicit allow must survive a disabled default');
  assert.equal(await contact.locator('.notice-contact-copy small').textContent(), 'Ventanas y sonido');
  assert.equal(await setting('sound').inputValue(), 'inherit');
  await page.locator('#noticeContactDefault-sound').uncheck(); await applied();
  assert.equal(await contact.getAttribute('open'), '');
  assert.equal(await contact.locator('.notice-contact-copy small').textContent(), 'Solo ventanas');
  await setting('sound').selectOption('true'); await applied();
  await page.reload(); await page.waitForFunction(()=>!document.getElementById('appBehaviorFields').disabled);
  await page.click('#noticeExceptions > summary');
  await contact.locator('summary').click();
  assert.equal(await setting('enabled').inputValue(), 'true');
  assert.equal(await setting('sound').inputValue(), 'true');
  assert.equal(await setting('popup').inputValue(), 'inherit');
  assert.equal(await page.locator('#noticeContactDefault-enabled').isChecked(), false);
  const savedBeforeFilter = saves;
  await page.locator('#noticeOnlyCustom').check();
  assert.equal(await page.locator('.notice-contact').count(), 1);
  await page.locator('#noticeContactSearch').fill('ninguna coincidencia');
  assert.match(await page.locator('#noticeContactRules').innerText(), /No hay contactos/);
  await page.locator('#noticeContactSearch').fill('Ana');
  assert.equal(await page.locator('.notice-contact').count(), 1);
  assert.equal(saves, savedBeforeFilter, 'Search and filters must not save preferences');
  await contact.locator('summary').click();
  reject = true; await setting('popup').selectOption('false');
  await page.locator('#retryAppBehavior').waitFor({state:'visible'});
  assert.equal(settings.notifications.contacts[hash].popup, undefined);
  assert.equal(await setting('popup').inputValue(), 'inherit', 'The failed edit rolls back until retry');
  await page.locator('#retryAppBehavior').click(); await applied();
  assert.equal(settings.notifications.contacts[hash].popup, false);
  await setting('popup').selectOption('inherit'); await applied();
  assert.equal(settings.notifications.contacts[hash].popup, undefined);
  await page.locator('#noticeContactSearch').fill('');
  await page.locator('#noticeOnlyCustom').uncheck();
  await page.locator('#noticeDnd').check(); await applied();
  assert.match(await page.locator('#noticeGlobalWarning').innerText(), /No molestar/);
  assert.equal(await page.locator('#noticeEffective').innerText(),'No molestar');
  await page.locator('#noticeResume').click(); await applied();
  assert.equal(await page.locator('#noticeDnd').isChecked(),false);
  for (const width of [1920,1280,390,320]) {
    await page.setViewportSize({width,height:1000});
    await page.locator('#noticeExceptions').scrollIntoViewIfNeeded();
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth), 'Page overflows at '+width);
    for (const select of await contact.locator('select').all()) {
      const rect = await select.boundingBox();
      assert.ok(rect.width>120 && rect.x>=0 && rect.x+rect.width<=width, 'Contact selector is clipped at '+width);
    }
    await page.locator('#noticeExceptions').screenshot({path:`.artifacts/notification-defaults/contacts-${width}.png`});
  }
  await contact.getByRole('button', {name:'Usar todos los predeterminados'}).click(); await applied();
  assert.equal(settings.notifications.contacts[hash], undefined);
  assert.equal(await contact.locator('.notice-contact-copy small').textContent(), 'Sin avisos');
  await setting('enabled').selectOption('true'); await applied();
  await page.locator('#noticeOnlyCustom').check();
  await setting('enabled').focus();
  await setting('enabled').selectOption('inherit'); await applied();
  assert.equal(await page.locator('.notice-contact').count(), 0);
  assert.match(await page.locator('#noticeContactRules').innerText(), /Todos tus contactos usan los predeterminados/);
  assert.equal(await page.locator('#noticeContactSearch').evaluate(node=>node===document.activeElement), true);
  await page.waitForFunction(() => window.nativeMessages.includes('quicnet:navigation:ready'));
  const chatTarget = '/chat.html?peer=00000000-0000-0000-0000-000000000001';
  await page.evaluate(target => {
    window.beforeNativeNavigation = QP;
    window.receiveNativeMessage('quicnet:navigate:' + target);
  }, chatTarget);
  await page.waitForURL('**' + chatTarget);
  assert.equal(await page.locator('#view-chat').isVisible(), true);
  assert.equal(await page.evaluate(() => window.beforeNativeNavigation === QP), true, 'The native click must reuse the running web app');
  await page.evaluate(() => {
    window.receiveNativeMessage('quicnet:navigate://example.invalid/call.html');
    window.receiveNativeMessage('quicnet:navigate:/api/shutdown');
  });
  assert.equal(new URL(page.url()).pathname + new URL(page.url()).search, chatTarget);
  await page.evaluate(() => window.receiveNativeMessage('quicnet:navigate:/settings.html?section=notifications'));
  await page.waitForURL('**/settings.html?section=notifications');
  await page.locator('#settings-notifications').waitFor();
  await page.locator('#noticeOnlyCustom').uncheck();
  synthetic = true;
  await page.evaluate(() => {
    const savedPeers = Array.from({length:1000}, (_,i) => ({
      id:'test-'+i, name:i===999?'Ángeles':'Amigo '+i, certHash:String(i+1).padStart(64,'0')
    }));
    QP.state.status = {...QP.state.status, savedPeers, peers:[]};
    QP.emit('status_updated', QP.state.status);
  });
  assert.equal(await page.locator('.notice-contact').count(),30);
  await page.locator('#noticeMore').click();
  assert.equal(await page.locator('.notice-contact').count(),60);
  await page.locator('#noticeContactSearch').fill('angeles');
  assert.equal(await page.locator('.notice-contact').count(),1);
  assert.equal(await page.locator('.notice-contact-copy strong').textContent(),'Ángeles');
  assert.deepEqual(errors, []);
  console.log('PASS notification defaults: one-contact allow list, per-field inheritance, explicit true, persistence, reset, search/filter, save retry, global limits and 320–1920px layouts');
} finally { await closeBrowserFixture(browser, server); }

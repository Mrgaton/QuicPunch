import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page=await browser.newPage({viewport:{width:1440,height:1000}}),errors=[];
  page.on('pageerror',error=>errors.push(error.message));
  let customName = 'Ana';
  await page.route('**/api/profile', async route => {
    if (route.request().method() === 'POST') customName = route.request().postDataJSON().displayName;
    await route.fulfill({json:{customName,deviceName:'Mi portátil',displayName:customName||'Mi portátil'}});
  });
  let settings={startWithSystem:true,runInBackground:true,notifications:{enabled:true,desktop:true,inApp:true,sound:true,preview:true,whileFocused:true,doNotDisturb:false,doNotDisturbUntil:null,quietHours:false,quietStart:1320,quietEnd:480,volume:60,tone:'soft',features:{},contacts:{}}};
  await page.route('**/api/app/preferences', async route => {
    if (route.request().method() === 'POST') settings=route.request().postDataJSON();
    await route.fulfill({json:{success:true,settings,startupSupported:true,platformHelp:'Al cerrar la ventana, QuicNet continúa en segundo plano.'}});
  });
  await page.goto(url+'settings.html');
  await page.locator('#settings-profile').waitFor();
  assert.equal(await page.locator('[data-settings-panel]:visible').count(),1);
  assert.equal(await page.locator('#appBehaviorForm').isVisible(),false);
  await page.locator('#profileDisplayName').fill('Mi nuevo nombre');
  await page.locator('#settings-tab-notifications').click();
  await page.locator('#settings-tab-profile').click();
  assert.equal(await page.locator('#profileDisplayName').inputValue(),'Mi nuevo nombre','Changing categories discarded a draft');
  await page.locator('#profileSave').click();
  await page.locator('#profileSaveStatus').filter({hasText:'Nombre guardado'}).waitFor();
  assert.equal(customName,'Mi nuevo nombre');
  await page.locator('#settings-tab-contacts').click();
  const savedRows = page.locator('#savedPeersBody > li');
  const identities = savedRows.locator('.identity-mark');
  await identities.first().waitFor();
  assert.equal(await identities.nth(0).locator('.ci-avatar').getAttribute('data-user-presence'), 'unknown',
    'A contact with a QUIC tunnel and unknown presence is still connected');
  assert.equal(await identities.nth(1).locator('.ci-avatar').getAttribute('data-user-presence'), 'offline',
    'A contact without a QUIC tunnel or current announcement is offline');
  assert.equal(await page.locator('#settings-contacts summary').count(), 0, 'Fixed categories must not be collapsible');
  assert.equal(await savedRows.first().locator('.identity-fingerprint').count(), 0);
  await identities.first().focus();
  await page.keyboard.press('Enter');
  const identity = page.getByRole('dialog', {name: /Identidad de Ana/});
  await identity.waitFor();
  assert.equal((await identity.locator('.identity-fingerprint').textContent()).replaceAll(' ', ''), '01'.repeat(32));
  await page.keyboard.press('Escape');
  await identity.waitFor({state: 'hidden'});
  assert.ok(await identities.first().evaluate(button => document.activeElement === button));
  const sections=await page.locator('[data-settings-section]').evaluateAll(tabs=>tabs.map(tab=>tab.dataset.settingsSection));
  assert.deepEqual(sections,['profile','notifications','media','startup','updates','privacy','permissions','contacts','feedback','connection','diagnostics']);
  assert.deepEqual(await page.locator('#settingsCategory option').evaluateAll(options=>options.map(option=>option.value)),sections);
  assert.deepEqual(await page.locator('[data-settings-panel]').evaluateAll(panels=>panels.map(panel=>panel.dataset.settingsPanel)).then(panels=>panels.sort()),[...sections].sort());
  for(const section of sections) {
    await page.locator('#settings-tab-'+section).click();
    assert.equal(await page.locator('[data-settings-panel]:visible').getAttribute('id'),'settings-'+section);
    assert.equal(await page.locator('#settings-tab-'+section).getAttribute('aria-selected'),'true');
  }
  await page.goBack();await page.locator('#settings-connection').waitFor();
  await page.goForward();await page.locator('#settings-diagnostics').waitFor();
  await page.reload();await page.locator('#settings-diagnostics').waitFor();
  await page.locator('#settings-tab-profile').focus();await page.keyboard.press('ArrowDown');
  await page.locator('#settings-notifications').waitFor();
  assert.equal(await page.locator('#settings-tab-notifications').evaluate(tab=>tab===document.activeElement),true);
  await page.keyboard.press('End');await page.locator('#settings-diagnostics').waitFor();
  await page.keyboard.press('Home');await page.locator('#settings-profile').waitFor();
  await page.locator('#settings-tab-notifications').click();
  await page.locator('#noticeVolume').focus();
  const savedVolume = page.waitForResponse(response => response.url().endsWith('/api/app/preferences') && response.request().method() === 'POST');
  await page.keyboard.press('ArrowRight');
  await savedVolume;
  assert.equal(settings.notifications.volume, 61, 'Volume changed by keyboard was not saved');
  const feedbackPosts = [];
  let recentErrors = [];
  await page.route('**/api/app/feedback', async route => {
    if (route.request().method() === 'GET') return route.fulfill({json: {errors: recentErrors, limit: 5}});
    feedbackPosts.push(route.request().postDataJSON());
    if (feedbackPosts.length === 1) {
      await route.fulfill({status: 503, json: {success: false, error: 'Servidor no disponible'}});
      return;
    }
    await route.fulfill({status: 202, body: ''});
  });
  await page.locator('#settings-tab-feedback').click();
  const feedback = page.getByLabel('Mensaje', {exact: true});
  const feedbackStatus = page.locator('#feedbackStatus');
  await feedback.fill('  ');
  await page.getByRole('button', {name: 'Enviar comentario', exact: true}).click();
  await feedbackStatus.filter({hasText: 'Escribe un comentario'}).waitFor();
  assert.deepEqual(feedbackPosts, []);
  const draft = 'Me gustaría poder personalizar los atajos.';
  await feedback.fill(draft);
  await page.locator('#settings-tab-updates').click();
  await page.locator('#settings-tab-feedback').click();
  assert.equal(await feedback.inputValue(), draft);
  await page.setViewportSize({width:390,height:844});
  await page.locator('.nav-link[data-page="chat"]').click();
  await page.locator('.nav-link[data-page="settings"]').click();
  await page.locator('#settings-feedback').waitFor();
  assert.equal(new URL(page.url()).searchParams.get('section'), 'feedback');
  assert.equal(await feedback.inputValue(), draft);
  assert.ok(await feedback.evaluate(message => message === document.activeElement));
  await page.reload();
  await page.locator('#settings-feedback').waitFor();
  assert.equal(await feedback.inputValue(), draft);
  assert.equal(await page.textContent('#feedbackCount'), draft.length + ' / 1000');
  await page.setViewportSize({width:1440,height:1000});
  await page.getByRole('button', {name: 'Enviar comentario', exact: true}).click();
  await feedbackStatus.filter({hasText: 'Servidor no disponible'}).waitFor();
  assert.equal(await feedback.inputValue(), draft);
  // The submit button sits next to the message; the privacy notice follows it.
  await feedback.focus();
  await page.keyboard.press('Tab');
  assert.equal(await page.locator('#sendFeedback').evaluate(button => button === document.activeElement), true);
  await page.keyboard.press('Tab');
  const privacyLink = page.getByRole('link', {name: 'Consulta el aviso de privacidad'});
  assert.equal(await privacyLink.evaluate(link => link === document.activeElement), true);
  await page.keyboard.press('Enter');
  const notice = page.frameLocator('#privacyOverlayContent');
  await notice.getByRole('heading', {name: 'Aviso de privacidad', exact: true}).waitFor();
  assert.match(await notice.locator('main').textContent(), /CoreServer.*Discord/s);
  assert.equal(await notice.getByRole('link', {name: 'Volver'}).count(), 0, 'The notice has a single way out');
  // The notice must not scroll inside its scrolling dialog: the frame grows to the height of its content.
  await page.waitForFunction(() => {
    const frame = document.getElementById('privacyOverlayContent');
    return frame.clientHeight > 300 && frame.contentDocument.documentElement.scrollHeight <= frame.clientHeight;
  });
  await page.locator('#closePrivacyOverlay').click();
  await page.locator('#privacyOverlay').waitFor({state: 'hidden'});
  await page.locator('#privacyOverlayContent:not([src])').waitFor({state: 'attached'});
  assert.equal(await privacyLink.evaluate(link => link === document.activeElement), true);
  assert.equal(await feedback.inputValue(), draft);
  await page.keyboard.press('Shift+Tab');
  assert.equal(await page.locator('#sendFeedback').evaluate(button => button === document.activeElement), true);
  await page.keyboard.press('Enter');
  await feedbackStatus.filter({hasText: 'Comentario recibido'}).waitFor();
  assert.equal(await feedback.inputValue(), '');
  assert.equal(await page.evaluate(() => sessionStorage.getItem('quicnet.feedbackDraft')), null);
  assert.deepEqual(feedbackPosts, [{message: draft}, {message: draft}]);
  // Recent errors: off by default, reviewed as they will be sent, and only the selected ones leave.
  const attach = page.getByRole('switch', {name: 'Adjuntar errores recientes'}), errorList = page.locator('#feedbackErrorList');
  assert.ok(await attach.isDisabled(), 'Without errors there is nothing to attach');
  recentErrors = Array.from({length: 7}, (_, i) => ({id: 'e' + i, source: ['web', 'app', 'crash'][i % 3], title: 'Fallo ' + i,
    text: `Fallo ${i}\n  at <b>send</b> (app.js:${i}:1)`, at: Date.now() - i * 60000, count: i + 1}));
  await page.locator('#settings-tab-updates').click();
  await page.locator('#settings-tab-feedback').click();
  await page.waitForFunction(() => !document.getElementById('feedbackAttachErrors').disabled);
  assert.ok(!await attach.isChecked() && !await errorList.isVisible(), 'Errors must not be attached without asking');
  await attach.click();
  const checks = errorList.getByRole('checkbox');
  assert.equal(await errorList.locator('input:checked').count(), 3);
  await errorList.getByText('Ver traza').first().click();
  assert.equal(await errorList.locator('pre').first().textContent(), recentErrors[0].text);
  await checks.nth(3).check(); await checks.nth(4).check();
  assert.ok(await checks.nth(5).isDisabled(), 'The limit of attached errors is not applied');
  await checks.nth(0).uncheck(); await checks.nth(2).uncheck();
  assert.ok(await checks.nth(5).isEnabled());
  assert.match(await page.textContent('#feedbackErrorsHelp'), /Se enviarán 3 de 7/);
  await feedback.fill(draft);
  await page.locator('#sendFeedback').click();
  await feedbackStatus.filter({hasText: 'Comentario recibido'}).waitFor();
  assert.deepEqual(feedbackPosts.at(-1), {message: draft, errors: ['e1', 'e3', 'e4']});
  await errorList.waitFor({state: 'hidden'});
  assert.ok(!await attach.isChecked(), 'The next comment must ask again');
  for(const theme of ['dark']) {
    await page.evaluate(theme=>document.documentElement.dataset.theme=theme,theme);
    for(const width of [2048,1280,844,390,320]) {
      await page.setViewportSize({width,height:1000});
      for(const section of sections) {
        if(width>1000) await page.locator('#settings-tab-'+section).click();
        else await page.locator('#settingsCategory').selectOption(section);
        await page.locator('#settings-'+section).waitFor();
        assert.equal(await page.locator('[data-settings-panel]:visible').count(),1);
        assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),`${section} overflows at ${width}`);
        if (section === 'contacts') {
          await page.locator('#savedPeersBody').getByRole('button', {name: /^Permisos de /}).first().click();
          const sheet = page.getByRole('dialog', {name: /^Permisos de /});
          await sheet.locator('.permission-row').first().waitFor();
          assert.ok(await sheet.evaluate(node => node.scrollWidth <= node.clientWidth && node.getBoundingClientRect().right <= innerWidth),
            `Contact permissions overflow at ${width}`);
          await page.keyboard.press('Escape');
          await sheet.waitFor({state: 'hidden'});
        }
        if (section === 'diagnostics') {
          assert.ok(await page.locator(`#settings-${section} .subtabs-bar`).evaluate(bar => bar.scrollWidth <= bar.clientWidth),
            `${section} hides category buttons in a horizontal scroller at ${width}`);
          for (const tab of await page.locator(`[data-group="diagtabs"]`).all()) {
            await tab.click();
            assert.ok(await page.locator('#' + await tab.getAttribute('data-subtab')).isVisible());
          }
        }
        if (section === 'diagnostics' && width <= 680) {
          await page.locator('[data-subtab="tab-stun-mapping"]').click();
          assert.ok((await page.locator('#stunMappings').boundingBox()).width > 100,
            'Mobile STUN mapping text is clipped inside a zero-width table cell');
        }
        if(['profile','notifications','feedback'].includes(section)&&[1280,390].includes(width))
          await page.screenshot({path:`.artifacts/settings-${section}-${theme}-${width}.png`});
      }
    }
  }
  await page.evaluate(()=>QP.navigate('dashboard'));
  await page.evaluate(()=>QP.navigate('settings'));
  await page.locator('#settings-profile').waitFor();
  await page.goto(url+'settings.html?section=unknown');await page.locator('#settings-profile').waitFor();
  assert.equal(await page.locator('#settingsCategory').inputValue(),'profile');
  assert.deepEqual(errors,[]);
  console.log('PASS settings categories: profile default, all sections, keyboard, history, reload, safe fallback and 320–2048px dark layouts');
} finally {await closeBrowserFixture(browser, server);}

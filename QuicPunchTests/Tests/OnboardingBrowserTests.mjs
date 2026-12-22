import {strict as assert} from 'node:assert';
import {mkdirSync} from 'node:fs';
import {closeBrowserFixture, launchBrowser, startPreviewServer} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer(['--interactive']);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const profile = {required: true, saved: false, displayName: '', deviceName: 'Mi equipo',
    torName: 'tor-f82eab', startupSupported: true, startWithSystem: false, runInBackground: false,
    sendErrorReports: null, reportingDestination: 'https://test.invalid/logs/post',
    privacyVersion: 1, reportsPending: true, wanDiscoveryPending: true};
  const page = await browser.newPage({viewport: {width: 1180, height: 820}});
  let submitted;
  const state = {...profile};
  const decisions = [];
  const overlay = page.locator('#privacyOverlay');
  const wizard = page.frameLocator('#privacyOverlayContent');
  await page.addInitScript(() => {
    if (location.pathname === '/onboarding.html' && window === window.top)
      window.__qp_confirmUpdateStartup = async () => {
        window.updateStartupConfirmed = !document.querySelector('.onboarding-modes').disabled;
      };
  });
  await page.route('**/api/onboarding', async route => {
    if (route.request().method() === 'POST') {
      const choice = route.request().postDataJSON();
      if (state.required) {
        submitted = choice;
        Object.assign(state, {required: false, saved: true});
      } else {
        decisions.push(choice);
        if (typeof choice.sendErrorReports === 'boolean')
          Object.assign(state, {sendErrorReports: choice.sendErrorReports, reportsPending: false});
        if (typeof choice.wanDiscovery === 'boolean') state.wanDiscoveryPending = false;
      }
    }
    await route.fulfill({json: state});
  });
  await page.goto(url + 'onboarding.html');
  const wan = page.getByRole('radio', {name: 'WAN', exact: true});
  const tor = page.getByRole('radio', {name: 'Solo Tor', exact: true});
  const next = page.getByRole('button', {name: 'Continuar'});
  await page.waitForFunction(() => !document.querySelector('.onboarding-modes').disabled);
  await page.waitForFunction(() => window.updateStartupConfirmed === true);
  assert.equal(await next.isDisabled(), true);
  assert.equal(await wan.isChecked() || await tor.isChecked(), false);
  await page.keyboard.press('Tab');
  assert.equal(await wan.evaluate(input => document.activeElement === input), true);
  await page.keyboard.press('Space');
  await page.keyboard.press('ArrowRight');
  assert.equal(await tor.isChecked(), true);
  await page.keyboard.press('Tab');
  await page.keyboard.press('Enter');
  const heading = page.getByRole('heading', {name: 'Configura tu perfil'});
  assert.equal(await heading.evaluate(node => document.activeElement === node), true);
  assert.equal(await page.locator('#onboarding-display-preview').textContent(), 'tor-f82eab');
  const animation = await heading.evaluate(node => getComputedStyle(node.parentElement).animationName);
  assert.equal(animation, 'onboarding-enter');
  await page.locator('#onboarding-display-name').fill('Ada');
  await page.getByRole('button', {name: 'Volver'}).click();
  await wan.check();
  await next.click();
  assert.equal(await page.locator('#onboarding-display-preview').textContent(), 'Ada');
  await next.click();
  await page.getByRole('switch', {name: /Continuar en segundo plano/}).check();
  assert.equal(await page.getByRole('switch', {name: /Iniciar con el sistema/}).isChecked(), false);
  assert.equal(submitted, undefined);
  await page.getByRole('button', {name: 'Terminar y conectar'}).click();
  await page.waitForURL(url);
  assert.deepEqual(submitted, {mode: 'wan', displayName: 'Ada', approveIdentity: false, startWithSystem: false, runInBackground: true});

  const reportsHeading = wizard.getByRole('heading', {name: 'Informes automáticos de errores'});
  await reportsHeading.waitFor();
  assert.equal(await reportsHeading.evaluate(node => node === document.activeElement), true);
  assert.ok(!(await wizard.locator('main').textContent()).includes(profile.reportingDestination));
  mkdirSync('.artifacts/privacy-validation', {recursive: true});
  await overlay.screenshot({path: '.artifacts/privacy-validation/wizard-desktop.png'});
  await wizard.getByRole('button', {name: 'Ahora no'}).click();
  await overlay.waitFor({state: 'hidden'});
  assert.deepEqual(decisions, []);

  await page.goto(url + 'settings.html?section=privacy');
  const review = page.getByRole('button', {name: 'Revisar novedades de privacidad'});
  await review.waitFor();
  await review.press('Enter');
  await reportsHeading.waitFor();
  await wizard.getByRole('link', {name: 'Consultar el aviso de privacidad'}).click();
  await wizard.getByRole('heading', {name: 'Aviso de privacidad', exact: true}).waitFor();
  assert.match(await wizard.locator('main').textContent(), /CoreServer.*Discord/s);
  assert.ok(!(await wizard.locator('main').textContent()).includes(profile.reportingDestination));
  await wizard.getByRole('link', {name: 'Volver'}).click();
  await reportsHeading.waitFor();
  await page.keyboard.press('Escape');
  await overlay.waitFor({state: 'hidden'});
  assert.equal(await review.evaluate(button => button === document.activeElement), true);
  assert.deepEqual(decisions, [], 'Closing must leave the choices pending');

  await review.press('Enter');
  await wizard.getByRole('button', {name: 'Activar informes y continuar'}).press('Enter');
  const wanHeading = wizard.getByRole('heading', {name: 'Descubrimiento público por WAN'});
  await wanHeading.waitFor();
  assert.deepEqual(decisions, [{privacyVersion: 1, sendErrorReports: true}]);
  assert.match(await wizard.locator('#privacy-wan').textContent(), /IP pública, puertos, nombre e identificadores.*conservar copias/s);
  const actions = wizard.locator('#onboarding-choice-actions .btn');
  for (const width of [857, 656, 360]) {
    await page.setViewportSize({width, height: 653});
    const buttons = await actions.evaluateAll(nodes => nodes.map(node => {
      const {left, top, width, height} = node.getBoundingClientRect();
      return {left, top, width, height, fits: node.scrollWidth <= node.clientWidth};
    }));
    assert.equal(buttons.length, 3);
    assert.ok(buttons.every(button => button.fits && button.height >= 44));
    const [activate, decline, later] = buttons;
    if (width > 360) {
      assert.equal(activate.top, decline.top, 'WAN choices must share a row');
      assert.equal(decline.top, later.top, 'Deferral must stay on the WAN choice row');
      assert.ok(activate.left < decline.left && decline.left < later.left);
    } else {
      assert.ok(activate.top < decline.top && decline.top < later.top);
      assert.equal(activate.width, decline.width);
      assert.equal(decline.width, later.width);
    }
  }
  await page.setViewportSize({width: 1180, height: 820});
  await page.locator('#closePrivacyOverlay').click();
  await overlay.waitFor({state: 'hidden'});
  await review.click();
  await wanHeading.waitFor();
  assert.equal(await reportsHeading.count(), 0, 'An answered choice reappeared');
  await wizard.getByRole('button', {name: 'Continuar sin descubrimiento WAN'}).click();
  await overlay.waitFor({state: 'hidden'});
  assert.deepEqual(decisions.at(-1), {privacyVersion: 1, wanDiscovery: false});
  const completedRead = page.waitForResponse('**/api/onboarding');
  await page.goto(url);
  await completedRead;
  await page.waitForFunction(() => QP.isWsConnected);
  assert.equal(await overlay.isVisible(), false);

  const phone = await browser.newPage({viewport: {width: 360, height: 690}, reducedMotion: 'reduce', isMobile: true, hasTouch: true});
  let phoneInitial = true;
  const mobileChoices = [];
  const mobileState = {...profile, startupSupported: false, reportingDestination: null,
    wanDiscoveryPending: false, torDiscoveryPending: true, soloTor: true};
  await phone.route('**/api/onboarding', route => {
    if (route.request().method() === 'POST') {
      const choice = route.request().postDataJSON();
      mobileChoices.push(choice);
      if (choice.sendErrorReports === false) mobileState.reportsPending = false;
      if (choice.torDiscovery === true) mobileState.torDiscoveryPending = false;
    }
    return route.fulfill({json: {...mobileState, required: phoneInitial}});
  });
  await phone.goto(url + 'onboarding.html');
  await phone.getByRole('radio', {name: 'Solo Tor', exact: true}).check();
  assert.equal(await phone.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await phone.getByRole('button', {name: 'Continuar'}).click();
  assert.equal(await phone.locator('#onboarding-profile').evaluate(node => getComputedStyle(node).animationName), 'none');
  await phone.getByRole('button', {name: 'Continuar'}).click();
  assert.equal(await phone.getByRole('switch', {name: /Iniciar con el sistema/}).isDisabled(), true);
  assert.equal(await phone.getByRole('switch', {name: /Continuar en segundo plano/}).isEnabled(), true);
  phoneInitial = false;
  await phone.goto(url);
  const mobileWizard = phone.frameLocator('#privacyOverlayContent');
  await mobileWizard.getByRole('heading', {name: 'Informes automáticos de errores'}).waitFor();
  assert.equal(await mobileWizard.getByRole('button', {name: 'Activar informes y continuar'}).isDisabled(), true);
  assert.match(await mobileWizard.locator('#privacy-report-tor').textContent(), /Solo Tor/);
  assert.equal(await mobileWizard.locator('main').evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await phone.locator('#privacyOverlay').screenshot({path: '.artifacts/privacy-validation/wizard-phone.png'});
  await mobileWizard.getByRole('button', {name: 'Continuar sin informes'}).click();
  await mobileWizard.getByRole('button', {name: 'Revisar descubrimiento Tor'}).click();
  const torWarning = phone.getByRole('dialog', {name: 'Privacidad del descubrimiento por Tor'});
  await torWarning.waitFor();
  assert.equal(await mobileWizard.locator('dialog.tor-discovery-warning').count(), 0, 'The warning is constrained by the privacy iframe');
  assert.ok(await torWarning.evaluate(dialog => dialog.scrollHeight <= dialog.clientHeight + 1), 'The warning scrolls at the phone viewport');
  const keepDisabled = torWarning.getByRole('button', {name: 'Mantener desactivado'});
  const activateTor = torWarning.getByRole('button', {name: 'Activar descubrimiento Tor'});
  const cancelBounds = await keepDisabled.boundingBox(), activateBounds = await activateTor.boundingBox();
  assert.ok(activateBounds.y - cancelBounds.y - cancelBounds.height >= 12, 'Warning buttons need space between their touch targets');
  await torWarning.screenshot({path: '.artifacts/privacy-validation/tor-warning-phone.png'});
  await phone.setViewportSize({width: 1669, height: 919});
  assert.ok(await torWarning.evaluate(dialog => dialog.scrollHeight <= dialog.clientHeight + 1), 'The warning scrolls at the desktop viewport');
  const desktopCancel = await keepDisabled.boundingBox(), desktopActivate = await activateTor.boundingBox();
  assert.ok(desktopActivate.x - desktopCancel.x - desktopCancel.width >= 12, 'Warning buttons need horizontal spacing');
  await phone.setViewportSize({width: 360, height: 690});
  await keepDisabled.click();
  await phone.waitForFunction(() => document.getElementById('privacyOverlayContent').contentDocument.activeElement?.id === 'onboarding-enable');
  assert.deepEqual(mobileChoices, [{privacyVersion: 1, sendErrorReports: false}]);
  await mobileWizard.getByRole('button', {name: 'Revisar descubrimiento Tor'}).click();
  await torWarning.getByRole('checkbox').check();
  await torWarning.getByRole('button', {name: 'Activar descubrimiento Tor'}).click();
  await phone.locator('#privacyOverlay').waitFor({state: 'hidden'});
  assert.deepEqual(mobileChoices.at(-1), {privacyVersion: 1, torDiscovery: true, acknowledgeTorPrivacyRisk: true});

  const minimized = await browser.newPage();
  await minimized.addInitScript(() => { document.hasFocus = () => window.testForeground === true; });
  await minimized.route('**/api/onboarding', route => route.fulfill({json: {...profile, required: false}}));
  const backgroundRead = minimized.waitForResponse('**/api/onboarding');
  await minimized.goto(url + '?background=1');
  await backgroundRead;
  assert.equal(await minimized.locator('#privacyOverlay').isVisible(), false, 'Background launch opened the assistant');
  await minimized.evaluate(() => { window.testForeground = true; window.dispatchEvent(new Event('focus')); });
  await minimized.frameLocator('#privacyOverlayContent').getByRole('heading', {name: 'Informes automáticos de errores'}).waitFor();

  const settings = await browser.newPage();
  await settings.goto(url + 'settings.html?section=privacy');
  const reportingSwitch = settings.getByRole('switch', {name: 'Enviar informes de errores automáticamente'});
  await reportingSwitch.uncheck();
  await settings.getByRole('status').getByText('Envío automático desactivado.').waitFor();
  await settings.reload();
  await reportingSwitch.check();
  await settings.getByRole('status').getByText('Envío automático activado.').waitFor();
  console.log('PASS onboarding, keyboard, background, postponing, notice, independent choices and mobile layout');
} finally {
  await closeBrowserFixture(browser, server);
}

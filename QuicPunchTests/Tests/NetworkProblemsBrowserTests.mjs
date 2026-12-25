// Aviso y diálogo que explican por qué la red no deja conectar.
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

import assert from 'node:assert/strict';
const server = startPreviewServer(['--network-problems']);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  for (const viewport of [{width: 1440, height: 900}, {width: 390, height: 844}]) {
    const page = await browser.newPage({viewport}), errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.goto(url);
    await page.waitForFunction(() => QP.state.status && QP.isWsConnected);
    // The first page solves one problem on every check, so later pages start again from the full list.
    await page.evaluate(() => {
      window.checks = 0;
      window.full = [
        {code: 'proxy-auth', title: 'El proxy pide contraseña', why: 'Motivo <b>uno</b>', action: 'Acción uno'},
        {code: 'udp-blocked', title: 'No deja pasar UDP', why: 'Motivo dos', action: 'Acción dos'}];
      const api = QP.api;
      window.apply = problems => {
        QP.state.status = {...QP.state.status, wan: {...QP.state.status.wan, problems}};
        QP.emit('status_updated', QP.state.status);
        return QP.state.status;
      };
      QP.api = async (path, options) => {
        if (path !== '/api/diagnostics/network') return api(path, options);
        window.checks++;
        return [];
      };
      QP.getStatus = async () => apply(full.slice(checks));
      apply(full);
    });
    const alert = page.locator('#networkAlert');
    await alert.waitFor();
    assert.equal(await page.locator('#networkAlertTitle').textContent(), 'El proxy pide contraseña · y 1 más');
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await alert.getByRole('button', {name: 'Qué puedo hacer'}).click();
    const dialog = page.getByRole('dialog', {name: 'Qué pasa en tu red'});
    await dialog.waitFor();
    assert.equal(await dialog.locator('.diagnosis-causes li').count(), 2);
    assert.match(await dialog.locator('.diagnosis-causes li').first().textContent(), /Motivo <b>uno<\/b>.*Qué hacer: Acción uno/, 'Network text is never HTML');
    if (process.env.QUICNET_SHOTS) await page.screenshot({path: `${process.env.QUICNET_SHOTS}/network-${viewport.width}.png`});
    await dialog.getByRole('button', {name: 'Comprobar otra vez'}).click();
    await page.waitForFunction(() => document.querySelectorAll('#networkProblems li').length === 1);
    await dialog.getByRole('button', {name: 'Comprobar otra vez'}).click();
    await dialog.getByText('Ya no se detecta ningún bloqueo en tu red.').waitFor();
    await dialog.getByRole('button', {name: 'Cerrar'}).click();
    assert.equal(await alert.isVisible(), false, 'The notice disappears once the network works');
    assert.equal(await page.evaluate(() => checks), 2);
    assert.deepEqual(errors, []);
    await page.close();
  }
  console.log('Network problems: PASS');
} finally { await closeBrowserFixture(browser, server); }

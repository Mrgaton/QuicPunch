// Verificación en dos pasos: la clave cabe ordenada en cualquier pantalla y se puede usar una propia.
import assert from 'node:assert/strict';
import { closeBrowserFixture, launchBrowser, startPreviewServer } from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer(['--admins']);
const shots = process.env.QUICNET_SHOTS;
let browser;
try {
  browser = await launchBrowser();
  const url = await server.ready;
  for (const [name, options] of [['phone', { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true }],
    ['small', { viewport: { width: 320, height: 568 }, isMobile: true, hasTouch: true }], ['desktop', { viewport: { width: 1280, height: 800 } }]]) {
    const page = await browser.newPage(options), errors = [], posts = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('request', request => { if (request.url().includes('/api/admin-2fa/')) posts.push([request.url().split('/').at(-1), request.postDataJSON()]); });
    const shot = step => shots && page.screenshot({ path: `${shots}/2fa-${name}-${step}.png` });
    await page.goto(url);
    await page.waitForFunction(() => globalThis.QP?.adminGuard && QP.state.status?.savedPeers?.length);
    await page.evaluate(() => { void QP.adminGuard.grant(QP.state.status.savedPeers[0]); });
    const dialog = page.locator('.admin-guard-dialog');
    await shot('choice');
    await dialog.getByRole('button', { name: 'Configurar y conceder' }).click();

    const secret = dialog.locator('.admin-secret'), qr = dialog.locator('.admin-qr');
    const rows = () => secret.locator('span').evaluateAll(groups => Object.values(Object.groupBy(groups, group => Math.round(group.getBoundingClientRect().top))).map(row => row.length));
    await secret.waitFor();
    assert.deepEqual(await rows(), [4, 4], 'The key must fill whole lines');
    const fits = () => dialog.evaluate(el => el.scrollWidth <= el.clientWidth && [...el.querySelectorAll('button,input,code')].every(item => {
      const box = item.getBoundingClientRect(); return !box.width || box.left >= 0 && box.right <= innerWidth; }));
    assert.equal(await fits(), true, 'Nothing may overflow');
    await shot('key');

    const generated = await qr.innerHTML();
    await dialog.getByRole('button', { name: 'Usar otra clave' }).click();
    const own = dialog.getByLabel('Tu clave');
    assert.equal(await own.evaluate(input => document.activeElement === input), true);
    await own.fill('corta');
    await own.press('Enter');
    await dialog.getByText('La clave es demasiado corta', { exact: false }).waitFor();
    assert.equal(await fits(), true, 'The editor may not overflow');
    await shot('edit');
    await own.press('Escape');
    await secret.waitFor();
    assert.equal(await dialog.isVisible(), true, 'Escape only leaves the editor');

    await dialog.getByRole('button', { name: 'Usar otra clave' }).click();
    await own.fill('gezd gnbv gy3t qojq');
    await dialog.getByRole('button', { name: 'Usar esta clave' }).click();
    await page.waitForFunction(() => document.querySelector('.admin-secret')?.textContent === 'GEZDGNBVGY3TQOJQ');
    assert.notEqual(await qr.innerHTML(), generated, 'The QR code must carry the new key');
    assert.deepEqual(posts.at(-1)[1].replaces, 'JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP', 'The pending key proves who may replace it');
    await shot('own');

    await dialog.getByRole('button', { name: '8 horas' }).click();
    await dialog.getByLabel('Código de 6 cifras que muestra la app').fill('123456');
    await dialog.getByRole('button', { name: 'Activar' }).click();
    await dialog.locator('.admin-recovery').waitFor();
    assert.equal(posts.at(-1)[0], 'confirm');
    assert.equal(posts.at(-1)[1].minutes, 480);
    assert.equal(await fits(), true, 'The recovery codes may not overflow');
    await shot('recovery');
    assert.deepEqual(errors, []);
    await page.close();
  }
  console.log('PASS administrator verification: tidy key, own key, errors, duration and recovery codes on phone and desktop');
} finally {
  await closeBrowserFixture(browser, server);
}

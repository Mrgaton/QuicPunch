// Estado y servicios del equipo de un contacto: pide el código, enseña lo que ocurre y solo ofrece lo que ese equipo admite.
import assert from 'node:assert/strict';
import { closeBrowserFixture, launchBrowser, startPreviewServer } from '../Fixtures/BrowserFixture.mjs';

const shots = process.env.QUICNET_SHOTS;
let browser;
const servers = [];
try {
  browser = await launchBrowser();
  await Promise.all([['phone', { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true }], ['small', { viewport: { width: 320, height: 568 }, isMobile: true, hasTouch: true }],
    ['desktop', { viewport: { width: 1280, height: 800 } }]].map(async ([name, options]) => {
    const server = startPreviewServer(['--admins']);
    servers.push(server);
    const url = await server.ready;
    const page = await browser.newPage(options), errors = [], posts = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('request', request => { if (request.url().endsWith('/api/system-admin')) posts.push(request.postDataJSON()); });
    const shot = step => shots && page.screenshot({ path: `${shots}/system-${name}-${step}.png` });
    await page.goto(url);
    await page.waitForFunction(() => globalThis.QP?.systemAdmin && QP.contactActions && QP.state.status?.savedPeers?.length);
    const offered = await page.evaluate(() => QP.state.status.peers.map(peer => [peer.isTrusted && peer.isQuicConnected && !peer.connectionPaused,
      QP.contactActions(peer).some(item => item?.label === 'Estado y servicios del equipo')]));
    assert.ok(offered.some(([ready]) => ready) && offered.every(([ready, shown]) => !shown || ready), 'Only a trusted, connected contact can be administered');
    await page.evaluate(() => { void QP.systemAdmin.open(QP.state.status.peers[0]); });
    const code = page.getByRole('dialog', { name: /^Código para/ });
    await code.getByLabel('Código de 6 cifras').fill('123456');
    await code.getByRole('button', { name: 'Desbloquear' }).click();

    const dialog = page.locator('dialog.system-admin');
    await dialog.getByText('servidor · Ubuntu 26.04 LTS · encendido hace 12 días').waitFor();
    assert.equal(await dialog.getByRole('meter', { name: 'Disco /', exact: true }).getAttribute('aria-valuenow'), '94');
    const service = text => dialog.locator('.system-service').filter({ has: page.locator('strong', { hasText: new RegExp(`^${text}$`) }) });
    await service('nginx').waitFor();
    assert.match(await dialog.locator('.system-service').first().innerText(), /respaldo[\s\S]*Con fallo/, 'What fails goes first');
    assert.equal(await service('bluetooth').count(), 0, 'Stopped services stay out of the way');
    const fits = () => dialog.evaluate(el => el.scrollWidth <= el.clientWidth && [...el.querySelectorAll('button,input,pre')].every(item => {
      const box = item.getBoundingClientRect(); return !box.width || box.left >= 0 && box.right <= innerWidth; }));
    assert.equal(await fits(), true, 'Nothing may overflow');
    await shot('status');

    await service('ssh').getByRole('button', { name: /^ssh/ }).click();
    await service('ssh').getByText('línea 30 del registro', { exact: false }).waitFor();
    assert.equal(await service('ssh').locator('.system-service-actions').count(), 0, 'No change is offered outside the list of that computer');
    await service('nginx').getByRole('button', { name: /^nginx/ }).click();
    await service('nginx').getByText('línea 30 del registro', { exact: false }).waitFor();
    assert.equal(await service('ssh').locator('.system-log').isVisible(), false, 'One service at a time');
    assert.equal(await fits(), true, 'The log may not overflow');
    await shot('service');
    await service('nginx').getByRole('button', { name: 'Reiniciar' }).click();
    await page.waitForFunction(() => document.activeElement?.dataset?.service === 'nginx.service' || document.querySelector('.system-log'));
    assert.deepEqual(posts.find(post => post.operation === 'service.restart'), { peerId: posts[0].peerId, operation: 'service.restart', target: 'nginx.service' }, 'Restarting asks for that service');

    await service('nginx').getByRole('button', { name: 'Parar' }).click();
    const sure = page.getByRole('dialog', { name: '¿Parar nginx?' });
    await sure.getByRole('button', { name: 'Cancelar' }).click();
    assert.equal(posts.some(post => post.operation === 'service.stop'), false, 'Stopping needs a confirmation');
    await service('nginx').getByRole('button', { name: 'Parar' }).click();
    await sure.getByRole('button', { name: 'Parar' }).click();
    await service('nginx').getByText('Parado').waitFor();
    await service('nginx').getByRole('button', { name: 'Iniciar' }).waitFor();

    await dialog.getByLabel('Buscar un servicio').fill('blue');
    await service('bluetooth').waitFor();
    await dialog.getByLabel('Buscar un servicio').fill('zzz');
    await dialog.getByText('Ningún servicio coincide.').waitFor();
    assert.equal(await dialog.getByRole('button', { name: 'Apagar equipo' }).count(), 0, 'What that computer does not admit is not offered');
    await dialog.getByRole('button', { name: 'Reiniciar equipo' }).click();
    await page.getByRole('dialog', { name: /^¿Reiniciar el equipo/ }).getByRole('button', { name: 'Reiniciar' }).click();
    await dialog.getByText('Volverá a conectarse solo.', { exact: false }).waitFor();
    await dialog.getByRole('button', { name: 'Cerrar' }).click();
    await dialog.waitFor({ state: 'detached' });

    await page.evaluate(() => { void QP.systemAdmin.open({ ...QP.state.status.peers[0], id: '00000000-0000-0000-0000-0000000000ff', name: 'Otro' }); });
    await dialog.getByText('Otro no te ha dado permiso', { exact: false }).waitFor();
    assert.equal(await dialog.locator('.system-service').count(), 0);
    await shot('denied');
    assert.deepEqual(errors, []);
    await page.close();
  }));
  console.log('PASS system administration: code, status, services, log, confirmations and permissions on phone and desktop');
} finally {
  await Promise.all(servers.slice(1).map(server => closeBrowserFixture(null, server)));
  await closeBrowserFixture(browser, servers[0]);
}

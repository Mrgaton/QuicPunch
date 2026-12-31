// Permisos: perfiles, excepciones de un contacto, riesgos explicados antes de conceder, código para dejar de pedirlo y
// respuestas que se recuerdan.
import assert from 'node:assert/strict';
import { closeBrowserFixture, launchBrowser, startPreviewServer } from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer(['--admins', '--requests']);
let browser;
try {
  browser = await launchBrowser();
  const url = await server.ready;
  const page = await browser.newPage({ viewport: { width: 1280, height: 900 } }), errors = [], posts = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('request', request => {
    const path = new URL(request.url()).pathname;
    if (request.method() !== 'POST' || !/^\/api\/(permissions|respond-petition)/.test(path)) return;
    const body = request.postDataJSON();
    if (path !== '/api/permissions/contact' || body.action) posts.push(body);
  });
  const row = (scope, name) => scope.locator('.permission-row').filter({ has: page.locator('strong', { hasText: new RegExp(`^${name}$`) }) });
  const chosen = (scope, name) => row(scope, name).locator('[aria-pressed=true]');
  const option = (scope, name, label) => row(scope, name).getByRole('button', { name: label, exact: true });
  const expectEffect = async (scope, name, label) => { await row(scope, name).locator('[aria-pressed=true]', { hasText: label }).waitFor(); };

  // --- Perfiles ---
  await page.goto(url + 'settings.html?section=permissions');
  const panel = page.locator('#settings-permissions'), confirm = page.getByRole('dialog', { name: /^Permitir «/ });
  await row(panel, 'Mensajes').waitFor();
  assert.deepEqual(await row(panel, 'Mensajes').getByRole('group').getByRole('button').allTextContents(), ['Denegar', 'Permitir']);
  assert.equal(await chosen(panel, 'Pruebas de velocidad').textContent(), 'Preguntar');
  assert.equal(await chosen(panel, 'Explorar todos los archivos').textContent(), 'Denegar');

  await option(panel, 'Pruebas de velocidad', 'Permitir').click();
  await expectEffect(panel, 'Pruebas de velocidad', 'Permitir');
  assert.equal(await confirm.count(), 0, 'A harmless permission needs no warning');
  await option(panel, 'Controlar ratón y teclado', 'Permitir').click();
  await confirm.getByText('ejecutar comandos', { exact: false }).waitFor();
  assert.ok(await confirm.getByRole('button', { name: 'Usar código' }).evaluate(button => button === document.activeElement), 'The safer choice is offered first');
  await page.keyboard.press('Escape');
  await confirm.waitFor({ state: 'hidden' });
  assert.equal(await chosen(panel, 'Controlar ratón y teclado').textContent(), 'Preguntar', 'Leaving the warning must change nothing');
  assert.equal(posts.length, 1);

  assert.deepEqual(await panel.locator('.permission-profile strong').allTextContents(), ['Contacto', 'Administrador'], 'Only the two levels come built in');
  await panel.getByRole('button', { name: 'Nuevo perfil' }).click();
  assert.equal(await page.getByLabel('Partir de').inputValue(), 'default');
  await page.getByLabel('Nombre del perfil').fill('Servidores');
  await page.getByRole('button', { name: 'Crear perfil' }).click();
  await panel.locator('.permission-profile[aria-pressed=true]', { hasText: 'Servidores' }).waitFor();
  await option(panel, 'Pruebas de velocidad', 'Denegar').click();
  await expectEffect(panel, 'Pruebas de velocidad', 'Denegar');
  await row(panel, 'Pruebas de velocidad').getByRole('button', { name: /^Usar el de «Contacto»/ }).click();
  await expectEffect(panel, 'Pruebas de velocidad', 'Permitir');
  await panel.getByRole('button', { name: 'Eliminar', exact: true }).click();
  await page.getByRole('button', { name: 'Eliminar perfil' }).click();
  await panel.locator('.permission-profile[aria-pressed=true]', { hasText: 'Contacto' }).waitFor();
  // Un perfil copiado de Administrador conserva lo que ese perfil da en este momento.
  await panel.getByRole('button', { name: 'Nuevo perfil' }).click();
  await page.getByLabel('Nombre del perfil').fill('Familia');
  await page.getByLabel('Partir de').selectOption({ label: 'Administrador' });
  await page.getByText('Copia lo que permite ahora «Administrador»', { exact: false }).waitFor();
  await page.getByRole('button', { name: 'Crear perfil' }).click();
  await panel.locator('.permission-profile[aria-pressed=true]', { hasText: 'Familia' }).waitFor();
  assert.deepEqual(posts.at(-1), { action: 'add', name: 'Familia', copyFrom: 'administrator' });
  await expectEffect(panel, 'Controlar ratón y teclado', 'Con código');
  await panel.getByRole('button', { name: 'Eliminar', exact: true }).click();
  await page.getByRole('button', { name: 'Eliminar perfil' }).click();
  await panel.locator('.permission-profile[aria-pressed=true]', { hasText: 'Contacto' }).waitFor();
  await panel.getByRole('switch').check();
  await page.waitForFunction(() => fetch('/api/permissions').then(reply => reply.json()).then(data => data.unattended));

  // --- Un contacto: la red sola, el control nunca ---
  await page.goto(url + 'settings.html?section=contacts');
  const list = page.locator('#savedPeersBody'), sheet = page.getByRole('dialog', { name: 'Permisos de Mi ordenador' });
  await list.getByRole('button', { name: 'Permisos de Mi ordenador' }).click();
  await row(sheet, 'Redes privadas').waitFor();
  posts.length = 0;
  await sheet.getByLabel('Perfil').selectOption({ label: 'Contacto' });
  await expectEffect(sheet, 'Redes privadas', 'Preguntar');
  await row(sheet, 'Redes privadas').getByText('este equipo no admite preguntas', { exact: false }).waitFor();
  await option(sheet, 'Redes privadas', 'Permitir').click();
  await confirm.getByRole('button', { name: '8 horas' }).click();
  await confirm.getByRole('button', { name: 'Permitir', exact: true }).click();
  await row(sheet, 'Redes privadas').getByText('Solo hasta', { exact: false }).waitFor();
  await option(sheet, 'Controlar ratón y teclado', 'Denegar').click();
  await expectEffect(sheet, 'Controlar ratón y teclado', 'Denegar');
  assert.deepEqual(posts.slice(1).map(({ capability, effect, minutes }) => [capability, effect, minutes]), [['vpn', 'allow', 480], ['input', 'deny', null]]);
  await sheet.getByRole('button', { name: 'Quitar las excepciones' }).click();
  await expectEffect(sheet, 'Controlar ratón y teclado', 'Preguntar');

  // --- Dejar de pedir un código que ahora hace falta ---
  await sheet.getByLabel('Perfil').selectOption({ label: 'Administrador' });
  await expectEffect(sheet, 'Controlar ratón y teclado', 'Con código');
  await option(sheet, 'Controlar ratón y teclado', 'Permitir').click();
  await confirm.getByRole('button', { name: 'Permitir', exact: true }).click();
  const ask = page.getByRole('dialog', { name: 'Confirma con un código' });
  await ask.getByLabel('Código de la app', { exact: false }).fill('000000');
  await ask.getByRole('button', { name: 'Aplicar el cambio' }).click();
  await ask.getByText('El código no es correcto', { exact: false }).waitFor();
  await page.keyboard.press('Escape');
  await expectEffect(sheet, 'Controlar ratón y teclado', 'Con código');
  await option(sheet, 'Controlar ratón y teclado', 'Permitir').click();
  await confirm.getByRole('button', { name: 'Permitir', exact: true }).click();
  await ask.getByLabel('Código de la app', { exact: false }).fill('123456');
  await ask.getByRole('button', { name: 'Aplicar el cambio' }).click();
  await expectEffect(sheet, 'Controlar ratón y teclado', 'Permitir');
  await sheet.getByRole('button', { name: 'Cerrar', exact: true }).click();
  await list.getByText('Administrador · 1 excepción', { exact: true }).waitFor();

  // --- Solicitudes ---
  await page.goto(url);
  posts.length = 0;
  const request = page.locator('.petition-row', { hasText: '10.77.0.3' });
  await request.getByText('Redes privadas').waitFor();
  const remember = request.getByLabel('Responder así');
  await remember.selectOption('always');
  await request.getByText('sin que lo confirmes', { exact: false }).waitFor();
  await page.evaluate(() => QP.emit('status_updated', structuredClone(QP.state.status)));
  assert.equal(await remember.inputValue(), 'always', 'A status update must not undo the choice');
  await request.getByRole('button', { name: 'Rechazar' }).click();
  await page.waitForTimeout(50);
  assert.deepEqual(posts, [{ requestId: 'req-vpn', accept: false, remember: 'always' }]);

  // --- Pantallas estrechas ---
  for (const viewport of [{ width: 390, height: 844 }, { width: 320, height: 568 }]) {
    await page.setViewportSize(viewport);
    await page.goto(url + 'settings.html?section=permissions');
    await row(panel, 'Mensajes').waitFor();
    const fits = scope => scope.evaluate(root => [...root.querySelectorAll('button, select, p, strong')].every(node => {
      const box = node.getBoundingClientRect(); return !box.width || box.left >= 0 && box.right <= innerWidth + .5 && node.scrollWidth <= node.clientWidth + 1; }));
    assert.equal(await fits(panel), true, `The settings overflow at ${viewport.width}`);
    await page.evaluate(() => { void QP.permissions.open(QP.state.status.savedPeers[1].certHash); });
    await row(sheet, 'Mensajes').waitFor();
    assert.equal(await fits(sheet), true, `The contact sheet overflows at ${viewport.width}`);
  }
  assert.deepEqual(errors, []);
  console.log('PASS permissions: profiles, exceptions, time limits, risk warnings, two-step guard, remembered answers and narrow screens');
} finally {
  await closeBrowserFixture(browser, server);
}

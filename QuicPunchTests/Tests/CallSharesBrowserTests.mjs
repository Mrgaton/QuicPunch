// The Compartir panel of a call, on the preview server: each kind in both directions, reasons, one person or everybody,
// requests inside the room and the phone layout. No microphone, screen or peer connection is opened.
import assert from 'node:assert/strict';
import {mkdirSync} from 'node:fs';
import {fileURLToPath} from 'node:url';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer(['--call=3', '--requests']), single = startPreviewServer(['--call=1', '--receiving']);
const shots = fileURLToPath(new URL('../../.artifacts/call-shares/', import.meta.url));
mkdirSync(shots, {recursive: true});
let browser;
try {
  const [url, singleUrl] = await Promise.all([server.ready, single.ready]);
  browser = await launchBrowser();
  const errors = [];
  const open = async (base, options = {}) => {
    const page = await browser.newPage({viewport: {width: 1280, height: 860}, ...options});
    page.on('pageerror', error => errors.push(error.message));
    await page.goto(base + 'call.html');
    await page.locator('#voicePanelShareBtn:enabled').waitFor();
    return page;
  };
  const cell = (page, kind, direction) => page.locator(`.call-share-row[data-kind=${kind}] .call-share-cell[data-direction=${direction}]`);
  const says = async (page, kind, direction, button, note) => {
    const target = cell(page, kind, direction);
    await target.locator('button', {hasText: new RegExp(`^${button}$`)}).waitFor();
    if (note) assert.match(await target.locator('small').textContent(), note);
  };

  // With everybody: what is sent, and who can take it.
  const page = await open(url);
  await page.locator('#voicePanelShareBtn').click();
  const panel = page.locator('#callSharePanel');
  await panel.waitFor();
  assert.deepEqual(await panel.locator('.call-share-name').allTextContents(), ['Micrófono', 'Sonido del equipo', 'Cámara', 'Pantalla', 'Portapapeles', 'Ratón y teclado']);
  const names = await page.locator('#callShareTarget option').allTextContents();
  assert.equal(names.length, 4); assert.equal(names[0], 'Todos');
  assert.equal(await cell(page, 'audio', 'in').isVisible(), false, 'Receiving needs one person.');
  assert.equal(await page.locator('.call-share-pick').isVisible(), true);
  await cell(page, 'audio', 'out').locator('button').click();
  await says(page, 'audio', 'out', 'Dejar de enviar', /^Lo oyen .+ y /);
  assert.match(await page.locator('#callShareSummary').textContent(), /micrófono y sonido del equipo/);
  assert.match(await page.locator('#voicePanelShareBtn').getAttribute('title'), /sonido del equipo/);
  await page.screenshot({path: shots + 'everybody.png'});
  await cell(page, 'audio', 'out').locator('button').click();
  await says(page, 'audio', 'out', 'Enviar');

  await says(page, 'clipboard', 'out', 'Enviar', /^Elige a una persona/);

  // One person at a time: ask, wait, hear with its own volume, stop.
  await page.locator('#callShareTarget').selectOption({index: 1});
  await cell(page, 'audio', 'in').locator('button').click();
  await says(page, 'audio', 'in', 'Cancelar', /^Esperando/);
  await says(page, 'audio', 'in', 'Dejar de oír', /oyendo/);
  const volume = cell(page, 'audio', 'in').locator('input');
  const sent = page.waitForRequest(request => request.url().endsWith('/api/voice/shares') && request.postDataJSON()?.action === 'volume');
  await volume.fill('40');
  assert.equal((await sent).postDataJSON().volume, .4);
  await page.screenshot({path: shots + 'person.png'});
  await cell(page, 'audio', 'in').locator('button').click();
  await says(page, 'audio', 'in', 'Pedir');
  assert.equal(await volume.isVisible(), false);
  // The clipboard in each direction by itself, and what was already copied only by hand.
  await cell(page, 'clipboard', 'in').locator('button').click();
  await says(page, 'clipboard', 'in', 'Cancelar', /^Esperando/);
  await says(page, 'clipboard', 'in', 'Dejar de recibir', /pegar aquí lo que copie/);
  await says(page, 'clipboard', 'out', 'Enviar', /desde ahora/);
  const byHand = cell(page, 'clipboard', 'out').locator('.call-share-extra');
  assert.equal(await byHand.isVisible(), false);
  await cell(page, 'clipboard', 'out').locator('button:visible').click();
  await says(page, 'clipboard', 'out', 'Dejar de enviar', /Recibe el texto que copies/);
  const copied = page.waitForRequest(item => item.url().endsWith('/api/voice/shares') && item.postDataJSON()?.action === 'send');
  await byHand.click();
  assert.deepEqual((await copied).postDataJSON(), {kind: 'clipboard', peerId: await page.locator('#callShareTarget').inputValue(), direction: 'out', action: 'send'});
  assert.match(await page.locator('#callShareSummary').textContent(), /portapapeles/);
  assert.match(await page.locator('#voiceDockHint').textContent(), /recibe lo que copias/);
  await page.screenshot({path: shots + 'clipboard.png'});
  await cell(page, 'clipboard', 'out').getByRole('button', {name: /^Dejar de enviar/}).click();
  await says(page, 'clipboard', 'out', 'Enviar');
  // What cannot be done stays in its place and says why.
  await page.locator('#callShareTarget').selectOption({index: 2});
  assert.equal(await cell(page, 'audio', 'in').locator('button').getAttribute('aria-disabled'), 'true');
  await says(page, 'audio', 'in', 'Pedir', /junto con la pantalla/);
  await cell(page, 'clipboard', 'in').locator('button').click();
  await says(page, 'clipboard', 'in', 'Dejar de recibir', /lo que envíe con su botón/);
  await page.locator('#callShareTarget').selectOption({index: 3});
  await says(page, 'audio', 'out', 'Enviar', /actualizar QuicNet/);
  await says(page, 'clipboard', 'in', 'Pedir', /actualizar QuicNet/);
  await cell(page, 'mic', 'out').locator('button').click();
  await says(page, 'mic', 'out', 'Enviar', /No te oye/);
  await page.keyboard.press('Escape');
  assert.equal(await panel.isVisible(), false);
  assert.equal(await page.evaluate(() => document.activeElement.id), 'voicePanelShareBtn');

  // The menu of a person opens it with that person.
  const participant = page.locator('.voice-participant:not(.voice-self-tile)').nth(1);
  await participant.locator('summary').click();
  await participant.getByRole('button', {name: 'Compartir o pedir'}).click();
  assert.equal(await page.locator('#callShareTarget').evaluate(select => select.selectedIndex), 2);
  // Something that opens a window of its own closes the panel.
  await page.locator('#voicePanelScreenBtn').click();
  await page.locator('#screenNativeCaptureModal').waitFor({state: 'visible'});
  assert.equal(await panel.isVisible(), false);
  await page.keyboard.press('Escape');

  // A request is answered without leaving the room.
  assert.equal(await page.locator('#voiceShareRequests .petition-row').count(), 2);
  assert.match(await page.locator('#voiceShareRequests [data-request=req-clip]').textContent(), /Sustituye lo que tengas copiado/);
  const request = page.locator('#voiceShareRequests [data-request=req-sound]');
  assert.match(await request.textContent(), /Tu micrófono no cambia/);
  await page.screenshot({path: shots + 'request.png'});
  const answer = page.waitForRequest(item => item.url().endsWith('/api/respond-petition'));
  await request.locator('select').selectOption('hour');
  await request.getByRole('button', {name: 'Permitir'}).click();
  assert.deepEqual((await answer).postDataJSON(), {requestId: 'req-sound', accept: true, remember: 'hour'});
  assert.equal(await page.evaluate(() => QP.currentPage), 'voice');

  // Phone, one person, already watching its screen.
  const phone = await open(singleUrl, {viewport: {width: 390, height: 844}, hasTouch: true, isMobile: true});
  await phone.locator('.screen-tile').first().waitFor();
  await phone.locator('#voicePanelShareBtn').click();
  assert.equal(await phone.locator('#callShareTarget').isVisible(), false);
  assert.equal(await cell(phone, 'screen', 'in').isVisible(), false);
  await phone.screenshot({path: shots + 'phone-out.png'});
  await phone.locator('#callShareInTab').click();
  await says(phone, 'screen', 'in', 'Dejar de ver');
  assert.equal(await cell(phone, 'screen', 'out').isVisible(), false);
  await phone.screenshot({path: shots + 'phone-in.png'});
  for (const view of [phone, page]) {
    const overflow = await view.evaluate(() => document.documentElement.scrollWidth - innerWidth);
    assert.ok(overflow <= 0, 'The panel makes the page scroll sideways.');
  }
  const small = await phone.locator('#callSharePanel button').evaluateAll(buttons => buttons.filter(button => button.checkVisibility() && button.getBoundingClientRect().height < 40).map(button => button.textContent));
  assert.deepEqual(small, []);
  assert.deepEqual(errors, []);
  console.log('PASS Compartir panel: kinds, directions, reasons, one person or everybody, requests in the room and phone layout.');
} finally {
  await closeBrowserFixture(browser, server);
  single.kill();
}

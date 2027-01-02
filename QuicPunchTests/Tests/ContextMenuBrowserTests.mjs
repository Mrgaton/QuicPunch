import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
// Right click, long press and keyboard menus on every screen, with fixture contacts.

import assert from 'node:assert/strict';
const chat = startPreviewServer(['--chat', '--interactive']), call = startPreviewServer(['--call=3', '--receiving']);
let browser;
try {
  const [url, callUrl] = await Promise.all([chat.ready, call.ready]);
  browser = await launchBrowser();
  const context = await browser.newContext({viewport:{width:1280, height:800}});
  const page = await context.newPage(), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  const menu = page.locator('.context-menu'), item = name => menu.locator('[role^=menuitem]').filter({has:page.locator('.context-menu-label', {hasText:new RegExp('^' + name)})}).first();
  const labels = () => menu.locator('.context-menu-label').evaluateAll(nodes => nodes.map(node => node.firstChild.textContent));
  const right = async (target, ...expected) => {
    await page.mouse.move(700, 2); // Away from the navigation, which opens under the pointer.
    await target.click({button:'right', position:{x:12, y:8}});
    await menu.waitFor();
    const found = await labels();
    for (const label of expected) assert.ok(found.includes(label), `«${label}» is missing from ${JSON.stringify(found)}`);
    const box = await menu.locator('.context-menu-panel').first().boundingBox();
    assert.ok(box.x >= 0 && box.y >= 0 && box.x + box.width <= 1280 && box.y + box.height <= 800, 'The menu must fit in the window');
    // The browser's own menu must never appear on top.
    assert.equal(await target.evaluate(node => node.dispatchEvent(new MouseEvent('contextmenu', {bubbles:true, cancelable:true, button:2}))), false);
    await menu.waitFor();
  };
  const dismiss = async () => { await page.keyboard.press('Escape'); await menu.waitFor({state:'detached'}); };

  // Home
  await page.goto(url); await page.locator('.contact-card').first().waitFor();
  await right(page.locator('.contact-card').first(), 'Enviar mensaje', 'Llamar', 'Desconectar', 'Copiar identificador', 'Eliminar contacto'); await dismiss();
  await right(page.locator('#homeContactDetail'), 'Enviar mensaje', 'Diagnosticar conexión'); await dismiss();
  await right(page.locator('.contact-page-head'), 'Añadir un contacto', 'Ordenar por', 'Modo de conexión');
  await item('Ordenar por').click(); await item('Nombre').click();
  assert.equal(await page.locator('#contactSort').inputValue(), 'name', 'A choice in a submenu must reach the control');
  await right(page.locator('.nav-link[data-page=settings]'), 'Abrir Ajustes', 'Privacidad'); await dismiss();
  await right(page.locator('#selfPresenceArea'), 'Disponible', 'No molestar', 'Editar mi perfil'); await dismiss();
  await right(page.locator('.contact-card').first());
  await item('Enviar mensaje').click();
  await page.waitForFunction(() => QP.currentPage === 'chat' && selectedPeerId && !document.getElementById('messageInput').disabled);

  // Messages
  await page.evaluate(() => { QP.copy = async text => { window.copied = text; return true; }; });
  const message = page.locator('.message-row:has(strong)').first();
  await right(message.locator('.message-text'), 'Responder', 'Copiar texto', 'Fijar mensaje', 'Eliminar de este dispositivo');
  await item('Copiar texto').click();
  assert.match(await page.evaluate(() => window.copied), /no llueve/);
  await right(page.locator('.dm-peer').last(), 'Abrir conversación', 'Contacto', 'Cambiar nombre local', 'Cerrar conversación', 'Borrar historial…');
  await item('Contacto').click(); await item('Copiar identificador').waitFor();
  await page.keyboard.press('Escape'); assert.equal(await menu.count(), 1, 'Escape first closes the submenu'); await dismiss();
  await right(page.locator('.conversation-head'), 'Buscar en la conversación', 'Borrado automático'); await dismiss();
  const input = page.locator('#messageInput');
  await input.fill('uno dos'); await input.evaluate(node => node.setSelectionRange(0, 3));
  await input.click({button:'right'}); await menu.waitFor();
  assert.deepEqual((await labels()).slice(0, 5), ['Cortar', 'Copiar', 'Pegar', 'Seleccionar todo', 'Vaciar campo']);
  await item('Vaciar campo').click(); assert.equal(await input.inputValue(), '');
  // Keyboard: the menu key opens it on the focused element, arrows and letters move, and focus returns.
  await page.locator('.dm-peer').first().focus(); await page.keyboard.press('Shift+F10'); await menu.waitFor();
  await page.keyboard.press('End');
  assert.match(await page.evaluate(() => document.activeElement.textContent), /Borrar historial/);
  await page.keyboard.press('Home'); await page.keyboard.press('c'); await page.keyboard.press('Escape');
  await menu.waitFor({state:'detached'});
  assert.equal(await page.evaluate(() => document.activeElement.classList.contains('dm-peer')), true, 'Focus returns to where the menu was opened');
  // Attachment menu
  await page.locator('#attachBtn').click();
  assert.deepEqual(await labels(), ['Fotos y vídeos', 'Audio', 'Archivo', 'Nota de voz']);
  const chooser = page.waitForEvent('filechooser'); await item('Fotos y vídeos').click();
  assert.equal(await (await chooser).element().getAttribute('accept'), 'image/*,video/*');

  // Settings
  await page.goto(url + 'settings.html?section=notifications'); await page.waitForFunction(() => !document.getElementById('appBehaviorFields').disabled);
  await right(page.locator('.set-row:has(#noticeTone)'), 'Uno por tipo de aviso', 'Siempre Rhea', 'Siempre Carme');
  await item('Siempre Rhea').click(); assert.equal(await page.locator('#noticeTone').inputValue(), 'bell');
  const preview = page.locator('.set-row:has(#noticePreview)'), was = await page.locator('#noticePreview').isChecked();
  await right(preview); await item(was ? 'Desactivar' : 'Activar').click();
  assert.equal(await page.locator('#noticePreview').isChecked(), !was);
  await right(page.locator('#view-settings h2:visible').first(), 'Ir a la sección'); await dismiss();
  await page.goto(url + 'speedtest.html'); await right(page.locator('#view-speedtest h1'), 'Iniciar prueba'); await dismiss();
  await page.goto(url + 'vpn.html'); await page.locator('.vpn-zone-card').first().waitFor();
  await right(page.locator('.vpn-zone-card').first(), 'Abrir zona', 'Copiar la subred'); await dismiss();
  await page.goto(url + 'virtual-disk.html'); await right(page.locator('#view-virtual-disk h1'), 'Actualizar'); await dismiss();

  // Calls
  // The native video is drawn above the page, so it must leave a hole with the size of each open menu.
  const layouts = new Map();
  await page.route('**/api/voice/native-video/layout', route => { const value = route.request().postDataJSON(); layouts.set(value.peerId, value); return route.fulfill({json:{success:true}}); });
  const uncovered = async (panel, name) => {
    let box, seen;
    for (let tries = 0; tries < 40; tries++) {
      box = await panel.boundingBox();
      seen = [...layouts.values()].filter(({visible, x, y, clipX, clipY, clipWidth, clipHeight}) => visible && box.x < x + clipX + clipWidth && box.x + box.width > x + clipX &&
        box.y < y + clipY + clipHeight && box.y + box.height > y + clipY);
      if (seen.length && seen.every(({overlays = []}) => overlays.some(hole => Math.abs(hole.x - box.x) < 1 && Math.abs(hole.y - box.y) < 1 &&
        Math.abs(hole.width - box.width) < 1 && Math.abs(hole.height - box.height) < 1))) return;
      await page.waitForTimeout(50);
    }
    assert.fail(`The native video covers ${name}: ${JSON.stringify({box, seen})}`);
  };
  await page.goto(callUrl + 'call.html'); await page.locator('.screen-tile').first().waitFor();
  await right(page.locator('.screen-tile').first(), 'Pantalla completa', 'Silenciar audio del vídeo', 'Ajustes de lo que recibo'); await dismiss();
  await page.locator('.screen-tile-body').first().click({button:'right'}); await menu.waitFor();
  await uncovered(menu.locator('.context-menu-panel'), 'the menu of a video'); await dismiss();
  for (let tries = 0; tries < 40 && [...layouts.values()].some(({overlays = []}) => overlays.some(hole => hole.width >= 208)); tries++) await page.waitForTimeout(50);
  assert.ok(![...layouts.values()].some(({overlays = []}) => overlays.some(hole => hole.width >= 208)), 'Closing the menu gives the video its place back');
  // Submenus open beside the first panel and need a hole of their own.
  await page.evaluate(() => { const tile = document.querySelector('.screen-tile-body').getBoundingClientRect();
    QuicMenu.open({x:tile.x + 20, y:tile.y + 60, items:[{label:'Más', items:[{label:'Uno'}, {label:'Dos'}]}]}); });
  await item('Más').click(); await item('Uno').waitFor();
  await uncovered(menu.locator('.context-menu-panel').first(), 'a menu'); await uncovered(menu.locator('.context-menu-panel').last(), 'its submenu');
  await page.keyboard.press('Escape'); await dismiss();
  await right(page.locator('.voice-self-tile'), 'Silenciar micrófono', 'Activar cámara', 'Finalizar todas las llamadas'); await dismiss();
  await page.locator('.voice-participant:not(.voice-self-tile):visible').first().click({button:'right'});
  await page.locator('.voice-person-menu[open] .voice-person-popover').waitFor();
  assert.equal(await menu.count(), 0, 'A person in the call opens their own menu, with volume');

  // A phone shows the same actions as a sheet at the bottom.
  const phone = await browser.newPage({viewport:{width:390, height:800}, isMobile:true, hasTouch:true});
  phone.on('pageerror', error => errors.push(error.message));
  await phone.goto(url + 'chat.html?peer=00000000-0000-0000-0000-000000000001');
  const text = phone.locator('.message-row .message-text').last(); await text.waitFor();
  await text.evaluate(node => { const box = node.getBoundingClientRect(); node.dispatchEvent(new PointerEvent('contextmenu', {bubbles:true, cancelable:true, pointerType:'touch', button:2, clientX:box.x + 5, clientY:box.y + 5})); });
  const sheet = await phone.locator('.context-menu.is-sheet .context-menu-panel').boundingBox();
  assert.ok(sheet.x === 0 && sheet.width === 390 && sheet.y + sheet.height >= 798, JSON.stringify(sheet));
  assert.ok((await phone.locator('.context-menu-item').evaluateAll(nodes => nodes.map(node => node.getBoundingClientRect().height))).every(height => height >= 44), 'Touch targets');
  assert.equal(await phone.evaluate(() => QP.dismissWorkflowDialog()), true, 'Android Back closes the menu first');
  assert.equal(await phone.locator('.context-menu').count(), 0);

  assert.deepEqual(errors, []);
  console.log('PASS context menus: home, navigation, messages, fields, keyboard, attachments, settings, speed test, private network, disk, calls and phone sheet');
} finally { await closeBrowserFixture(browser, chat); await closeBrowserFixture(null, call); }

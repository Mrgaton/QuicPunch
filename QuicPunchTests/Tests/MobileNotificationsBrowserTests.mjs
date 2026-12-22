import {launchBrowser, startPreviewServer, closeBrowserFixture, sampleCssColors, contrastRatio} from '../Fixtures/BrowserFixture.mjs';
import assert from 'node:assert/strict';

const server = startPreviewServer(['--interactive']);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:390,height:844},isMobile:true,hasTouch:true});
  await page.addInitScript(() => { window.__qp_is_android = true; });
  await page.goto(url + 'settings.html');
  await page.locator('#settings-profile').waitFor();
  for (const path of ['settings.html','chat.html','/']) {
    await page.evaluate(path => QP.navigate(path === '/' ? path : '/' + path), path);
    for (const viewport of [{width:390,height:844},{width:320,height:568},{width:640,height:360},{width:390,height:360}]) {
      await page.setViewportSize(viewport);
      const geometry = await page.evaluate(() => {
        document.querySelector('.toast-host').replaceChildren();
        const workspace = document.getElementById('spaContainer');
        const before = workspace.getBoundingClientRect().height;
        QP.toast('Revisa la conexión.', 'warn');
        const host = document.querySelector('.toast-host'), box = host.getBoundingClientRect();
        const close = host.querySelector('button').getBoundingClientRect();
        return {top:box.top,bottom:box.bottom,left:box.left,right:box.right,viewport:innerWidth,
          position:getComputedStyle(host).position,shift:workspace.getBoundingClientRect().height-before,
          closeVisible:document.elementFromPoint(close.x+close.width/2,close.y+close.height/2) === host.querySelector('button')};
      });
      assert.equal(geometry.position, 'fixed');
      assert.equal(geometry.top, 12, `Mobile notification must stay at the top on ${path}: ${JSON.stringify(geometry)}`);
      assert.ok(geometry.left >= 8 && geometry.right <= geometry.viewport - 8);
      assert.equal(geometry.shift, 0, 'Notifications must not resize the workspace');
      assert.equal(geometry.closeVisible, true, 'Dismiss control must be visible and clickable');
      await page.getByRole('button',{name:'Cerrar aviso',exact:true}).click();
      assert.equal(await page.locator('.toast').count(), 0);

      const overflow = await page.evaluate(() => {
        for(let i=0;i<5;i++) QP.toast('Aviso: ' + 'valor'.repeat(100), 'warn');
        const host=document.querySelector('.toast-host');
        return {count:host.children.length,width:host.clientWidth,scrollWidth:host.scrollWidth,
          height:host.getBoundingClientRect().height,limit:innerHeight*0.3,top:host.getBoundingClientRect().top};
      });
      assert.equal(overflow.count,3);
      assert.ok(overflow.scrollWidth <= overflow.width + 1, 'Long notices must wrap within the notification');
      assert.ok(overflow.height <= overflow.limit + 1);
      assert.equal(overflow.top,12);
      await page.evaluate(() => document.querySelector('.toast-host').replaceChildren());
    }
  }
  const peerId = '00000000-0000-0000-0000-000000000001';
  await page.waitForFunction(id => chatStatus?.peers.some(peer => peer.id === id), peerId);
  const receive = (start, end) => page.evaluate(({peerId, start, end}) => {
    for (let i = start; i < end; i++) {
      QP.emit('chat_msg', {peerId, msgId: 'badge-' + i, message: 'Mensaje nuevo',
        sender: 'Ana', isMe: false, timestampMs: Date.now()});
    }
  }, {peerId, start, end});
  const badge = page.locator('#chatUnreadNavCount');
  await receive(0, 1);
  assert.equal(await badge.textContent(), '1');
  const checkBadge = async () => {
    const geometry = await badge.evaluate(node => {
      const box = node.getBoundingClientRect(), link = node.closest('a');
      const icon = link.querySelector('.icon').getBoundingClientRect();
      const label = link.querySelector('.nav-label').getBoundingClientRect();
      const nav = link.closest('.nav-wrap').getBoundingClientRect();
      const tab = link.getBoundingClientRect();
      const overlapX = (Math.max(box.left, icon.left) + Math.min(box.right, icon.right)) / 2;
      const overlapY = (Math.max(box.top, icon.top) + Math.min(box.bottom, icon.bottom)) / 2;
      const style = getComputedStyle(node);
      return {aboveIcon:box.top < icon.top && box.bottom > icon.top && box.left < icon.right && box.right > icon.right,
        inBar:box.top >= nav.top && box.bottom <= label.top && box.left >= tab.left && box.right <= tab.right,
        height:box.height, fontSize:parseFloat(style.fontSize), colors:[style.color, style.backgroundColor],
        onTop:document.elementFromPoint(overlapX, overlapY) === node};
    });
    const samples = await sampleCssColors(page, geometry.colors);
    geometry.contrast = contrastRatio(...geometry.colors.map(color => samples[color].channels));
    assert.ok(geometry.aboveIcon && geometry.inBar && geometry.onTop, JSON.stringify(geometry));
    assert.ok(geometry.height >= 22 && geometry.fontSize >= 12, JSON.stringify(geometry));
    assert.ok(geometry.contrast >= 4.5, JSON.stringify(geometry));
  };
  await checkBadge();
  await page.getByRole('link',{name:'Mensajes, 1 mensaje sin leer',exact:true}).waitFor();
  await receive(1, 100);
  assert.equal(await badge.textContent(), '99+');
  await page.getByRole('link',{name:'Mensajes, 100 mensajes sin leer',exact:true}).waitFor();
  for (const viewport of [{width:320,height:568},{width:390,height:844},{width:667,height:375}]) {
    await page.setViewportSize(viewport);
    await checkBadge();
  }
  await page.getByRole('link',{name:'Mensajes, 100 mensajes sin leer',exact:true}).click();
  await page.locator(`#chatPeers [data-peer-id="${peerId}"]`).click();
  await badge.waitFor({state:'detached'});
  await page.locator('#chatMobileBackBtn').click();
  await page.getByRole('link',{name:'Mensajes',exact:true}).waitFor();

  await page.evaluate(() => {
    QP.toast('No se pudo guardar el contacto.', 'error');
    QP.emit('app_notice', {category:'system', title:'QuicNet', message:'Contacto por revisar'});
    const error = {id:'fixture-error', type:'error', message:'No se pudo abrir el instalador.', timestamp:new Date().toISOString()};
    QP.emit('notification', {Id:error.id, Type:error.type, Message:error.message, Timestamp:error.timestamp});
    const recovered = {...error, id:'fixture-recovered', message:'Se interrumpió la conexión anterior.'};
    QP.emit('status_updated', {...QP.state.status, notifications:[error, recovered]});
  });
  assert.equal(await page.locator('.toast.error').count(), 0);
  assert.match(await page.locator('.toast-host').textContent(), /Contacto por revisar/);
  await page.evaluate(() => QP.navigate('/'));
  const opener = page.getByRole('button',{name:'Notificaciones',exact:true});
  const history = page.getByRole('dialog',{name:'Historial de notificaciones'});
  const entries = history.locator('li');
  for (const viewport of [{width:320,height:568},{width:390,height:844},{width:667,height:375},{width:1440,height:900}]) {
    await page.setViewportSize(viewport);
    const header = await page.locator('.topbar').boundingBox();
    const button = await opener.boundingBox();
    assert.ok(button.x >= header.x && button.x + button.width <= header.x + header.width &&
      button.y >= header.y && button.y + button.height <= header.y + header.height);
    assert.ok(button.width >= 44 && button.height >= 44);
    await opener.click();
    const filter = history.getByRole('group',{name:'Filtrar notificaciones'});
    await filter.getByRole('button',{name:'Errores'}).click();
    assert.equal(await entries.count(), 3);
    assert.equal(await entries.filter({hasText:'No se pudo guardar el contacto.'}).count(), 1);
    assert.equal(await entries.filter({hasText:'No se pudo abrir el instalador.'}).count(), 1);
    assert.equal(await entries.filter({hasText:'Se interrumpió la conexión anterior.'}).count(), 1);
    await filter.getByRole('button',{name:'Avisos'}).click();
    assert.equal(await entries.filter({hasText:'Contacto por revisar'}).count(), 1);
    assert.equal(await entries.filter({hasText:'No se pudo'}).count(), 0);
    assert.ok(await history.evaluate(node => node.scrollWidth <= node.clientWidth + 1));
    await page.keyboard.press('Escape');
    assert.equal(await history.isVisible(), false);
    assert.equal(await opener.evaluate(node => node === document.activeElement), true);
  }
  await opener.click();
  await history.getByRole('button',{name:'Errores',exact:true}).click();
  await entries.filter({hasText:'No se pudo abrir el instalador.'}).getByRole('button',{name:'Eliminar notificación'}).click();
  await page.evaluate(() => QP.emit('status_updated', {...QP.state.status, notifications:[
    {id:'fixture-error', type:'error', message:'No se pudo abrir el instalador.'}
  ]}));
  assert.equal(await entries.count(), 2);
  await history.getByRole('button',{name:'Deshacer'}).click();
  assert.equal(await entries.count(), 3);
  await history.getByRole('button',{name:'Borrar errores'}).click();
  assert.equal(await entries.count(), 0);
  await history.getByRole('button',{name:'Todas',exact:true}).click();
  assert.equal(await entries.filter({hasText:'Contacto por revisar'}).count(), 1);
  await history.getByRole('button',{name:'Borrar todo'}).click();
  await history.getByText('No hay notificaciones.',{exact:true}).waitFor();
  await page.keyboard.press('Escape');
  await page.evaluate(() => QP.navigate('/settings.html'));
  assert.equal(await page.getByText('A TU MANERA',{exact:true}).count(), 0);
  console.log('PASS notifications: warning toasts, unread messages, silent errors and filterable history on phone and desktop');
} finally { await closeBrowserFixture(browser,server); }

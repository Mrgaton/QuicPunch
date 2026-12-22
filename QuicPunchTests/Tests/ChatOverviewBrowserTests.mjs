import assert from 'node:assert/strict';
import {mkdir} from 'node:fs/promises';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

// Overview actions, focus during status updates and long identities use fixture data only.
const server = startPreviewServer();
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:1920,height:1080}}), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  let frozen = false;
  await page.routeWebSocket('**/ws?*', socket => {
    const backend = socket.connectToServer();
    socket.onMessage(message => backend.send(message));
    backend.onMessage(message => {
      if (!frozen || typeof message !== 'string') { socket.send(message); return; }
      const packet = JSON.parse(message);
      if (packet.type === 'status_updated') return;
      if (packet.type === 'live_updates') {
        packet.events = packet.events.filter(event => event.type !== 'status_updated');
        if (packet.events.length) socket.send(JSON.stringify(packet));
        return;
      }
      socket.send(message);
    });
  });
  await page.goto(url + 'chat.html');
  await page.locator('.chat-idle').waitFor();
  await page.waitForFunction(() => QP.state.status && QP.isWsConnected);
  frozen = true;
  await page.evaluate(() => {
    const snapshot = structuredClone(QP.state.status);
    const names = ['Ana · Portátil', 'Mi ordenador', 'Lucía', 'Marcos · Estudio', 'Equipo de diseño', 'Sofía', 'Un contacto con un nombre especialmente largo para comprobar la lista'];
    snapshot.peers = names.map((name, index) => ({...snapshot.peers[index === 0 ? 0 : 1],
      id:`00000000-0000-0000-0000-${String(index + 1).padStart(12, '0')}`, name,
      certHash:btoa(String.fromCharCode(...new Uint8Array(32).fill(index + 1))), isTrusted:true}));
    snapshot.savedPeers = snapshot.peers;
    window.overviewSnapshot = snapshot;
    QP.state.status = snapshot; QP.emit('status_updated', snapshot);
    ['Te paso las fotos esta tarde.', 'Tú: Archivo: presentación.pdf', '¡Nos vemos mañana!', 'Tú: Nota de voz', 'Todo listo para la reunión.', 'Gracias por el archivo.'].forEach((message, index) => {
      QP.emit('chat_msg', {peerId:snapshot.peers[index].id, msgId:`overview-${index}`, message,
        sender:snapshot.peers[index].name, isMe:false, timestampMs:Date.now() - index * 86400000});
    });
  });
  assert.equal(await page.locator('#chatConversationCount').textContent(), '7');
  for (const selector of ['.conversation-head', '#chatHistoryHelp', '.direct-composer'])
    assert.equal(await page.locator(selector).isVisible(), false, `Inactive control visible: ${selector}`);
  const start = page.locator('#chatNewBtn');
  assert.equal(await page.getByRole('button',{name:'Nueva conversación',exact:true}).count(),1);
  await start.focus();
  assert.ok(await page.evaluate(() => {
    const peer=overviewSnapshot.peers[2];
    peer.isQuicConnected=false;
    peer.connectionState='connecting';
    QP.emit('status_updated',overviewSnapshot);
    const selector='#chatPeers [data-peer-id="'+peer.id+'"] .ci-avatar';
    const avatar=document.querySelector(selector);
    for(let i=0;i<30;i++)QP.emit('status_updated',overviewSnapshot);
    return avatar && avatar.isConnected && avatar===document.querySelector(selector);
  }),'Repeated status updates replaced the connecting avatar');
  assert.equal(await start.evaluate(node => node === document.activeElement), true, 'Status refresh loses welcome focus');
  await start.press('Enter');
  const picker = page.locator('#chatNewDialog');
  await picker.waitFor({state:'visible'});
  const pickerSearch = page.locator('#chatNewSearch');
  assert.ok(await pickerSearch.evaluate(input => input === document.activeElement));
  assert.equal(await page.locator('#chatNewCount').textContent(), '7 contactos');
  assert.equal(await picker.locator('.chat-new-peer-id:visible').count(), 0);
  const beforeFilter = await picker.boundingBox();
  await pickerSearch.fill('no existe');
  assert.equal(await page.locator('#chatNewCount').textContent(), '0 resultados');
  assert.equal(await page.locator('#chatNewEmpty').isVisible(), true);
  assert.deepEqual(await picker.boundingBox(), beforeFilter, 'The dialog should stay in place while searching');
  await page.getByRole('button',{name:'Limpiar búsqueda',exact:true}).click();
  assert.equal(await pickerSearch.inputValue(), '');
  assert.ok(await pickerSearch.evaluate(input => input === document.activeElement));
  await page.setViewportSize({width:320,height:568});
  const results = page.locator('#chatNewResults');
  const invitation = page.locator('#chatAddContactBtn');
  const footerPosition = await invitation.boundingBox();
  assert.ok(await results.evaluate(results => results.scrollHeight > results.clientHeight));
  await picker.locator('.chat-new-peer').last().focus();
  assert.ok(await results.evaluate(results => results.scrollTop > 0));
  assert.deepEqual(await invitation.boundingBox(), footerPosition);
  const bottom = await picker.boundingBox();
  assert.ok(bottom.x >= 0 && bottom.x + bottom.width <= 320 && bottom.y + bottom.height <= 568);
  await page.keyboard.press('Escape');
  await page.setViewportSize({width:1920,height:1080});
  await page.locator('#chatNewBtn').click();
  await page.locator('#chatAddContactBtn').click();
  await page.locator('#addContactDialog').waitFor({state:'visible'});
  await page.locator('#closeAddContact').click();
  await page.locator('#chatNewDialog[open]').waitFor();
  await page.keyboard.press('Escape');
  await page.locator('.chat-idle').waitFor();
  await mkdir('.artifacts', {recursive:true});
  await page.screenshot({path:'.artifacts/chat-overview-desktop.png', animations:'disabled'});

  for (const width of [1920,1280,920,390,320]) {
    await page.setViewportSize({width,height:844});
    const search = await page.locator('#chatPeerSearch').boundingBox();
    const compose = await start.boundingBox();
    assert.ok(compose.x >= search.x + search.width &&
      compose.y === search.y && compose.height === search.height, 'New conversation should align beside search at '+width);
    await page.locator('#chatPeerSearch').fill('especialmente');
    assert.equal(await page.locator('#chatPeers .dm-peer').count(), 1);
    assert.equal(await page.locator('#chatConversationCount').textContent(), '1');
    assert.ok(await page.locator('#chatPeers .ci-name').evaluate(node => node.getBoundingClientRect().width > 100), 'Long name squeezed');
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `Overflow at ${width}px`);
    await page.locator('#chatPeerSearch').fill('sin coincidencias');
    assert.match(await page.locator('#chatPeers').textContent(), /No hay conversaciones/);
    await page.locator('#chatPeerSearch').fill('');
  }
  await page.setViewportSize({width:390,height:844});
  await page.screenshot({path:'.artifacts/chat-overview-mobile.png', animations:'disabled'});
  frozen = false; // Let the preview backend confirm the real connection request.
  await page.locator('#chatPeers .dm-peer').filter({hasText:'Ana · Portátil'}).click();
  await page.waitForFunction(() => document.getElementById('chatPeerMeta').textContent.includes('Conectado'));
  frozen = true;
  await page.evaluate(() => {
    const snapshot = {...chatStatus, peerPresence:{...chatStatus.peerPresence,
      [selectedPeerId]:{isAfk:true, acceptsNotifications:true}}};
    QP.state.status = snapshot;
    QP.emit('status_updated', snapshot);
  });
  const presence = page.locator('#chatPeerMeta').getByText('Ausente', {exact:true});
  for (const width of [1920,390]) {
    await page.setViewportSize({width,height:844});
    const identity = await page.locator('#chatIdentity').boundingBox();
    const status = await presence.boundingBox();
    const search = await page.locator('#chatSearchToggleBtn').boundingBox();
    const more = await page.locator('#chatOptionsMenu > summary').boundingBox();
    const head = await page.locator('.conversation-head').boundingBox();
    const retention = await page.locator('#chatHistoryHelp > summary').boundingBox();
    assert.ok(status.x > identity.x + identity.width && status.x + status.width < search.x,
      `Presence must sit between the identity and actions at ${width}px`);
    const centerY = box => box.y + box.height / 2;
    for (const box of [status,search,more]) assert.ok(Math.abs(centerY(box) - centerY(identity)) <= 1);
    if (width > 680) {
      assert.ok(head.height <= 64, 'Desktop header should fit on one row');
      assert.ok(Math.abs(centerY(retention) - centerY(identity)) <= 1);
    } else {
      assert.ok(head.height <= 106 && retention.y >= identity.y + identity.height,
        'Mobile history setting should sit on a compact second row');
    }
  }
  assert.equal(await page.locator('.direct-composer').isVisible(), true);
  assert.equal(await page.locator('.chat-idle').count(), 0);
  await page.locator('#messageInput').fill('Hola desde la nueva interfaz');
  await page.locator('#sendBtn').click();
  await page.waitForFunction(() => document.getElementById('messageInput').value === '');
  await page.locator('#chatMobileBackBtn').click();
  await page.locator('#chatPeerSearch').waitFor({state:'visible'});
  await page.setViewportSize({width:1280,height:800});
  await page.locator('#chatOptionsMenu summary').click();
  await page.locator('#chatCloseBtn').click();
  await page.locator('.chat-idle').waitFor();
  assert.equal(await page.locator('.direct-composer').isVisible(), false);
  await page.evaluate(() => {
    const empty = {...overviewSnapshot, peers:[], savedPeers:[], activeChats:[]};
    QP.state.status = empty; QP.emit('status_updated', empty);
  });
  assert.equal(await page.locator('#chatConversationCount').textContent(), '0');
  assert.equal(await page.locator('#chatNewBtn').isVisible(), false);
  assert.equal(await page.locator('#chatPeerSearch').isVisible(), false);
  await page.locator('#chatFirstContactBtn').click();
  await page.locator('#addContactDialog').waitFor();
  assert.equal(await page.locator('#chatNewDialog').isVisible(), false);

  frozen = false;
  await page.setViewportSize({width:390,height:844});
  await page.goto(url);
  await page.locator('a.nav-link[data-page="chat"]').click();
  await start.click();
  await picker.locator('.chat-new-peer').filter({hasText:'Ana · Portátil'}).click();
  await page.locator('#messageInput').waitFor();
  await page.goBack();
  await page.locator('#chatPeerSearch').waitFor();
  assert.equal(new URL(page.url()).pathname, '/chat.html');
  assert.equal(new URL(page.url()).search, '');
  await start.click();
  await picker.locator('.chat-new-peer').filter({hasText:'Ana · Portátil'}).click();
  await page.locator('#messageInput').waitFor();
  assert.equal(await page.evaluate(() => QP.backToChatList()), true);
  await page.locator('#chatPeerSearch').waitFor();
  await page.locator('a.nav-link[data-page="voice"]').click();
  assert.equal(new URL(page.url()).pathname, '/call.html');

  const historyPage = await browser.newPage({viewport:{width:390,height:844}});
  const peerId = '00000000-0000-0000-0000-000000000001';
  let resolveHistory;
  const pendingHistory = new Promise(resolve => { resolveHistory = resolve; });
  await historyPage.route(`**/api/chat/messages?peerId=${peerId}&**`, route => route.fulfill({
    json:{messages:[{peerId,msgId:'recovered',sender:'Ana',message:'Historial recuperado',isMe:false,time:'12:00'}],nextBefore:null}
  }));
  await historyPage.route(`**/api/chat/messages?peerId=${peerId}&**`, async route => {
    await pendingHistory;
    await route.fulfill({status:503,json:{error:'Historial no disponible'}});
  }, {times:1});
  await historyPage.goto(url + 'chat.html?peer=' + peerId);
  const timeline = historyPage.locator('#messages');
  try {
    await historyPage.locator('#messages[aria-busy=true] .chat-history-skeleton').waitFor();
    assert.equal(await historyPage.locator('#chatHistoryStatus').textContent(),'Cargando mensajes…');
  } finally { resolveHistory(); }
  const retry = timeline.getByRole('button',{name:'Reintentar',exact:true});
  await retry.waitFor();
  assert.equal(await timeline.getAttribute('aria-busy'),'false');
  await retry.press('Enter');
  await timeline.getByText('Historial recuperado', {exact:true}).waitFor();
  assert.ok(await timeline.evaluate(node=>node===document.activeElement),'Retry keeps keyboard focus in the timeline');
  await historyPage.close();
  assert.deepEqual(errors, []);
  console.log('PASS chat overview: welcome actions, refresh focus, hidden idle tools, search/count, long names, mobile navigation, send, close and no contacts');
} finally { await closeBrowserFixture(browser, server); }

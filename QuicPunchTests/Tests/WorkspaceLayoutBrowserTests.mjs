import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
// Exercise actual page geometry and scrolling against the isolated web fixture.

import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({ viewport: {width:2560,height:1080}, permissions: ['clipboard-read', 'clipboard-write'] });
  const errors = []; page.on('pageerror', error => errors.push(error.message));
  const peerId = '00000000-0000-0000-0000-000000000001';
  const messages = Array.from({length:100}, (_,i) => ({peerId,msgId:`layout-${i}`,sender:i%2?'Tú':'Ana',message:`Mensaje ${i}: Este historial largo permite comprobar el desplazamiento sin perder el cuadro de escritura.`,isMe:!!(i%2),isConfirmed:true,time:'12:00'}));
  await page.route('**/api/chat/messages?**', route => route.fulfill({json:{messages,nextBefore:null}}));
  await page.addInitScript(() => { if (!localStorage.getItem('quicnet.navExpanded')) localStorage.setItem('quicnet.navExpanded', 'false'); });
  let releaseStartup;
  const startup = new Promise(resolve => { releaseStartup = resolve; });
  await page.route('**/app.js', async route => { await startup; await route.continue(); }, {times:1});
  try {
    await page.goto(url + 'virtual-disk.html', {waitUntil:'commit'});
    await page.getByRole('heading', {name:'Disco virtual',exact:true}).waitFor();
    assert.equal(await page.locator('#view-dashboard').isVisible(), false, 'A direct link must never paint Inicio first');
    assert.equal(await page.locator('#diskRecipient').inputValue(), '', 'The first render must not imply that a contact is selected');
    assert.equal(await page.locator('#diskRecipientActions').isVisible(), false, 'Loading contacts must not show empty-state actions');
  } finally {
    releaseStartup();
  }
  await page.waitForLoadState('domcontentloaded');
  await page.goto(url);
  await page.locator('#homeConnectedFilterCount').filter({hasText:'1'}).waitFor({state:'attached'});
  assert.equal(await page.locator('#chatMarkdownHint, .topbar-inner, .breadcrumb, #connectionIndicator').count(), 0);
  const settle = () => page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  const sidebar = page.getByRole('complementary', {name:'Navegación de QuicNet'});
  const toggle = sidebar.locator('#navCollapseBtn');
  const messagesLink = sidebar.getByRole('link', {name:'Mensajes',exact:true});
  const messagesLabel = messagesLink.locator('.nav-label');
  const content = page.locator('#spaContainer');
  const groupDividers = () => sidebar.locator('.nav-caption').evaluateAll(captions => captions.filter(caption => {
    const line = getComputedStyle(caption, '::after');
    return line.visibility === 'visible' && line.borderTopWidth === '1px';
  }).map(caption => caption.textContent));
  const assertNoSidebarHorizontalScroll = async () => {
    const {clientWidth, scrollWidth} = await sidebar.evaluate(nav => ({
      clientWidth: nav.clientWidth, scrollWidth: nav.scrollWidth
    }));
    assert.equal(scrollWidth, clientWidth, 'Folded sidebar has no horizontal overflow');
  };
  assert.equal(await toggle.getAttribute('aria-expanded'), 'false');
  assert.equal(await messagesLabel.isVisible(), false);
  assert.deepEqual(await groupDividers(), ['TU ESPACIO', 'HERRAMIENTAS']);
  await assertNoSidebarHorizontalScroll();
  const foldedContentLeft = (await content.boundingBox()).x;
  const foldedLink = await messagesLink.boundingBox();
  assert.equal(await toggle.evaluate(node => getComputedStyle(node).opacity), '0');
  await messagesLink.hover();
  await messagesLabel.waitFor();
  assert.equal(await toggle.getAttribute('aria-expanded'), 'true');
  assert.equal((await content.boundingBox()).x, foldedContentLeft, 'Preview leaves the workspace in place');
  assert.equal((await messagesLink.boundingBox()).y, foldedLink.y, 'The same link remains under the pointer');
  assert.deepEqual(await groupDividers(), []);
  await page.waitForFunction(() => document.querySelector('.nav-wrap').offsetWidth >= 168);
  await messagesLabel.hover();
  assert.ok(await messagesLabel.isVisible(), 'The expanded area is usable with the mouse');
  await messagesLink.click();
  await page.waitForURL('**/chat.html');
  await page.mouse.move(900, 350);
  await messagesLabel.waitFor({state:'hidden'});
  assert.equal(await page.evaluate(() => localStorage.getItem('quicnet.navExpanded')), 'false');
  await messagesLink.hover();
  await messagesLabel.waitFor();
  await page.keyboard.press('Escape');
  await messagesLabel.waitFor({state:'hidden'});
  await page.mouse.move(900, 350);
  await sidebar.locator('.brand').focus();
  await page.keyboard.press('Tab');
  assert.equal(await toggle.evaluate(node => document.activeElement === node && getComputedStyle(node).opacity === '1'), true);
  await toggle.press('Enter');
  await messagesLabel.waitFor();
  assert.ok((await content.boundingBox()).x > foldedContentLeft, 'Content moves with the expanded sidebar');
  assert.deepEqual(await groupDividers(), []);
  await page.reload();
  await messagesLabel.waitFor();
  for (const width of [1280, 921, 920, 768]) {
    await page.setViewportSize({width,height:900});
    const {x, width: sidebarWidth} = await sidebar.boundingBox();
    assert.equal((await content.boundingBox()).x, x + sidebarWidth, 'Sidebar does not cover the page at ' + width);
  }
  await toggle.click();
  await messagesLabel.waitFor({state:'hidden'});
  await assertNoSidebarHorizontalScroll();

  const touch = await browser.newPage({viewport:{width:920,height:900},hasTouch:true});
  await touch.goto(url);
  const touchToggle = touch.locator('#navCollapseBtn');
  assert.equal(await touchToggle.getAttribute('aria-expanded'), 'false', 'The medium-width layout starts compact');
  assert.equal(await touchToggle.evaluate(node => getComputedStyle(node).opacity), '1');
  await touch.getByRole('link', {name:'Mensajes',exact:true}).tap();
  await touch.waitForURL('**/chat.html');
  await touchToggle.tap();
  assert.equal(await touchToggle.getAttribute('aria-expanded'), 'true');
  await touch.close();
  // Pages use the available width; Speed keeps its intentional 1500px reading limit.
  for (const width of [2560,1280,920,390,320]) {
    await page.setViewportSize({width,height:900});
    for (const view of ['dashboard','voice','vpn','speedtest','settings']) {
      await page.evaluate(view => QP.navigate(view), view); await settle();
      const bounds = await page.evaluate(view => {
        const host = document.getElementById('spaContainer').getBoundingClientRect();
        const main = document.querySelector(`#view-${view} .workspace`).getBoundingClientRect();
        const style = getComputedStyle(document.querySelector(`#view-${view} .workspace`));
        return {gap:host.width-main.width,hostWidth:host.width,padding:parseFloat(style.paddingLeft),overflow:document.documentElement.scrollWidth-innerWidth};
      }, view);
      const expectedGap = view === 'speedtest' ? Math.max(0, bounds.hostWidth - 1500) : view === 'vpn' ? Math.max(0, bounds.hostWidth - 1600) : 0;
      assert.ok(Math.abs(bounds.gap - expectedGap) <= 1 && bounds.padding <= 40, `${view} wastes horizontal space at ${width}px: ${JSON.stringify(bounds)}`);
      assert.ok(bounds.overflow <= 1, `${view} overflows horizontally at ${width}px`);
      assert.equal(await page.locator('.topbar').isVisible(), view === 'dashboard');
    }
  }
  for (const width of [1440, 390, 320]) {
    await page.setViewportSize({width,height:900});
    for (const [view, surface] of [['chat','.direct-chat'], ['voice','.voice-stage'], ['watch','#watchFrame']]) {
      await page.evaluate(view => QP.navigate(view), view); await settle();
      assert.equal(await page.locator('#headerNetworkSwitch').isVisible(), false, `${view} has no mode selector`);
      assert.equal(await page.locator('.workspace-top').evaluate(node => node.offsetHeight), 0, `${view} has no reserved header space`);
      const bounds = await page.locator(surface).boundingBox();
      assert.ok(bounds && bounds.y === 0, `${view} uses the top of the viewport at ${width}px`);
    }
  }
  await page.goto(url + 'chat.html?peer=' + peerId);
  await page.waitForFunction(() => !document.getElementById('messageInput').disabled);
  await page.waitForFunction(() => document.querySelectorAll('#messages .message-row').length === 100);
  const input = page.locator('#messageInput');
  const voice = page.getByRole('button', {name:'Grabar mensaje de voz'});
  const composerGeometry = () => input.evaluate(node => {
    const box = node.getBoundingClientRect();
    const send = document.getElementById('sendBtn').getBoundingClientRect();
    return {x:box.x, y:box.y, width:box.width, height:box.height, sendX:send.x, sendY:send.y};
  });
  const settleComposer = () => input.evaluate(node =>
    Promise.all(node.parentElement.getAnimations().map(animation => animation.finished)));
  async function assertExpanded(empty, voiceWidth) {
    await voice.waitFor({state:'hidden'});
    await settleComposer();
    const {width, ...position} = await composerGeometry();
    assert.ok(width > empty.width + voiceWidth, 'The editor takes the microphone width and its gap');
    assert.deepEqual({...position, width:empty.width}, empty, 'Expanding keeps the editor height, its position and Send in place');
  }
  async function clearComposer(empty) {
    await input.press('ControlOrMeta+a');
    await input.press('Backspace');
    assert.equal(await input.inputValue(), '');
    await voice.waitFor({state:'visible'});
    await settleComposer();
    assert.deepEqual(await composerGeometry(), empty);
  }
  const pasted = 'Texto pegado';
  await page.evaluate(text => navigator.clipboard.writeText(text), pasted);
  for (const width of [1440, 760, 390]) {
    await page.setViewportSize({width,height:900});
    await input.focus();
    await settleComposer();
    const empty = await composerGeometry();
    const voiceWidth = (await voice.boundingBox()).width;
    await input.press('a');
    assert.equal(await input.inputValue(), 'a');
    await assertExpanded(empty, voiceWidth);
    await clearComposer(empty);
    await input.press('ControlOrMeta+v');
    assert.equal(await input.inputValue(), pasted);
    await assertExpanded(empty, voiceWidth);
    await clearComposer(empty);
  }
  await input.blur();
  async function assertChatFits(label) {
    await settle();
    const geometry = await page.evaluate(() => {
      const box = id => document.getElementById(id).getBoundingClientRect();
      const chat = box('chatContainer'), input = box('messageInput'), history = box('messages');
      const nav = document.querySelector('.nav-wrap').getBoundingClientRect();
      const limit = innerWidth <= 680 && nav.height > 0 ? nav.top : innerHeight;
      return {chatBottom:chat.bottom,inputTop:input.top,inputBottom:input.bottom,historyBottom:history.bottom,historyHeight:history.height,limit,rootHeight:document.scrollingElement.scrollHeight,viewport:innerHeight,scrollY,overflow:document.documentElement.scrollWidth-innerWidth};
    });
    assert.ok(geometry.inputTop >= 0 && geometry.inputBottom <= geometry.limit + 1, `${label}: composer hidden: ${JSON.stringify(geometry)}`);
    assert.ok(geometry.historyBottom <= geometry.inputTop && geometry.historyHeight > 0, `${label}: history overlaps composer`);
    assert.ok(geometry.chatBottom <= geometry.limit + 1 && geometry.rootHeight <= geometry.viewport + 1 && geometry.scrollY === 0, `${label}: nested page scroll: ${JSON.stringify(geometry)}`);
    assert.ok(geometry.overflow <= 1, `${label}: horizontal overflow`);
  }
  for (const viewport of [{width:2560,height:1080},{width:1280,height:720},{width:920,height:844},{width:390,height:844},{width:320,height:568},{width:390,height:430},{width:844,height:390}]) {
    await page.setViewportSize(viewport);
    await assertChatFits(JSON.stringify(viewport));
    await page.locator('#messageInput').fill('Un borrador que permanece visible\nIncluso con varias líneas\nY mientras leo mensajes anteriores');
    await page.locator('#messages').evaluate(node => { node.style.scrollBehavior = 'auto'; node.scrollTop = 0; });
    await assertChatFits('history top / multiline');
    // Scrolling beyond either end must never move the outer workspace.
    await page.locator('#messages').hover(); await page.mouse.wheel(0,-2000);
    await page.locator('#messages').evaluate(node => { node.scrollTop = node.scrollHeight; });
    await page.mouse.wheel(0,2000);
    await assertChatFits('history bottom / wheel');
  }
  await page.setViewportSize({width:390,height:844});
  const back = page.getByRole('button', {name:'Volver a la lista de conversaciones'});
  const backBounds = await back.boundingBox();
  assert.ok(backBounds.y >= 0 && backBounds.width >= 44 && backBounds.height >= 44, 'Back button is visible and touch sized');
  await page.locator('#chatMobileBackBtn').click();
  assert.equal(await page.locator('.dm-pane').isVisible(), true);
  assert.equal(new URL(page.url()).searchParams.has('peer'), false, 'Back clears the conversation deep link');
  await page.locator('.nav-link[data-page=dashboard]').click();
  await page.locator('.nav-link[data-page=chat]').click();
  assert.equal(await page.locator('.dm-pane').isVisible(), true, 'Returning to Messages keeps the conversation list open');
  const conversation = page.locator('#chatPeers .dm-peer').filter({hasText:'Ana'});
  await conversation.click();
  const draft = 'Este borrador permanece al volver a la lista';
  await page.locator('#messageInput').fill(draft);
  await page.locator('.nav-link[data-page=chat] svg').click();
  assert.equal(await page.locator('.dm-pane').isVisible(), true, 'Tapping the active Messages icon returns to the list');
  assert.equal(await page.locator('.conversation-pane').isVisible(), false);
  assert.equal(await page.evaluate(() => document.activeElement.id), '', 'The hidden composer loses focus');
  await page.evaluate(() => QP.emit('chat_msg', {peerId:'00000000-0000-0000-0000-000000000001',msgId:'while-list',sender:'Ana',message:'Nuevo mensaje',time:'12:01',isMe:false}));
  assert.equal(await page.locator('.dm-pane').isVisible(), true, 'Incoming messages do not reopen the conversation');
  await page.locator('.nav-link[data-page=chat]').click();
  assert.equal(await page.locator('.dm-pane').isVisible(), true, 'Repeated taps keep the list open');
  await conversation.click();
  assert.equal(await page.locator('#messageInput').inputValue(), draft, 'The shortcut preserves the per-contact draft');
  await voice.waitFor({state:'hidden'});
  await assertChatFits('mobile return to conversation');
  await page.screenshot({path:'.artifacts/chat-layout-mobile.png'});
  await page.setViewportSize({width:1440,height:900});
  await page.locator('.nav-link[data-page=chat]').click();
  assert.equal(await page.locator('#messageInput').inputValue(), draft, 'Desktop navigation preserves the conversation draft');
  assert.equal(await page.locator('#chatContainer').evaluate(node => node.classList.contains('in-conversation')), true, 'Desktop Messages does not close the conversation');
  await page.screenshot({path:'.artifacts/chat-layout-desktop.png'});
  assert.deepEqual(errors, []);
  console.log('PASS workspace widths and chat: responsive composer, typing/paste/deletion, long history, scroll boundaries and navigation');
} finally { await closeBrowserFixture(browser, server); }

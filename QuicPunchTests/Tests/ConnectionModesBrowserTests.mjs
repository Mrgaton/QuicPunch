import {launchBrowser, startPreviewServer, closeBrowserFixture, sampleCssColors, contrastRatio} from '../Fixtures/BrowserFixture.mjs';

import assert from 'node:assert/strict';

function assertContrast(foreground, background, description) {
  const ratio = contrastRatio(foreground, background);
  assert.ok(ratio >= 4.5, `${description}: ${ratio.toFixed(2)}:1`);
}

async function checkPalette(page, mode) {
  await page.locator(`html[data-connection-mode=${mode}]`).waitFor();
  const {palette, themeColor, selected, activeNav, sidebar, body} = await page.evaluate(() => {
    const root = getComputedStyle(document.documentElement);
    const colors = (node, backgroundPart) => [getComputedStyle(node).color, getComputedStyle(node, backgroundPart).backgroundColor];
    const names = ['bg', 'surface', 'surface-2', 'surface-3', 'text', 'text-strong', 'muted', 'muted-2',
      'accent', 'accent-hover', 'accent-soft', 'on-accent', 'ok', 'ok-soft', 'warn', 'warn-soft',
      'danger', 'danger-soft', 'cyan', 'cyan-soft'];
    return {
      palette: Object.fromEntries(names.map(name => [name, root.getPropertyValue(`--${name}`).trim()])),
      themeColor: document.querySelector('meta[name=theme-color]').content,
      selected: colors(document.querySelector('#headerNetworkSwitch [aria-pressed=true]')),
      activeNav: colors(document.querySelector('.nav-link.active')),
      sidebar: getComputedStyle(document.querySelector('.nav-wrap')).backgroundColor,
      body: getComputedStyle(document.body).backgroundColor
    };
  });
  const samples = await sampleCssColors(page, [...Object.values(palette), ...selected, ...activeNav, body, sidebar]);
  const rgb = Object.fromEntries(Object.entries(palette).map(([name, color]) => [name, samples[color].channels]));
  assert.equal(themeColor, palette.bg);
  for (const selector of ['.chat-workspace', '#chatNewDialog', '.chat-dialog']) {
    const chat = await page.locator(selector).first().evaluate(node => {
      const style = getComputedStyle(node);
      return ['bg','surface','surface-2','text','accent-soft'].map(key => style.getPropertyValue('--'+key).trim());
    });
    assert.deepEqual(chat, [palette.bg,palette.surface,palette['surface-2'],palette.text,palette['accent-soft']], `${selector} follows ${mode}`);
  }
  assert.deepEqual(samples[body].channels, rgb.bg);
  assertContrast(rgb['muted'], samples[sidebar].channels, `${mode} navigation`);
  for (const surface of ['bg', 'surface', 'surface-2', 'surface-3', 'accent-soft']) {
    for (const text of ['text', 'text-strong', 'muted', 'muted-2', 'accent']) {
      assertContrast(rgb[text], rgb[surface], `${mode} ${text} on ${surface}`);
    }
  }
  for (const status of ['ok', 'warn', 'danger', 'cyan']) {
    assertContrast(rgb[status], rgb[`${status}-soft`], `${mode} ${status} badge`);
    assertContrast(rgb[status], rgb['surface-3'], `${mode} ${status} text`);
  }
  assertContrast(rgb['on-accent'], rgb.accent, `${mode} primary action`);
  assertContrast(rgb['on-accent'], rgb['accent-hover'], `${mode} hovered primary action`);
  assertContrast(...selected.map(color => samples[color].channels), `${mode} selected header button`);
  assertContrast(...activeNav.map(color => samples[color].channels), `${mode} active navigation`);
  return palette;
}

async function openModes(page) {
  const menu = page.locator('#connectionMenu');
  if (await menu.getAttribute('open') === null) await menu.locator('summary').click();
}
async function selectMode(page, option) {
  await openModes(page);
  await option.click();
}

const server = startPreviewServer(['--mode-fail-first-tor', '--mode-tor-delay=3500']);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page=await browser.newPage({viewport:{width:1440,height:900}}),errors=[];
  page.on('pageerror',e=>errors.push(e.message));
  await page.goto(url);await page.waitForFunction(()=>QP.state.status&&QP.isWsConnected);
  const modes = page.locator('#headerNetworkSwitch');
  const tor = modes.locator('[data-connection-mode=tor]'), wan = modes.locator('[data-connection-mode=wan]');
  const enableTor = async () => {
    await selectMode(page, tor);
    await page.getByRole('dialog', {name:'¿Cambiar a Tor?'}).getByRole('button', {name:'Cambiar a Tor'}).click();
  };
  assert.equal(await modes.isVisible(), false);
  assert.equal(await page.locator('#view-dashboard button[data-connection-mode]').count(), 0);
  const wanPalette = await checkPalette(page, 'wan');
  assert.equal(await modes.locator('.header-network-options').getAttribute('href'), '/settings.html?section=connection');
  await enableTor();
  await page.waitForFunction(()=>document.querySelector('#headerNetworkStatus').textContent.includes('no disponible'));
  assert.equal(await page.evaluate(()=>QP.state.status.wan.isStarted),false,'Failed Tor activation restored WAN');
  assert.notEqual(await page.locator('html').getAttribute('data-connection-mode'),'tor','Failure applied a misleading Tor palette');
  // Accept Tor promptly, then navigate and reload while its simulated bootstrap is still pending.
  const response = page.waitForResponse(reply => reply.url().endsWith('/api/connection-mode') && reply.status() === 202);
  await selectMode(page, tor);
  const pending = await (await response).json();
  assert.equal(pending.phase, 'applying');
  await page.locator('#headerNetworkStatus').filter({hasText:/Iniciando Tor.*30%/}).waitFor();
  await page.locator('.nav-link[data-page=chat]').click();
  assert.equal(await page.locator('#view-chat').isVisible(), true);
  assert.equal(await modes.isVisible(), false);
  assert.equal(await page.evaluate(() => QP.getStatus(true).then(s => s.connectionMode.id)), pending.id);
  await page.reload();
  await page.waitForFunction(id => QP.state.status?.connectionMode?.id === id && QP.state.status.connectionMode.phase === 'applying', pending.id, {timeout:2500});
  assert.equal(await modes.isVisible(), false);
  await page.locator('.nav-link[data-page=dashboard]').click();
  assert.equal(await wan.isEnabled(), true);
  await selectMode(page, wan);
  await page.waitForFunction(() => document.documentElement.dataset.connectionMode === 'wan', {timeout:2000});
  assert.equal(await page.evaluate(() => QP.state.status.tor.isStarted), false);

  await page.locator('.nav-link[data-page=dashboard]').click();
  await enableTor();
  await page.waitForFunction(()=>document.documentElement.dataset.connectionMode==='tor');
  assert.equal(await page.evaluate(()=>QP.state.status.wan.desiredEnabled),false);
  const torPalette = await checkPalette(page, 'tor');
  for (const token of ['bg', 'surface', 'accent', 'on-accent']) assert.notEqual(torPalette[token], wanPalette[token]);
  assert.equal(await page.locator('.nav-link[data-page=watch]').count(),0);
  await page.evaluate(() => QP.navigate('/watch.html'));
  const watch = page.locator('#view-watch');
  await watch.locator('#legacyCallLink').waitFor();
  assert.equal(await page.locator('#watchFrame').count(),0);
  assert.equal(await watch.evaluate(node => getComputedStyle(node).getPropertyValue('--bg').trim()), torPalette.bg);
  await page.evaluate(() => QP.navigate('/settings.html?section=connection'));
  await page.locator('#view-settings button[data-connection-mode=both]').click();
  await page.waitForFunction(()=>document.documentElement.dataset.connectionMode==='both');
  assert.equal(await page.evaluate(()=>QP.state.status.wan.isStarted&&QP.state.status.tor.isStarted),true);
  assert.equal(await page.locator('#settingsConnectionModeStatus').textContent(), 'WAN y Tor activos');
  const combinedGradient = await page.locator('body').evaluate(body => {
    const {backgroundImage, color} = getComputedStyle(body);
    return {image:backgroundImage, color};
  });
  const mixedColors = ['bg', 'surface', 'accent'].map(token => `color-mix(in oklch, ${wanPalette[token]}, ${torPalette[token]})`);
  const combinedSamples = await sampleCssColors(page, [combinedGradient.color,
    ...Object.values(wanPalette), ...Object.values(torPalette), ...mixedColors]);
  for (const [selector, token] of [['body','bg'],
    ['.dm-pane','surface'], ['.conversation-pane','bg'], ['#view-voice .voice-stage','bg']]) {
    const image = await page.locator(selector).evaluate(node => getComputedStyle(node).backgroundImage);
    assert.match(image, /^linear-gradient\([^,]+ in oklch,/);
    for (const palette of [wanPalette, torPalette]) {
      assert.ok(image.includes(combinedSamples[palette[token]].css), `${selector} uses the existing ${token} color`);
    }
    const midpoint = mixedColors[token === 'bg' ? 0 : 1];
    for (const background of [wanPalette[token], midpoint, torPalette[token]]) {
      assertContrast(combinedSamples[combinedGradient.color].channels, combinedSamples[background].channels, `combined ${selector} contrast`);
      assertContrast(combinedSamples[wanPalette['muted-2']].channels, combinedSamples[background].channels, `combined ${selector} muted contrast`);
    }
  }
  assert.equal(await page.locator('body').evaluate(body => getComputedStyle(body).backgroundImage), combinedGradient.image);
  await page.locator('.nav-link[data-page=dashboard]').click();
  assert.equal(await page.locator('#headerModeLabel').textContent(), 'WAN y Tor');
  const combined = modes.getByRole('button', {name:'WAN y Tor',exact:true});
  const modePosts = [];
  const recordModePost = request => {
    if (request.method() === 'POST' && request.url().endsWith('/api/connection-mode')) modePosts.push(request);
  };
  page.on('request', recordModePost);
  const modeId = () => page.evaluate(() => QP.state.status.connectionMode.id);
  const combinedModeId = await modeId();
  await openModes(page);
  assert.equal(await combined.getAttribute('aria-pressed'), 'true');
  assert.equal(await modes.getByRole('button').count(), 3);
  assert.equal(await modes.getByRole('button', {name:'Solo WAN'}).isVisible(), true);
  assert.equal(await modes.getByRole('button', {name:'Solo Tor'}).isVisible(), true);
  await combined.click();
  const status = page.locator('#headerNetworkStatus');
  assert.equal(await status.textContent(), '', 'The label already identifies the combined mode');
  assert.equal(await status.evaluate(node => getComputedStyle(node).position), 'absolute');
  for (const view of ['chat', 'voice', 'watch']) {
    if (view === 'watch') await page.evaluate(() => QP.navigate('/watch.html'));
    else await page.locator(`.nav-link[data-page=${view}]`).click();
    assert.equal(await page.locator(`#view-${view}`).isVisible(), true);
    assert.ok(await page.evaluate(() => document.body.offsetHeight >= innerHeight),
      `${view} keeps its gradient across the full viewport`);
    assert.equal(await modes.isVisible(), false, `${view} has no mode selector`);
  }
  await page.locator('.nav-link[data-page=dashboard]').click();
  await openModes(page);
  await modes.getByRole('link', {name:'Ajustes de conexión'}).press('Enter');
  await page.getByRole('tabpanel', {name:'Conexión y Tor'}).waitFor();
  assert.match(page.url(), /\/settings\.html\?section=connection$/);
  assert.equal(await modeId(), combinedModeId);
  assert.equal(await page.evaluate(()=>QP.state.status.wan.isStarted&&QP.state.status.tor.isStarted), true);
  assert.deepEqual(modePosts, [], 'Ambos opens settings without sending any mode changes');
  page.off('request', recordModePost);
  await page.getByRole('tabpanel', {name:'Conexión y Tor'}).getByRole('button', {name:'Solo WAN'}).click();
  await page.waitForFunction(()=>document.documentElement.dataset.connectionMode==='wan');
  await page.locator('.nav-link[data-page=dashboard]').click();
  assert.deepEqual(await checkPalette(page, 'wan'), wanPalette);
  assert.equal(await page.locator('body').evaluate(body => getComputedStyle(body).backgroundImage), 'none');
  assert.equal(await page.locator('body').evaluate(body => getComputedStyle(body).getPropertyValue('--bg').trim()), wanPalette.bg);
  // Token connection remains visible and usable with automatic discovery disabled.
  await page.evaluate(()=>{const s=structuredClone(QP.state.status);s.discovery={enabled:false,running:false};QP.state.status=s;QP.emit('status_updated',s);});
  await page.locator('#contactCodeTrigger').click();
  let requests=0;
  await page.route('**/api/connect-token',async route=>{requests++;await route.fulfill({status:requests===1?409:200,contentType:'application/json',body:JSON.stringify(requests===1?{success:false,error:'Este código utiliza Tor.',requiredTransport:'tor'}:{success:true,certHash:'fixture-tor-pin'})});});
  await page.locator('#tokenInput').fill('fixture-tor-token');await page.locator('#connectTokenBtn').click();
  await page.locator('#activateTokenTransport').waitFor({state:'visible'});
  assert.equal(await page.locator('#tokenInput').inputValue(),'fixture-tor-token');
  await page.locator('#activateTokenTransport').click();
  await page.waitForFunction(()=>document.querySelector('#tokenInput').value==='');
  assert.equal(requests,2);assert.equal(await page.locator('html').getAttribute('data-connection-mode'),'tor');
  await page.locator('#closeAddContact').click();
  await page.evaluate(()=>{
    const base={isSaved:true,isTrusted:true,networkType:'Tor',isTor:true};
    const peer=(id,extra)=>({...base,id,certHash:id,canonicalId:id,name:id,...extra});
    window.groupSnapshot={...QP.state.status,savedPeers:[],discoveredPeers:[],peers:[
      peer('Offline reciente',{lastUsedUtc:'2026-10-18T18:00:00Z'}),
      peer('Conectando',{connectionState:'connecting',lastUsedUtc:'2026-10-18T17:00:00Z'}),
      peer('Conectado antiguo',{isQuicConnected:true,lastUsedUtc:'2026-10-16T12:00:00Z'}),
      peer('Conectado reciente',{isQuicConnected:true,lastUsedUtc:'2026-10-18T12:00:00Z'}),
      peer('Offline antiguo',{lastUsedUtc:'2026-10-15T12:00:00Z'})]};
    QP.state.status=groupSnapshot;QP.emit('status_updated',groupSnapshot);
  });
  await page.locator('.contact-options > summary').click();
  await page.locator('#contactSort').selectOption('activity');
  assert.deepEqual(await page.locator('.contact-state-group').evaluateAll(g=>g.map(n=>n.dataset.contactState)),['connected','connecting','disconnected']);
  assert.deepEqual(await page.locator('#homeContacts .contact-card').evaluateAll(g=>g.map(n=>n.dataset.contactKey)),['Conectado reciente','Conectado antiguo','Conectando','Offline reciente','Offline antiguo']);
  assert.equal(await page.locator('#homeContacts').evaluate(n=>getComputedStyle(n).display),'block');
  await page.locator('.toast').evaluateAll(nodes=>nodes.forEach(n=>n.remove()));
  for(const width of [2560,1440,768,390,320]) {
    await page.setViewportSize({width,height:900});
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'Compact list overflows at '+width);
    await page.screenshot({path:'.artifacts/contact-list-tor-'+width+'.png',fullPage:true});
  }
  await page.setViewportSize({width:1440,height:900});
  await page.goto(url + 'settings.html?section=connection');
  await page.waitForFunction(()=>QP.state.status && QP.isWsConnected);
  const settingsMode = page.getByRole('tabpanel', {name:'Conexión y Tor'}).getByRole('button', {name:'Solo WAN',exact:true});
  await settingsMode.click();
  await page.waitForFunction(()=>document.querySelector('#settingsConnectionModeStatus').textContent.includes('directas'));
  assert.equal(await settingsMode.getAttribute('aria-pressed'),'true');
  const permission = page.locator('#localNetworkPermission');
  assert.equal(await permission.isVisible(), false, 'Desktop does not require a local network runtime permission');
  const publishPermission = state => page.evaluate(value => QP.emit('status_updated', {...QP.state.status, localNetworkPermission: value}), state);
  await publishPermission({granted:false, canRequest:true, canOpenSettings:true});
  const requestPermission = page.getByRole('button', {name:'Permitir acceso a la red local'});
  await requestPermission.waitFor();
  await page.route('**/api/local-network/request-permission', async route => {
    assert.equal(route.request().method(), 'POST');
    await route.fulfill({json:{granted:true, canRequest:false, canOpenSettings:true}});
  });
  await requestPermission.click();
  await permission.getByText('Android permite el acceso a la red local.').waitFor();
  assert.equal(await requestPermission.isVisible(), false);
  await publishPermission({granted:false, canRequest:false, canOpenSettings:true});
  await permission.getByRole('button', {name:'Ajustes de Android'}).waitFor();
  assert.equal(await requestPermission.isVisible(), false);
  let firewallAllowed = false;
  await page.route('**/api/local-network/firewall', route => {
    if (route.request().method() === 'POST') firewallAllowed = true;
    return route.fulfill({json:[{name:'Private', enabled:'True', defaultInboundAction:'Block', allowInboundRules:'True',
      appRule:firewallAllowed ? 'Allow' : 'None', blocksApp:!firewallAllowed}]});
  });
  await page.evaluate(() => QP.emit('status_updated', {...QP.state.status,
    directNetwork: {...QP.state.status.directNetwork, lanListening:true, lanPort:7227, canCheckFirewall:true}}));
  await page.locator('#wanConnectionDetails summary').click();
  await publishPermission({granted:true, canRequest:false, canOpenSettings:true});
  const localCode = 'qlan1.fixture';
  await page.route('**/api/local-network/invitations', route => route.fulfill({json:[{address:'fe80::1234%42', code:localCode, network:'Ethernet'}]}));
  await page.locator('#wanConnectionDetails > summary').click();
  await page.locator('#wanConnectionDetails > summary').click();
  await page.evaluate(() => { window.copied = []; QP.copy = async text => { window.copied.push(text); return true; }; });
  await page.getByRole('button', {name:'Copiar código para fe80::1234%42'}).click();
  assert.deepEqual(await page.evaluate(() => window.copied), [localCode]);
  await page.evaluate(() => QP.emit('status_updated', {...QP.state.status,
    directNetwork: {...QP.state.status.directNetwork, lanListening:true, lanPort:7227, canCheckFirewall:true}}));
  assert.equal(await page.locator('#lanSocketStatus').textContent(), 'Activo · UDP 7227');
  // QuicNet reports a firewall problem by itself and changes nothing until the person confirms.
  await page.evaluate(() => QP.emit('settings_section_changed', {section:'connection'}));
  await page.locator('#hostFirewallNotice').waitFor();
  assert.equal(await page.locator('#hostFirewallStatus').textContent(), 'Bloquea a QuicNet');
  await page.locator('#allowInFirewall').click();
  assert.equal(firewallAllowed, false);
  await page.locator('dialog[open]').getByRole('button', {name:'Permitir QuicNet'}).click();
  await page.locator('#hostFirewallNotice').waitFor({state:'hidden'});
  assert.equal(await page.locator('#hostFirewallStatus').textContent(), 'Permite QuicNet');
  assert.deepEqual(errors,[]);

  const phone = await browser.newPage({viewport:{width:320,height:568},isMobile:true,hasTouch:true});
  await phone.goto(url + 'chat.html');
  await phone.waitForFunction(() => QP.isWsConnected && QP.state.status?.wan?.isStarted);
  const header = phone.locator('#headerNetworkSwitch');
  assert.equal(await header.isVisible(), false, 'Direct links to chat do not show the Inicio header');
  await phone.locator('.nav-link[data-page=dashboard]').tap();
  const mobileWan = header.locator('[data-connection-mode=wan]');
  const mobileTor = header.locator('[data-connection-mode=tor]');
  await openModes(phone);
  const mobileOptions = await header.getByRole('link', {name:'Ajustes de conexión'}).boundingBox();
  assert.ok(mobileOptions.width >= 44 && mobileOptions.height >= 44 && mobileOptions.x >= 0 && mobileOptions.x + mobileOptions.width <= 320);
  const mobileStatus = phone.locator('#headerNetworkStatus');
  const confirmTor = phone.getByRole('dialog', {name:'¿Cambiar a Tor?'});
  const posts = [];
  let failRequest;
  const firstRequestHeld = new Promise(resolve => { failRequest = resolve; });
  await phone.route('**/api/connection-mode', async route => {
    posts.push(route.request().postDataJSON().mode);
    if (posts.length === 1) {
      await firstRequestHeld;
      await route.fulfill({status:503,json:{success:false,error:'Tor no disponible en esta prueba móvil'}});
    } else {
      await route.continue();
    }
  });
  assert.equal(await mobileWan.getAttribute('aria-pressed'), 'true');
  await selectMode(phone, mobileWan);
  await selectMode(phone, mobileTor);
  await confirmTor.getByRole('button', {name:'Cancelar'}).tap();
  await confirmTor.waitFor({state:'hidden'});
  assert.deepEqual(posts, [], 'Selecting the current mode or cancelling must leave the connection alone');

  await selectMode(phone, mobileTor);
  await confirmTor.getByRole('button', {name:'Cambiar a Tor'}).tap();
  await mobileStatus.filter({hasText:/Deteniendo WAN|Iniciando Tor/}).waitFor();
  assert.equal(await mobileWan.isEnabled(), true);
  assert.equal(await mobileTor.getAttribute('aria-pressed'), 'false');
  failRequest();
  await mobileStatus.filter({hasText:/No se pudo completar el cambio/}).waitFor();
  await header.locator('button[data-connection-mode=wan][aria-pressed=true]').waitFor({state:'attached'});
  assert.deepEqual(posts, ['tor'], 'A failed acknowledgement must not change modes');

  await selectMode(phone, mobileTor);
  await confirmTor.getByRole('button', {name:'Cambiar a Tor'}).tap();
  await header.locator('button[data-connection-mode=tor][aria-pressed=true]').waitFor({state:'attached'});

  // The live transport determines which peers are affected, independent of their stored network type.
  await phone.evaluate(() => {
    const status = structuredClone(QP.state.status);
    status.peers.find(peer => peer.isQuicConnected).activeTransport = 'tor';
    QP.emit('status_updated', status);
  });
  await selectMode(phone, mobileWan);
  const confirmWan = phone.getByRole('dialog', {name:'¿Cambiar a WAN?'});
  assert.match(await confirmWan.innerText(), /conexiones activas por Tor/);
  await confirmWan.getByRole('button', {name:'Cancelar'}).tap();
  await confirmWan.waitFor({state:'hidden'});
  await phone.evaluate(() => QP.getStatus(true));

  await selectMode(phone, mobileWan);
  await header.locator('button[data-connection-mode=wan][aria-pressed=true]').waitFor({state:'attached'});
  assert.deepEqual(posts, ['tor','tor','wan'], 'Switching from Tor without Tor connections takes one tap');
  await selectMode(phone, header.locator('[data-connection-mode=both]'));
  await phone.locator('html[data-connection-mode=both]').waitFor();
  await openModes(phone);
  const mobileCombined = header.getByRole('button', {name:'WAN y Tor',exact:true});
  assert.equal(await mobileCombined.getAttribute('aria-pressed'), 'true');
  await header.getByRole('link', {name:'Ajustes de conexión'}).tap();
  await phone.getByRole('tabpanel', {name:'Conexión y Tor'}).waitFor();
  assert.deepEqual(posts, ['tor','tor','wan','both'], 'Tapping Ambos does not post a change');
  assert.equal(await phone.locator('html').getAttribute('data-connection-mode'), 'both');
  console.log('PASS connection modes: exclusive/both states, Tor failure, token activation, contact sorting, mobile confirmation, progress, retry and one-tap switching');
} finally {await closeBrowserFixture(browser, server);}

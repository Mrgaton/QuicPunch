import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page=await browser.newPage({viewport:{width:1000,height:900}}),errors=[];
  page.on('pageerror',error=>errors.push(error.message));
  await page.goto(url);await page.waitForFunction(()=>QP.state.status&&QP.isWsConnected);
  await page.evaluate(()=>{
    const peer=(id,extra)=>({id,name:id,certHash:btoa(id.padEnd(32, '_')),isTrusted:true,isSaved:false,isQuicConnected:false,networkType:'Wan',...extra});
    window.signalSnapshot={...QP.state.status,wan:{desiredEnabled:true},tor:{desiredEnabled:true},savedPeers:[peer('Barcelona',{isSaved:true})],discoveredPeers:[],peers:[
      peer('Barcelona',{isSaved:true,isQuicConnected:true,ping:12.4,pingSource:'QUIC RTT'}),
      peer('Conectando',{connectionState:'connecting',ping:null}),
      peer('Bogotá',{isTrusted:false,ping:89}),
      peer('Privado',{isTrusted:false,isTor:true})
    ]};
    window.pushSignals=()=>{QP.state.status=window.signalSnapshot;QP.emit('status_updated',window.signalSnapshot);};
    window.pushSignals();
  });
  await page.locator('.contact-options > summary').click();
  await page.locator('#contactConnectionFilter').selectOption('connected');
  const live=page.locator('#homeContacts .contact-card');
  const card = name => page.locator('.contact-card').filter({has: page.getByRole('button', {name:'Ver identidad de '+name, exact:true})});
  const identityDialog = page.locator('.identity-dialog[open]');
  const ping = identityDialog.locator('.identity-latency');
  assert.equal(await live.getByText('12,4 ms', {exact:true}).count(),0);
  assert.equal(await live.locator('.ci-avatar').getAttribute('data-user-presence'),'unknown');
  await page.evaluate(() => {
    signalSnapshot.peerPresence = {Barcelona:{isAfk:false,acceptsNotifications:false}};
    pushSignals();
  });
  assert.equal(await live.locator('.ci-avatar').getAttribute('data-user-presence'),'dnd');
  const settings=live.getByRole('button',{name:'Ajustes de Barcelona',exact:true});
  await settings.focus();await settings.evaluate(button=>button.dataset.sameElement='yes');
  await page.evaluate(()=>{signalSnapshot.peers[0].ping=21.8;pushSignals();});
  assert.equal(await settings.getAttribute('data-same-element'),'yes');assert.equal(await settings.evaluate(button=>button===document.activeElement),true);
  const identity = live.getByRole('button', {name:'Ver identidad de Barcelona', exact:true});
  await identity.press('Enter');
  assert.equal(await ping.locator('dd').textContent(),'21,8 ms');
  await page.evaluate(()=>{signalSnapshot.peers[0].ping=31.4;pushSignals();});
  assert.equal(await ping.locator('dd').textContent(),'31,4 ms');
  await page.keyboard.press('Escape');
  assert.equal(await identity.evaluate(button => button === document.activeElement),true);
  await page.locator('#contactConnectionFilter').selectOption('connecting');
  await card('Conectando').locator('.identity-mark').click();
  assert.equal(await ping.locator('dd').textContent(),'Pendiente');
  await identityDialog.getByRole('button',{name:'Cerrar',exact:true}).click();
  await page.locator('#contactConnectionFilter').selectOption('all'); await page.locator('[data-contact-filter=review]').click();
  const colombia=card('Bogotá');
  await colombia.locator('.identity-mark').click();
  assert.equal(await ping.locator('dt').textContent(),'Último ping');
  assert.equal(await ping.locator('dd').textContent(),'89 ms');
  await identityDialog.getByRole('button',{name:'Cerrar',exact:true}).click();
  await page.locator('[data-contact-filter=saved]').click();assert.equal(await page.locator('.contact-card-signals').count(),1);
  for(const theme of ['dark']) for(const width of [1280,390,320]) {
    await page.setViewportSize({width,height:900});await page.evaluate(theme=>{document.documentElement.dataset.theme=theme;QP.navigate('dashboard');pushSignals();},theme);
    await page.locator('#contactConnectionFilter').selectOption('connected');
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'Contact metadata overflows');
    await page.screenshot({path:`.artifacts/contact-signals-${theme}-${width}.png`});
  }
  assert.deepEqual(errors,[]);
  console.log('PASS contact ping: live updates preserve focus, pending/recent RTT and responsive dark layouts');
} finally {await closeBrowserFixture(browser, server);}

import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page=await browser.newPage({viewport:{width:1000,height:900}}),errors=[];
  page.on('pageerror',error=>errors.push(error.message));
  let installRequests=0;
  await page.routeWebSocket('**/ws?*',socket=>{
    const backend=socket.connectToServer();
    socket.onMessage(message=>{
      if(typeof message==='string') {
        const request=JSON.parse(message);
        if(request.command==='geolocation.install') {
          installRequests++;
          socket.send(JSON.stringify({type:'response',id:request.id,success:true,data:{ready:false,downloading:true,downloadedBytes:0}}));
          return;
        }
      }
      backend.send(message);
    });
    backend.onMessage(message=>socket.send(message));
  });
  await page.goto(url);await page.waitForFunction(()=>QP.state.status&&QP.isWsConnected);
  await page.evaluate(()=>{
    const peer=(id,extra)=>({id,name:id,certHash:btoa(id.padEnd(32, '_')),isTrusted:true,isSaved:false,isQuicConnected:false,networkType:'Wan',...extra});
    window.signalSnapshot={...QP.state.status,wan:{desiredEnabled:true},tor:{desiredEnabled:true},savedPeers:[peer('Barcelona',{isSaved:true})],discoveredPeers:[],peers:[
      peer('Barcelona',{isSaved:true,isQuicConnected:true,ping:12.4,pingSource:'QUIC RTT',location:{status:'located',city:'Barcelona',region:'Cataluña',country:'España',countryCode:'ES'}}),
      peer('Conectando',{connectionState:'connecting',ping:null,location:{status:'missing'}}),
      peer('Bogotá',{isTrusted:false,ping:89,location:{status:'located',city:'Bogotá',region:'Bogotá',country:'Colombia',countryCode:'CO',advertised:true}}),
      peer('Privado',{isTrusted:false,isTor:true,location:{status:'located',city:'Ciudad filtrada',country:'España'}})
    ],geolocation:{ready:false,downloading:false,downloadedBytes:0}};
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
  assert.doesNotMatch(await live.locator('.contact-location').getAttribute('title'),/Barcelona|Cataluña/);
  assert.equal(await live.locator('.ci-avatar').getAttribute('data-user-presence'),'unknown');
  assert.equal(await live.locator('.country-flag').getAttribute('alt'),'España');
  await page.evaluate(() => {
    signalSnapshot.peerPresence = {Barcelona:{isAfk:false,acceptsNotifications:false}};
    pushSignals();
  });
  assert.equal(await live.locator('.ci-avatar').getAttribute('data-user-presence'),'dnd');
  await page.evaluate(()=>{signalSnapshot.peers[0].location={...signalSnapshot.peers[0].location,municipality:'Benillup',region:'Comunitat Valenciana',source:'Catálogo local'};pushSignals();});
  assert.match(await live.locator('.contact-location').getAttribute('title'),/^España.*Catálogo local/);
  assert.equal(await live.getByText('Benillup').count(),0);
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
  await page.evaluate(()=>{signalSnapshot.peers[0].isTor=true;pushSignals();});
  assert.equal(await live.locator('.contact-location').isVisible(),false,'Tor retained a WAN country');
  await page.evaluate(()=>{signalSnapshot.peers[0].isTor=false;pushSignals();});
  await page.locator('#contactConnectionFilter').selectOption('connecting');
  await card('Conectando').locator('.identity-mark').click();
  assert.equal(await ping.locator('dd').textContent(),'Pendiente');
  await identityDialog.getByRole('button',{name:'Cerrar',exact:true}).click();
  await page.locator('#contactConnectionFilter').selectOption('all'); await page.locator('[data-contact-filter=review]').click();
  const colombia=card('Bogotá');
  assert.equal(await colombia.locator('.country-flag').getAttribute('alt'),'Colombia');
  assert.match(await colombia.locator('.contact-location').getAttribute('title'),/IP anunciada/);
  await colombia.locator('.identity-mark').click();
  assert.equal(await ping.locator('dt').textContent(),'Último ping');
  assert.equal(await ping.locator('dd').textContent(),'89 ms');
  await identityDialog.getByRole('button',{name:'Cerrar',exact:true}).click();
  assert.equal(await card('Privado').locator('.contact-location').isVisible(),false);
  assert.equal(await page.getByText('Ciudad filtrada').count(),0);
  await page.locator('[data-contact-filter=saved]').click();assert.equal(await page.locator('.contact-card-signals').count(),1);
  for(const theme of ['dark']) for(const width of [1280,390,320]) {
    await page.setViewportSize({width,height:900});await page.evaluate(theme=>{document.documentElement.dataset.theme=theme;QP.navigate('dashboard');pushSignals();},theme);
    await page.locator('#contactConnectionFilter').selectOption('connected');
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'Contact metadata overflows');
    await page.screenshot({path:`.artifacts/contact-signals-${theme}-${width}.png`});
  }
  assert.equal(installRequests,0,'Embedded catalogue triggered a database download');
  assert.deepEqual(errors,[]);
  console.log('PASS contact location/ping: live updates preserve focus, pending/recent RTT, saved location, Tor privacy, advertised source, offline catalogue and responsive dark layouts');
} finally {await closeBrowserFixture(browser, server);}

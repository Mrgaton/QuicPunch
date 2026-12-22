import {launchBrowser, startPreviewServer, closeBrowserFixture, mapStatusMessage} from '../Fixtures/BrowserFixture.mjs';
import {mkdirSync} from 'node:fs';
import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready; browser = await launchBrowser();
  mkdirSync('.artifacts/connection-settings', {recursive:true});
  const page = await browser.newPage({viewport:{width:1920,height:1080}}), errors = [], calls = [];
  page.on('pageerror', error => errors.push(error.message));
  let port = 55222, rejectPort = false, releaseStart;
  let tor = {desiredEnabled:false,isStarted:false}, wan = {desiredEnabled:true,isStarted:true};
  const patch = status => {
    const routerPorts = status.directNetwork.routerPorts;
    return {...status, node:{...status.node,name:'Mi ordenador',networkType:'DynamicAddress',listenerPort:port,
      wanToken:'QP://'+('INVITACION-DE-PRUEBA-'.repeat(15)),torToken:tor.isStarted?'QP://TOR-PRUEBA':''},wan,tor,
      directNetwork:{...status.directNetwork, routerPorts:{...routerPorts, listenerPort:port,
        leases:routerPorts.leases.map(lease => lease.purpose === 'listener' ? {...lease, internalPort:port} : lease)}}};
  };
  await page.routeWebSocket('**/ws?*', socket => {
    const backend = socket.connectToServer(); socket.onMessage(message=>backend.send(message));
    backend.onMessage(message => socket.send(mapStatusMessage(message, patch)));
  });
  await page.route('**/api/wan-stop', route=>{calls.push('wan-stop');return route.fulfill({status:503,json:{error:'Prueba: no se pudo detener'}});});
  await page.route('**/api/tor-start', async route=>{
    calls.push('tor-start'); await new Promise(resolve=>releaseStart=resolve);
    tor={desiredEnabled:true,isStarted:false,bootstrapProgress:35};
    return route.fulfill({json:{success:true}});
  });
  await page.route('**/api/change-listener-port', route=>{
    calls.push('port');
    if(rejectPort) return route.fulfill({status:409,json:{error:'Puerto ocupado'}});
    port=route.request().postDataJSON().port;return route.fulfill({json:{success:true,port}});
  });
  await page.goto(url+'settings.html?section=connection');
  await page.waitForFunction(()=>QP.state.status&&QP.isWsConnected);
  await page.locator('#torConnectionCard .connection-icon img').evaluate(icon => icon.decode());
  assert.equal(await page.locator('#wanToggle,#torToggle').count(),0,'Duplicated service controls remain');
  assert.equal(await page.locator('#wanConnectionDetails').getAttribute('open'),null);
  assert.equal(await page.locator('#copyTorInline').isDisabled(),true);
  assert.equal(await page.locator('#torDiscoveryToggle').isDisabled(),true);
  const reputation = page.getByRole('switch', {name:'Bloqueo por reputación IP'});
  await page.locator('#wanConnectionDetails summary').press('Enter');
  assert.equal(await reputation.isChecked(),true);
  const saved = page.locator('#wanPreferencesFeedback').filter({hasText:'Ajuste guardado.'});
  await reputation.press('Space');
  await saved.waitFor();
  await page.waitForFunction(()=>!document.getElementById('reputationBlocking').hasAttribute('aria-disabled'));
  assert.equal(await reputation.evaluate(input => input === document.activeElement),true);
  await page.reload();
  await page.waitForFunction(()=>QP.state.status&&QP.isWsConnected);
  await page.locator('#wanConnectionDetails summary').click();
  assert.equal(await page.locator('#wanConnectionDetails').getByText('Búsqueda continua').count(),0);
  assert.equal(await reputation.isChecked(),false);
  await page.route('**/api/wan/preferences', route=>route.fulfill({status:503,json:{error:'No se pudo guardar'}}), {times:1});
  await reputation.click();
  await page.locator('#wanPreferencesFeedback').filter({hasText:'No se pudo guardar'}).waitFor();
  assert.equal(await reputation.isChecked(),false);
  await page.locator('#wanConnectionDetails summary').click();
  await page.evaluate(()=>Object.defineProperty(navigator,'clipboard',{configurable:true,value:{writeText:async()=>{throw Error('Clipboard unavailable');}}}));
  await page.locator('#copyWanInline').click();
  assert.equal(await page.locator('#wanTokenBox').isVisible(),true);
  await page.evaluate(async()=>{await refreshDashboard();});
  assert.equal(await page.evaluate(()=>getSelection().toString()),'QP://'+'INVITACION-DE-PRUEBA-'.repeat(15));
  await page.keyboard.press('Escape');
  await page.locator('#homeWanToggleBtn').click();
  await page.waitForFunction(()=>!document.getElementById('homeWanToggleBtn').disabled);
  assert.equal(await page.locator('#homeWanToggleBtn').getAttribute('aria-pressed'),'true','Failure changed confirmed state');
  await page.locator('#homeTorToggleBtn').click();
  assert.equal(await page.locator('#homeTorToggleBtn').isDisabled(),true);
  assert.equal(await page.locator('#torDiscoveryToggle').isDisabled(),true);
  releaseStart();
  await page.waitForFunction(()=>document.getElementById('homeTorServiceStatus').textContent.includes('35%'));
  assert.equal(await page.locator('#copyTorInline').isDisabled(),true);
  assert.equal(calls.filter(value=>value==='tor-start').length,1);
  tor={desiredEnabled:true,isStarted:false,lastError:'No se pudo iniciar Tor'};
  await page.evaluate(async()=>{await refreshDashboard();});
  assert.equal(await page.locator('#homeTorServiceStatus').getAttribute('data-state'),'error');
  assert.equal(await page.locator('#torErrorLogs').isVisible(),true);
  tor={desiredEnabled:false,isStarted:false}; await page.evaluate(async()=>{await refreshDashboard();});
  await page.locator('#wanConnectionDetails summary').click();
  await page.locator('#listenerPortInput').fill('60000');
  await page.evaluate(async()=>{await refreshDashboard();});
  assert.equal(await page.locator('#listenerPortInput').inputValue(),'60000','Status update discarded port draft');
  rejectPort=true;await page.locator('#applyPortBtn').click();
  await page.locator('#listenerPortFeedback').filter({hasText:'Puerto ocupado'}).waitFor();
  assert.equal(await page.locator('#listenerPortInput').inputValue(),'60000');
  rejectPort=false;await page.locator('#applyPortBtn').click();
  await page.locator('#listenerPortFeedback').filter({hasText:'cambiado a 60000'}).waitFor();
  assert.equal(port,60000);
  await page.locator('#listenerPortInput').fill('70000');await page.locator('#applyPortBtn').click();
  assert.equal(await page.locator('#listenerPortInput').getAttribute('aria-invalid'),'true');
  await page.locator('#discardPortBtn').click();
  assert.equal(await page.locator('#listenerPortInput').inputValue(),'60000');
  await page.locator('#wanConnectionDetails summary').click();
  await page.getByRole('button', {name:'Puertos del router'}).press('Enter');
  assert.equal(await page.locator('#routerPortsTitle').evaluate(title => title === document.activeElement),true);
  const mapping = page.locator('#routerPortsState');
  const modeSelect = page.getByLabel('Método de apertura');
  const saveMode = page.getByRole('button', {name:'Guardar método'});
  const retryMapping = page.getByRole('button', {name:'Reintentar apertura'});
  await mapping.filter({hasText:'Puerto de escucha mapeado'}).waitFor();
  assert.match(await page.locator('#routerPortsLeases').innerText(),/UDP local 60000 → externo 5021/);
  assert.match(await page.locator('#routerPortsPcp').innerText(),/Tiempo de espera agotado/);
  assert.equal(await retryMapping.isDisabled(),true);
  await modeSelect.selectOption('natpmp');
  await page.evaluate(async()=>{await refreshDashboard();});
  assert.equal(await modeSelect.inputValue(),'natpmp','Live status overwrote the router-port draft');
  await page.route('**/api/wan/router-ports', route=>route.fulfill({status:503,json:{error:'No se pudo guardar el método'}}), {times:1});
  await saveMode.click();
  await page.locator('#routerPortsFeedback').filter({hasText:'No se pudo guardar el método'}).waitFor();
  assert.equal(await modeSelect.inputValue(),'natpmp');
  await saveMode.click();
  await mapping.filter({hasText:'Puerto de escucha sin mapeo'}).waitFor();
  await retryMapping.click();
  await mapping.filter({hasText:'Puerto de escucha mapeado'}).waitFor();
  assert.match(await page.locator('#routerPortsLeases').innerText(),/Escucha · NAT-PMP/);
  await modeSelect.selectOption('disabled');
  await saveMode.click();
  await mapping.filter({hasText:'Apertura desactivada'}).waitFor();
  assert.equal(await page.locator('#routerPortsLeases').isVisible(),false);
  assert.equal(await retryMapping.isDisabled(),true);
  await modeSelect.selectOption('automatic');
  await saveMode.click();
  await mapping.filter({hasText:'Puerto de escucha mapeado'}).waitFor();
  await page.locator('.toast').evaluateAll(nodes=>nodes.forEach(node=>node.remove()));
  for(const width of [1920,1536,1280,1201,844,390,320]) {
    await page.setViewportSize({width,height:1080});await page.evaluate(()=>scrollTo(0,0));
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'Overflow at '+width);
    // Settings uses a single ordered list on desktop and phones.
    const direct = await page.locator('#wanConnectionCard').boundingBox();
    const torCard = await page.locator('#torConnectionCard').boundingBox();
    assert.ok(torCard.y >= direct.y + direct.height, 'Connection sections overlap at '+width);
    assert.equal(direct.x,torCard.x);
    assert.equal(direct.width,torCard.width);
    for(const id of ['homeWanToggleBtn','homeTorToggleBtn','copyWanInline','copyTorInline']) {
      const action = await page.locator('#'+id).boundingBox();
      assert.ok(action.width > 0 && action.x >= direct.x && action.x + action.width <= direct.x + direct.width,
        id+' must fit its section at '+width);
    }
    await page.screenshot({path:`.artifacts/connection-settings/connection-${width}.png`,fullPage:true});
    const transport = page.locator('.connection-transport > summary');
    const cards = page.locator('#wanConnectionCard, #torConnectionCard');
    const cardGeometry = () => cards.evaluateAll(nodes => nodes.map(el => {
      const {x, y, width} = el.getBoundingClientRect();
      return {x, y: Math.round(y + scrollY), width};
    }));
    const closedCards = await cardGeometry();
    await transport.click();
    const mode = page.locator('#torTransportMode');
    await mode.waitFor();
    const savedMode = await mode.inputValue();
    await mode.selectOption(savedMode === 'Direct' ? 'AutoCascade' : 'Direct');
    assert.match(await page.locator('#torTransportStatus').innerText(),/Guardado.*Pendiente/);
    await page.locator('#torTransportCompare summary').click();
    assert.equal(await page.locator('#torTransportDescriptions p').count(),4);
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
    await page.locator('#torTransportCompare summary').click();
    await page.locator('#torTransportCancel').click();
    assert.equal(await mode.inputValue(),savedMode);
    assert.ok(await mode.evaluate(el=>document.activeElement===el));
    assert.deepEqual(await cardGeometry(), closedCards, 'Opening the Tor method must leave the cards in place');
    await transport.click();
    for (const service of ['wan', 'tor']) {
      const trigger = page.locator(`[data-connection-code="${service}"]`);
      await trigger.press('Enter');
      await page.locator('#' + service + 'TokenBox').waitFor();
      assert.deepEqual(await cardGeometry(), closedCards, 'Opening a code must leave both cards in place');
      await page.keyboard.press('Escape');
      await page.locator('#connectionCodeDialog').waitFor({state:'hidden'});
      assert.ok(await trigger.evaluate(el => el === document.activeElement));
    }
    await page.locator('#wanConnectionDetails summary').click();
    await page.locator('#torConnectionDetails summary').click();
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'Expanded content overflows at '+width);
    await page.locator('#wanConnectionDetails summary').click();
    await page.locator('#torConnectionDetails summary').click();
  }
  assert.deepEqual(errors,[]);
  console.log('PASS connection settings: service changes, listener port, router mapping method and retry, and 320–1920px layouts');
} finally {await closeBrowserFixture(browser,server);}

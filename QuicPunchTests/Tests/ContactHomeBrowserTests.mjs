import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page=await browser.newPage({viewport:{width:1440,height:900}}),errors=[];
  page.on('pageerror',e=>errors.push(e.message));
  let resumeStartup;
  const startup = new Promise(resolve => { resumeStartup = resolve; });
  await page.route('**/app.js', async route => { await startup; await route.continue(); }, {times:1});
  await page.goto(url, {waitUntil:'commit'});
  try {
    await page.locator('#homeContacts[aria-busy=true] .contact-skeleton').waitFor();
    assert.equal(await page.locator('#contactSearchStatus').textContent(),'Cargando contactos…');
  } finally { resumeStartup(); }
  await page.waitForFunction(()=>QP.state.status&&QP.isWsConnected);
  assert.equal(await page.locator('#homeContacts').getAttribute('aria-busy'),'false');
  assert.equal(await page.locator('.contact-skeleton').count(),0);
  const hashes=Object.fromEntries(['first','second','third'].map((id,index)=>[id,Buffer.alloc(32,index+1).toString('base64')]));
  await page.evaluate(hashes=>{
    const peer=(id,extra)=>({id,certHash:hashes[id],canonicalId:'identity-'+id,name:'Mismo nombre',isSaved:true,isTrusted:true,isQuicConnected:false,networkType:'Static',...extra});
    window.homeSnapshot={...QP.state.status,tor:{desiredEnabled:true,isStarted:true},peers:[],discoveredPeers:[],savedPeers:[
      peer('first',{name:'Ana',lastConnectedUtc:'2026-10-16T12:00:00Z',lastUsedUtc:'2026-10-18T18:00:00Z',usageCount:9,locationIsHistorical:true,location:{status:'located',city:'Barcelona',country:'España',countryCode:'ES'}}),
      peer('second',{lastConnectedUtc:'2026-10-18T12:00:00Z',usageCount:2}),
      peer('third',{usageCount:0,isTor:true,location:{status:'located',city:'No mostrar esta ciudad'}})]};
    window.pushHome=()=>{QP.state.status=homeSnapshot;QP.emit('status_updated',homeSnapshot);};pushHome();
  },hashes);
  const card=id=>page.locator(`#homeContacts [data-contact-key="${hashes[id]}"]`);
  const keys=async()=>(await page.locator('#homeContacts .contact-card').evaluateAll(cards=>cards.map(c=>c.dataset.contactKey))).map(hash=>Object.keys(hashes).find(id=>hashes[id]===hash));
  assert.deepEqual(await keys(),['first','second','third']);
  assert.equal(await card('first').locator('.ci .country-flag').getAttribute('alt'),'España');
  assert.equal(await card('first').locator('.ci-avatar').getAttribute('data-user-presence'),'offline');
  assert.equal(await card('first').locator('.ci-avatar').evaluate(avatar=>getComputedStyle(avatar).outlineStyle),'none');
  assert.equal(await card('third').locator('.ci-avatar').evaluate(avatar=>getComputedStyle(avatar).outlineStyle),'solid');
  assert.equal(await card('third').locator('.contact-identity-network').textContent(),'Tor');
  assert.match(await card('third').locator('.ci').getAttribute('aria-description'),/Identidad Tor/);
  assert.doesNotMatch(await card('first').locator('.contact-location').getAttribute('title'),/Barcelona/);
  assert.match(await card('first').locator('.contact-location').getAttribute('title'),/última IP observada/);
  assert.match(await card('first').locator('.contact-last-used').textContent(),/Último uso/);
  assert.equal(await page.getByText('No mostrar esta ciudad').count(),0);
  const controls = id => page.locator(`#homeContactDetail[data-contact-key="${hashes[id]}"], #homeContacts .contact-card:not(:has(.contact-select))[data-contact-key="${hashes[id]}"]`);
  await card('second').getByRole('button', {name:'Seleccionar a Mismo nombre'}).press('Enter');
  await controls('second').getByRole('button', {name:'Ajustes de Mismo nombre'}).waitFor();
  await card('first').getByRole('button', {name:'Seleccionar a Ana'}).click();
  const settings = controls('first').getByRole('button',{name:'Ajustes de Ana'});
  const connect = controls('first').getByRole('button',{name:'Conectar: Ana',exact:true});
  assert.equal(await connect.isVisible(),true);
  assert.equal(await controls('first').getByRole('button',{name:'Llamar'}).count(),0);
  await settings.press('Enter');
  assert.equal(await settings.getAttribute('aria-expanded'),'true');
  const panel = controls('first').locator('.contact-settings');
  assert.equal(await panel.locator('.contact-connect,.contact-call').count(),0);
  const edit = panel.getByRole('button',{name:'Editar conexión'});
  await edit.press('Enter');
  await page.locator('#savedAddresses:focus').waitFor();
  assert.equal(await page.locator('#savedCertHash').inputValue(), hashes.first);
  await page.keyboard.press('Escape');
  await page.locator('#savedPeerModal').waitFor({state:'hidden'});
  assert.ok(await edit.evaluate(button => button === document.activeElement));
  const auto = controls('first').getByRole('switch',{name:'Conexión automática'});
  const continuous = controls('first').getByRole('switch',{name:'Búsqueda continua por WAN'});
  const administrator = controls('first').getByRole('switch',{name:'Administrador'});
  assert.equal(await continuous.isDisabled(),true);
  await page.evaluate(() => {
    window.contactRequests = [];
    window.previousContactApi = QP.api;
    window.previousContactStatus = QP.getStatus;
    QP.getStatus = async () => { pushHome(); return homeSnapshot; };
    QP.api = async (path, options) => {
      if (!['/api/toggle-saved-peer-autoconnect','/api/peer/profile','/api/connect-saved-peer'].includes(path))
        return previousContactApi(path, options);
      const {certHash, ...changes} = JSON.parse(options.body);
      contactRequests.push({path, certHash, ...changes});
      Object.assign(homeSnapshot.savedPeers.find(peer => peer.certHash === certHash), changes);
      return {success:true};
    };
  });
  await auto.press('Space');
  await page.waitForFunction(()=>document.querySelector('.contact-settings:not([hidden]) input[type=checkbox]').checked);
  await continuous.press('Space');
  await page.waitForFunction(()=>contactRequests.length === 2);
  await administrator.press('Space');
  const confirmation = page.getByRole('dialog',{name:/^Hacer administrador a /});
  await confirmation.getByRole('button',{name:'Cancelar',exact:true}).click();
  await controls('first').locator('.contact-setting input[id^="contact-setting-administrator-"]:not([aria-disabled])').waitFor();
  assert.equal(await administrator.isChecked(),false);
  assert.equal(await page.evaluate(()=>contactRequests.length),2);
  await administrator.press('Space');
  // Sin verificación hay que pedirlo aparte y asumirlo antes de que el botón se active.
  await confirmation.getByRole('button',{name:'Prefiero no usar verificación'}).click();
  const unprotected = confirmation.getByRole('button',{name:'Conceder sin verificación'});
  assert.ok(await unprotected.isDisabled());
  await confirmation.getByRole('checkbox').check();
  await unprotected.click();
  await connect.click();
  await page.waitForFunction(()=>contactRequests.length === 4);
  assert.deepEqual(await page.evaluate(()=>contactRequests),[
    {path:'/api/toggle-saved-peer-autoconnect',certHash:hashes.first,autoConnect:true},
    {path:'/api/toggle-saved-peer-autoconnect',certHash:hashes.first,autoConnect:true,continuousWanSearch:true},
    {path:'/api/peer/profile',certHash:hashes.first,profile:'administrator'},
    {path:'/api/connect-saved-peer',certHash:hashes.first}
  ]);
  assert.equal(await administrator.isChecked(),true);
  await administrator.press('Escape');
  assert.equal(await settings.getAttribute('aria-expanded'),'false');
  assert.ok(await settings.evaluate(button=>button === document.activeElement));
  await card('third').locator('.contact-select').click();
  await controls('third').getByRole('button',{name:/^Ajustes de /}).click();
  assert.equal(await controls('third').getByRole('switch',{name:'Búsqueda continua por WAN'}).count(),0);
  await controls('third').getByText('Dirección Tor y puertos').waitFor();
  const remove = controls('third').getByRole('button',{name:'Eliminar contacto'});
  const deleteDialog = page.getByRole('dialog',{name:'¿Eliminar el contacto guardado?'});
  await page.evaluate(() => {
    const api = QP.api;
    window.removals = [];
    QP.api = async (path,options) => {
      if (path !== '/api/saved-peer-delete') return api(path,options);
      const {certHash} = JSON.parse(options.body);
      removals.push(certHash);
      homeSnapshot.savedPeers = homeSnapshot.savedPeers.filter(item => item.certHash !== certHash);
      return {success:true,removed:true};
    };
  });
  await remove.click();
  assert.match(await deleteDialog.textContent(), /Mismo nombre.*Tor/);
  await deleteDialog.getByRole('button',{name:'Cancelar'}).click();
  await deleteDialog.waitFor({state:'hidden'});
  assert.deepEqual(await page.evaluate(()=>removals),[]);
  const original = await page.evaluate(()=>homeSnapshot.savedPeers);
  await remove.click();
  await deleteDialog.getByRole('button',{name:'Eliminar contacto'}).click();
  await card('third').waitFor({state:'detached'});
  assert.deepEqual(await page.evaluate(()=>removals),[hashes.third]);
  assert.deepEqual(await keys(),['first','second']);
  await page.evaluate(saved=>{homeSnapshot.savedPeers=saved;pushHome();},original);
  await page.evaluate(() => { QP.api = previousContactApi; QP.getStatus = previousContactStatus; });
  await page.locator('.contact-options > summary').click();
  await page.locator('#contactSort').selectOption('usage');assert.deepEqual(await keys(),['first','second','third']);
  await page.locator('#contactSort').selectOption('name');assert.equal((await keys())[0],'first');
  await page.waitForFunction(()=>[...document.querySelectorAll('#homeContacts .ci')].every(mark=>!mark.hasAttribute('aria-busy')));
  const identityStyle = id => card(id).locator('.ci').evaluate(node => JSON.stringify([node.dataset.edge,node.dataset.pattern,node.getAttribute('style')]));
  assert.notEqual(await identityStyle('second'),await identityStyle('third'));
  await page.locator('#contactSearch').fill('Ana');assert.deepEqual(await keys(),['first']);
  await page.locator('#contactSearch').fill('');
  const codeTrigger = page.locator('#contactCodeTrigger');
  await codeTrigger.click();
  assert.equal(await page.locator('#addContactDialog').evaluate(d=>d.open),true);
  assert.equal(await page.locator('#tokenInput').evaluate(e=>e===document.activeElement),true);
  assert.equal(await page.locator('#shareInvitationBtn').count(),0);
  await page.locator('#connectTokenBtn').click();assert.match(await page.locator('#connectFeedback').textContent(),/Pega una invitación/);
  await page.locator('#tokenInput').fill('invitation-invalid');await page.locator('#connectTokenBtn').click();
  await page.waitForFunction(()=>document.querySelector('#tokenInput').getAttribute('aria-invalid')==='true'&&!document.querySelector('#connectTokenBtn').disabled);
  assert.ok(await page.locator('#connectFeedback').textContent());
  await page.keyboard.press('Escape');
  await page.locator('#contactCodeTrigger:focus').waitFor();
  assert.equal(await page.locator('#homeWanToggleBtn').isVisible(),false);
  await page.getByRole('link',{name:'Configurar conexión',exact:true}).click();
  await page.locator('#homeWanToggleBtn').waitFor({state:'visible'});
  await page.evaluate(()=>{QP.navigate('dashboard');pushHome();});
  await page.locator('.toast').evaluateAll(nodes=>nodes.forEach(node=>node.remove()));
  for(const width of [2560,1440,768,390,320]) {
    await page.setViewportSize({width,height:900});
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'Home overflow at '+width);
    if (width <= 390) {
      const [identity, location, activity] = await Promise.all(
        ['.ci', '.contact-location', '.contact-last-used']
          .map(selector=>card('first').locator(selector).boundingBox())
      );
      assert.ok(location.x >= identity.x && location.x + location.width <= identity.x + identity.width,
        'Country flag should sit inside the identity at '+width);
      assert.ok(activity.y >= identity.y && activity.y + activity.height <= identity.y + identity.height,
        'Last use should sit inside the identity at '+width);
      assert.equal(await card('first').locator('.contact-card-connection').count(), 0);
      await settings.click();
      assert.ok(await continuous.isVisible());
      assert.ok(await controls('first').locator('.contact-settings').evaluate(panel => panel.scrollWidth <= panel.clientWidth));
      await settings.click();
    }
    await page.screenshot({path:'.artifacts/contact-home-'+width+'.png',fullPage:true});
    await codeTrigger.click();
    if (width === 390) {
      await page.fill('#tokenInput','');
      await page.focus('#closeAddContact');
      await page.keyboard.type('ab');
      await page.focus('#closeAddContact');
      await page.keyboard.press('Backspace');
      assert.equal(await page.inputValue('#tokenInput'),'a','Losing focus swallowed typing or backspace');
      await page.fill('#tokenInput','');
    }
    assert.ok(await page.locator('#addContactDialog').evaluate(d=>d.scrollWidth<=d.clientWidth),'Invitation overflow at '+width);
    await page.screenshot({path:'.artifacts/contact-invitation-'+width+'.png'});
    await page.locator('#closeAddContact').click();
  }
  await page.reload();await page.waitForFunction(()=>QP.state.status);assert.equal(await page.locator('#contactSort').inputValue(),'name');
  assert.deepEqual(errors,[]);
  console.log('PASS contact home: per-contact connection and permissions, persisted sorting, history/location, identity, search, invitation focus and 320–2560px layouts');
} finally {await closeBrowserFixture(browser, server);}

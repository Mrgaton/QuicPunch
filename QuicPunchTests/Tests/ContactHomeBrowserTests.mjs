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
  assert.equal(await connect.isVisible(),false);
  await settings.press('Enter');
  assert.equal(await settings.getAttribute('aria-expanded'),'true');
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
  const confirmation = page.getByRole('dialog',{name:'Conceder acceso de administrador'});
  await confirmation.getByRole('button',{name:'Cancelar',exact:true}).click();
  await controls('first').locator('.contact-setting input[id^="contact-setting-administrator-"]:not([aria-disabled])').waitFor();
  assert.equal(await administrator.isChecked(),false);
  assert.equal(await page.evaluate(()=>contactRequests.length),2);
  await administrator.press('Space');
  await confirmation.getByRole('button',{name:'Conceder acceso',exact:true}).click();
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
  await controls('third').getByRole('button',{name:/^Ajustes de /}).click();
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
  const openCode = async action => {
    await codeTrigger.click();
    await action.click();
  };
  const add = page.locator('[data-focus-connect]');
  const share = page.locator('#openShareInvitation');
  await openCode(add);
  assert.equal(await page.locator('#addContactDialog').evaluate(d=>d.open),true);
  assert.equal(await page.locator('#tokenInput').evaluate(e=>e===document.activeElement),true);
  assert.equal(await page.locator('#shareInvitationBtn').isVisible(),false);
  await page.keyboard.press('Escape');
  await openCode(share);
  assert.equal(await page.locator('#tokenInput').isVisible(),false);
  await page.evaluate(()=>Object.defineProperty(navigator,'clipboard',{configurable:true,value:{writeText:async()=>{}}}));
  const copyButton = page.locator('#shareInvitationBtn');
  await copyButton.click();
  await page.locator('#invitationHint').filter({hasText:'Invitación copiada'}).waitFor();
  assert.equal(await copyButton.locator('use').getAttribute('href'),'#ui-icon-check');
  assert.equal(await page.locator('.toast').filter({hasText:'Copiado al portapapeles'}).count(),0);
  await page.evaluate(()=>pushHome());
  assert.match(await page.locator('#invitationHint').textContent(),/Invitación copiada/);
  await page.keyboard.press('Escape');
  await openCode(share);
  assert.equal(await copyButton.locator('use').getAttribute('href'),'#ui-icon-copy');
  await page.evaluate(()=>Object.defineProperty(navigator,'clipboard',{configurable:true,value:{writeText:async()=>{throw new Error('Clipboard denied for fixture');}}}));
  await page.locator('#shareInvitationBtn').click();
  assert.equal(await page.locator('#invitationManualCopy').isVisible(),true);
  assert.match(await page.locator('#invitationCopyValue').inputValue(),/^QP:\/\//);
  await page.keyboard.press('Escape');
  await openCode(add);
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
    await openCode(add);
    assert.ok(await page.locator('#addContactDialog').evaluate(d=>d.scrollWidth<=d.clientWidth),'Invitation overflow at '+width);
    await page.screenshot({path:'.artifacts/contact-invitation-'+width+'.png'});
    await page.locator('#closeAddContact').click();
    if (width === 390 || width === 320) {
      await openCode(share);
      const profile = page.locator('#invitationProfile .identity-mark');
      await profile.click();
      const identity = page.locator('.identity-dialog[open]');
      const fingerprint = identity.locator('.identity-fingerprint');
      assert.equal((await fingerprint.textContent()).replaceAll(' ',''), 'A7'.repeat(32));
      assert.deepEqual(await fingerprint.locator('span').evaluateAll(groups =>
        [...new Set(groups.map(group => group.offsetTop))].map(top => groups.filter(group => group.offsetTop === top).length)
      ), [4,4,4,4]);
      assert.ok(await fingerprint.evaluate(node => node.scrollWidth <= node.clientWidth));
      await page.screenshot({path:'.artifacts/contact-fingerprint-'+width+'.png'});
      await identity.getByRole('button',{name:'Cerrar',exact:true}).click();
      assert.ok(await profile.evaluate(node => node === document.activeElement));
      await page.screenshot({path:'.artifacts/contact-my-code-'+width+'.png'});
      await page.locator('#closeAddContact').click();
    }
  }
  await page.evaluate(() => {
    homeSnapshot.node = {...homeSnapshot.node, torToken:'PREVIEW-TOR'};
    homeSnapshot.wan = {...homeSnapshot.wan, isStarted:false, desiredEnabled:false};
    pushHome();
  });
  await openCode(share);
  await page.locator('#invitationProfile').getByText('Mi perfil Tor').click();
  assert.equal((await page.locator('.identity-fingerprint').textContent()).replaceAll(' ',''), 'B8'.repeat(32));
  await page.locator('.identity-dialog').getByRole('button',{name:'Cerrar',exact:true}).click();
  await page.locator('#shareInvitationBtn').click();
  assert.equal(await page.locator('#invitationCopyValue').inputValue(), 'QP://PREVIEW-TOR');
  await page.locator('#closeAddContact').click();
  await page.reload();await page.waitForFunction(()=>QP.state.status);assert.equal(await page.locator('#contactSort').inputValue(),'name');
  assert.deepEqual(errors,[]);
  console.log('PASS contact home: per-contact connection and permissions, persisted sorting, history/location, identity, search, invitation focus and 320–2560px layouts');
} finally {await closeBrowserFixture(browser, server);}

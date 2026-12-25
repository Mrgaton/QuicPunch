import {launchBrowser,startPreviewServer,closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
import assert from 'node:assert/strict';
import {readFile,mkdir,writeFile} from 'node:fs/promises';
import {resolve,extname} from 'node:path';
import {createServer} from 'node:http';
import {createHash,generateKeyPairSync,sign} from 'node:crypto';
const server=startPreviewServer(),output=resolve('.artifacts/design-fixes-2026-11-06');let browser,downloads;
const passed=[];const ok=name=>{passed.push(name);console.log('OK',name);};
try{
 await mkdir(output,{recursive:true});const url=await server.ready;browser=await launchBrowser();const page=await browser.newPage({viewport:{width:1440,height:900}}),errors=[];
 page.on('pageerror',e=>errors.push(e.message));
 await page.goto(url+'settings.html?section=contacts');const adminSwitch=page.locator('#savedPeersBody').getByRole('switch',{name:/Administrador/}).first();await adminSwitch.waitFor();
 assert.ok(await page.locator('#tab-saved-peers').isVisible());
 assert.ok(await page.locator('#tab-saved-peers').evaluate(e=>e.getBoundingClientRect().top<600));ok('16: Guardados aparece primero');
 await page.locator('#savedPeersBody .peer-permissions summary').first().click();const permission=page.locator('#savedPeersBody > li').first().getByRole('checkbox',{name:'Llamadas',exact:true});await permission.focus();
 await page.evaluate(()=>{window.auditFocused=document.activeElement;const s=structuredClone(QP.state.status);s.savedPeers[0].name+=' actualizado';QP.emit('status_updated',s);});
 assert.ok(await page.evaluate(()=>auditFocused===document.activeElement&&auditFocused.isConnected));assert.ok(await page.locator('#savedPeersBody .peer-permissions').first().evaluate(e=>e.open));ok('03: permisos conservan apertura y foco al actualizar datos');
 const profiles=[];await page.route('**/api/peer/profile',r=>{profiles.push(r.request().postDataJSON().profile);return r.fulfill({json:{success:true}});});
 const adminDialog=page.getByRole('dialog',{name:/^Hacer administrador a /});
 await adminSwitch.focus();await page.keyboard.press('Space');await adminDialog.waitFor();assert.equal(profiles.length,0);assert.equal(await adminSwitch.isChecked(),false);
 assert.match(await adminDialog.textContent(),/ratón y el teclado.*discos.*carpetas y archivos/);
 // El foco cae en la opción protegida; sin verificación hay que abrirlo aparte y aceptarlo.
 assert.ok(await adminDialog.getByRole('button',{name:'Configurar y conceder'}).evaluate(button=>document.activeElement===button));
 assert.equal(await adminDialog.getByRole('button',{name:'Conceder sin verificación'}).count(),0);await page.keyboard.press('Escape');
 await adminDialog.waitFor({state:'hidden'});assert.equal(profiles.length,0);
 assert.ok(await adminSwitch.evaluate(control=>document.activeElement===control));
 await adminSwitch.click();
 const pending=()=>page.waitForResponse(response=>new URL(response.url()).pathname==='/api/peer/profile'&&response.request().method()==='POST');
 await adminDialog.getByRole('button',{name:'Prefiero no usar verificación'}).click();await adminDialog.getByRole('checkbox').check();
 await Promise.all([pending(),adminDialog.getByRole('button',{name:'Conceder sin verificación'}).click()]);
 await page.waitForFunction(()=>!document.querySelector('#savedPeersBody [role="switch"]').hasAttribute('aria-disabled'));
 assert.deepEqual(profiles,['administrator']);
 await page.evaluate(()=>{const s=structuredClone(QP.state.status);s.savedPeers[0].profile='administrator';QP.emit('status_updated',s);});
 assert.equal(await adminSwitch.isChecked(),true);assert.ok(await permission.isDisabled());
 await Promise.all([pending(),adminSwitch.click()]);assert.deepEqual(profiles,['administrator','friend']);
 assert.equal(await adminDialog.isVisible(),false);ok('14: alcance previo, cancelar, conceder y revocar');
 await page.locator('#savedPeersBody').getByRole('button',{name:'Eliminar',exact:true}).first().click();
 const deleteDialog=page.getByRole('dialog',{name:'¿Eliminar el contacto guardado?'});
 await deleteDialog.getByRole('button',{name:'Cancelar'}).click();
 await deleteDialog.waitFor({state:'hidden'});ok('11: confirmación de eliminación en español');
 let broken=true;await page.route('**/api/profile',r=>r.fulfill(broken?{status:503,json:{error:'Servicio no disponible'}}:{json:{customName:'Ana',displayName:'Ana',deviceName:'Portátil'}}));
 await page.goto(url+'settings.html');await page.locator('#profileRetry').waitFor();broken=false;await page.locator('#profileRetry').click();await page.waitForFunction(()=>!document.getElementById('profileDisplayName').disabled);assert.equal(await page.locator('#profileDisplayName').inputValue(),'Ana');ok('09: reintentar perfil sin recargar');
 await page.locator('#settings-tab-connection').click();await page.evaluate(()=>{const s=structuredClone(QP.state.status);s.wan.lastError='Error de prueba';QP.emit('status_updated',s);});await page.locator('#wanErrorLogs').focus();await page.keyboard.press('Enter');assert.ok(await page.locator('#logs').isVisible());assert.equal(await page.locator('#settingsCategory').inputValue(),'diagnostics');ok('10: error abre categoría y pestaña de registro por teclado');
 const share={id:'audit-share',name:'Documentos',root:'C:\\Demo',writable:true,allowDelete:true};
 await page.route('**/api/virtual-disk/operation',r=>r.fulfill({json:r.request().postDataJSON().request.operation==='shares'?{success:true,shares:[share],canExplore:true}:{success:true,entries:[{name:'Carpeta',path:'Carpeta',directory:true}],more:false}}));
 await page.goto(url+'virtual-disk.html');await page.locator('.disk-share .disk-name').first().click();await page.locator('#diskPath').fill('borrador/sin/guardar');await page.locator('#diskRefresh').focus();await page.waitForTimeout(5400);assert.equal(await page.locator('#diskPath').inputValue(),'borrador/sin/guardar');ok('01: ruta conserva borrador tras sondeo y pérdida de foco');
 for (const [buttonId, inputId] of [['diskUploadLabel', 'diskUpload'], ['diskFolderUploadLabel', 'diskFolderUpload']]) {
   const uploadButton = page.locator('#' + buttonId);
   await uploadButton.waitFor();
   const [picker] = await Promise.all([page.waitForEvent('filechooser'), uploadButton.press('Enter')]);
   assert.equal(await picker.element().getAttribute('id'), inputId);
   if (inputId === 'diskUpload') await picker.setFiles([]);
 }
 ok('02: ambos selectores de archivos se abren con teclado');
 const voice=await readFile('QuicNet.Shared/wwwroot/voice.js','utf8');await page.route('**/voice.js',r=>r.fulfill({contentType:'application/javascript',body:voice.replace(/\}\)\(\);\s*$/,`window.auditVoice=()=>{const base=QP.state.status;voiceStatus={...base,activeVoiceCalls:[{peerId:base.peers[0].id,peerName:base.peers[0].name}]};voiceState={isMuted:false,isDeafened:false,masterVolume:1,captureRunning:false,playbackRunning:false,backendName:'Fixture',activeCalls:voiceStatus.activeVoiceCalls.map(c=>({...c,volume:1,muted:false,screenShareAllowed:true}))};renderVoice();};})();`)}));
 for(const viewport of [{width:844,height:390},{width:667,height:375},{width:320,height:568}]){await page.setViewportSize(viewport);await page.goto(url+'call.html');await page.waitForFunction(()=>QP.state.status);await page.evaluate(()=>auditVoice());const reachable=await page.locator('#voiceLeaveBtn').evaluate(e=>{const b=e.getBoundingClientRect();return !e.disabled&&b.top>=0&&b.bottom<=innerHeight&&e.contains(document.elementFromPoint(b.x+b.width/2,b.y+b.height/2));});assert.ok(reachable,'Colgar inaccesible a '+viewport.width);await page.screenshot({path:resolve(output,'call-'+viewport.width+'.png')});}ok('05: colgar visible y sin obstáculos en tres ventanas');
 await page.locator('#voiceScreenSettingsBtn').click();await page.locator('#mediaAudioTab').click();assert.ok(await page.locator('#masterVolumeSlider').evaluate(e=>e.getBoundingClientRect().height>=44));ok('18: volumen con objetivo táctil de 44 px');
 await page.locator('#mediaVideoTab').click();assert.ok(await page.locator('#screenResolutionSelect').isVisible());assert.ok(await page.locator('#screenCodecOptions').isVisible());assert.equal(await page.locator('.call-settings details').count(),0);assert.ok(await page.evaluate(()=>!!(document.getElementById('screenResolutionSelect').compareDocumentPosition(document.getElementById('screenCodecOptions'))&Node.DOCUMENT_POSITION_FOLLOWING)));ok('19: calidad primero y códecs debajo, sin desplegables');await page.keyboard.press('Escape');
 await page.setViewportSize({width:390,height:844});await page.goto(url);const contactSettings=page.locator('.contact-settings-toggle').first();await contactSettings.waitFor();assert.ok(await contactSettings.evaluate(e=>e.getBoundingClientRect().bottom<innerHeight-70));ok('15: primeros ajustes de contacto visibles sin desplazamiento');
 await page.locator('#navMore').click();await page.locator('#mobileToolsDialog').getByRole('link',{name:'Prueba de velocidad'}).click();assert.ok(await page.locator('#view-speedtest').isVisible());ok('17: herramientas accesibles desde navegación móvil');
 await page.goto(url+'chat.html?peer=00000000-0000-0000-0000-000000000001');await page.locator('#messageInput:not([disabled])').waitFor();assert.equal(await page.locator('#messageInput').getAttribute('aria-expanded'),null);ok('12: textarea sin estado ARIA incompatible');
 assert.ok(await page.getByRole('heading',{level:1,name:'Mensajes'}).count());assert.equal(await page.locator('th:empty').count(),0);assert.equal(await page.locator('article[role=listitem]').count(),0);assert.equal(await page.locator('#diskFiles').getAttribute('role'),'region');assert.ok(await page.locator('aside.nav-wrap').getAttribute('aria-label'));assert.ok(await page.locator('aside.dm-pane').getAttribute('aria-label'));assert.ok(await page.locator('aside.settings-sidebar').getAttribute('aria-label'));ok('13: encabezado, regiones, tablas y listas con semántica válida');
 const wp=await browser.newPage();let state={local:{name:'Mi equipo',token:'Ejemplo'},peers:[{peerId:'demo',name:'Ana',connected:true,inRoom:true,role:'Viewer'}],room:{roomId:'demo-room',name:'Sala',isOwner:true,myRole:'Owner',media:null}};
 await wp.route('**/watch/api/status',r=>r.fulfill({json:state}));await wp.routeWebSocket(/\/watch\/ws/,()=>{});await wp.route('**/watch/api/permission',r=>r.fulfill({status:403,json:{success:false,error:'No se pudo guardar'}}));await wp.goto(url+'watch/');await wp.locator('.role-select').selectOption('Controller');await wp.locator('#toast').filter({hasText:'No se pudo guardar'}).waitFor();assert.equal(await wp.locator('.role-select').inputValue(),'Viewer');await wp.waitForTimeout(4100);assert.equal(await wp.locator('.role-select').inputValue(),'Viewer');ok('04: rol rechazado vuelve al valor confirmado');
 // Use ephemeral signing keys for the v2 feeds served by the fixture.
 const rsa=generateKeyPairSync('rsa',{modulusLength:2048}),pq=generateKeyPairSync('ml-dsa-65');
 const anchor=pq.publicKey.export({type:'spki',format:'der'}).toString('base64');
 const digest=createHash('sha3-384').update('design audit fixture').digest('hex');
 let fail=true,partial=false;
 downloads=createServer(async(req,res)=>{
   const path=new URL(req.url,'http://localhost').pathname.slice(1);
   res.setHeader('Content-Type',({'.css':'text/css','.js':'text/javascript','.html':'text/html'})[extname(path||'index.html')]||'text/plain');
   if(path==='release-public.pem')return res.end(rsa.publicKey.export({type:'spki',format:'pem'}));
   if(path==='latest-v2.json'||path==='latest-v2-beta.json'){
     const channel=path==='latest-v2.json'?'stable':'beta';
     if(fail||(partial&&channel==='beta')){res.writeHead(503);return res.end('Unavailable');}
     const payload=Buffer.from(JSON.stringify({
       schema:1,channel,version:'1.0.0',build:1,signaturePolicy:'rsa+mldsa65-v2',
       artifacts:{'win-x64':{compressed:{size:123,sha3_384:digest},size:456,sha3_384:digest}}
     }));
     return res.end(JSON.stringify({
       payload:payload.toString('base64'),
       signature:sign('sha256',payload,rsa.privateKey).toString('base64'),
       mlDsa65:sign(null,payload,pq.privateKey).toString('base64')
     }));
   }
   try{
     let data=await readFile(resolve('scripts/download-page',path||'index.html'));
     if(!path||path.endsWith('.html'))data=data.toString().replaceAll('__ASSET_PREFIX__','.');
     if(path==='download.js')data=data.toString().replace('__RELEASE_MLDSA65__',anchor);
     res.end(data);
   }catch{res.writeHead(404);res.end('Not found');}
 });await new Promise(r=>downloads.listen(0,'127.0.0.1',r));
 const dp=await browser.newPage({viewport:{width:390,height:844}});await dp.goto('http://127.0.0.1:'+downloads.address().port);await dp.locator('#retry').waitFor();assert.match(await dp.locator('#release').innerText(),/No se pudo comprobar/);assert.equal(await dp.locator('#status').evaluate(e=>getComputedStyle(e).color),'rgb(255, 167, 179)');ok('08: texto de error con contraste corregido');await dp.locator('#platform').selectOption('win-x64');fail=false;partial=true;await dp.locator('#retry').click();await dp.locator('#status').filter({hasText:'Consulta incompleta'}).waitFor();assert.ok(await dp.locator('#download').isEnabled());partial=false;await dp.locator('#retry').click();await dp.waitForFunction(()=>document.getElementById('retry').hidden&&!document.getElementById('download').disabled);assert.ok(await dp.locator('#download').isEnabled());ok('07: error 503 y consulta parcial recuperables');
 assert.ok(await dp.locator('#windowsHelp').isVisible());await dp.locator('#platform').selectOption('android-arm64');assert.ok(await dp.locator('#androidHelp').isVisible());assert.equal(await dp.getByRole('link',{name:'Publicar actualizaciones'}).isVisible(),false);ok('20: instrucciones de instalación por plataforma');
 assert.deepEqual(errors,[]);await writeFile(resolve(output,'regressions.json'),JSON.stringify(passed,null,2));
}finally{if(downloads)await new Promise(r=>downloads.close(r));await closeBrowserFixture(browser,server);}

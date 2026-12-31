import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
import {fileURLToPath} from 'node:url';
import {mkdirSync, writeFileSync} from 'node:fs';
import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
 const url = await server.ready;
 browser = await launchBrowser();
 const page = await browser.newPage({viewport:{width:1280,height:900}}), errors=[], operations=[];
 page.on('pageerror',e=>errors.push(e.message));
 let administrator=true, granted=false, revoked=false, slowWrite=false, failWrite=false;
 let automaticPermission;
 const connectedPeers = [], mounts = [];
 let delayedRefresh;
 let removalBusy = true;
 await page.route('**/api/permissions/contact',async route=>{
   const body=route.request().postDataJSON();
   if(body.action)automaticPermission=body;
   await route.fulfill({json:{success:true,items:[{id:'disk.connect',effect:automaticPermission?.effect||'ask'}]}});
 });
 const share={id:'00000000-0000-0000-0000-000000000123',name:'Documentos <img src=x>',recipient:'test',root:'C:\\Documentos',writable:true,allowDelete:false};
 await page.route('**/api/virtual-disk/**',async route=>{
   const req=route.request(), body=req.postDataJSON() || {}, operation=body.request?.operation; operations.push(body);
   let result={success:true};
   const endpoint = new URL(req.url()).pathname.split('/').pop();
   if(endpoint==='mounts')result={autoSupported:true,connectedPeers,mounts};
   else if(endpoint==='connect'){connectedPeers.push(body.peerId);result.code='Connected';}
   else if(endpoint==='mount'){
     mounts.push({peerId:body.peerId,shareId:body.shareId,name:'Proyectos',drive:mounts.length?'Y:':'Z:',active:true});
     result.code='Mounted';
   }
   else if(endpoint==='automount')mounts.find(m=>m.peerId===body.peerId && m.shareId===body.shareId).automatic=body.enabled;
   else if(endpoint==='unmount'){
     const index=mounts.findIndex(m=>m.peerId===body.peerId && m.shareId===body.shareId);
     if(removalBusy){
       removalBusy=false;
       result={success:false,code:'RemovalPending',error:'Acceso revocado. Desmontaje pendiente.'};
       Object.assign(mounts[index],{active:false,automatic:false,drive:null,removalPending:true,problem:result.error});
     } else if(index>=0) mounts.splice(index,1);
   }
   else if(operation==='shares' && body.peerId){
     const writable = body.peerId===connectedPeers[1];
     const delay = delayedRefresh;
     if (delay && writable) await delay.promise;
     result={success:true,shares:[{id:share.id,name:delay && !writable?'Proyecto nuevo':'Proyectos',writable}]};
   }
   else if(operation==='shares')result={success:true,canExplore:administrator,shares:granted&&!revoked?[share]:[]};
   else if(operation==='explore') result={success:true,canExplore:true,version:'usb123',entries:body.request.path?[{name:'Proyecto',path:'C:\\Documentos\\Proyecto',directory:true},{name:'Nota local.txt',path:'C:\\Nota local.txt',directory:false}]:[{name:'C:\\',path:'C:\\',directory:true}]};
   else if(operation==='grant'){granted=true;share.recipient=body.request.recipient;result={success:true,shares:[share]};}
   else if(operation==='update-grant'){Object.assign(share, {writable:body.request.writable,allowDelete:body.request.allowDelete,expiresUtc:body.request.expiresUtc});}
   else if(operation==='outbox' || operation==='deposit-inbox'){granted=true;share.recipient=body.request.recipient;share.writable=share.uploadOnly=operation==='deposit-inbox';result={success:true,shares:[share]};}
   else if(operation==='list')result={success:true,entries:[{name:'Nota <script>alert(1)</script>.txt',path:'nota.txt',directory:false},{name:'Fotos',path:'Fotos',directory:true}]};
   else if(operation==='begin-write')result={success:true,transferId:'00000000-0000-0000-0000-000000000456'};
   else if(operation==='commit')result={success:true,version:'verified'};
   else if(operation==='revoke'){revoked=true;}
   if (operation==='write' && slowWrite) await new Promise(resolve=>setTimeout(resolve,400));
   if (operation==='write' && failWrite) result={success:false,code:'Denied',error:'Permiso revocado durante el envío'};
   if (new URL(req.url()).pathname.endsWith('/pick-folder')) result={success:true,nativePath:'content://documents/tree/primary%3ATest'};
   await route.fulfill({contentType:'application/json',body:JSON.stringify(result)});
 });
 await page.goto(url); await page.waitForFunction(()=>window.QP?.state.status);
 await page.getByRole('link',{name:'Disco virtual'}).click();
 assert.equal(await page.locator('#diskQuickPanel').isVisible(),false);
 await page.locator('#diskExplore').click();
 await page.getByRole('button',{name:'C:\\',exact:true}).click();
 await page.waitForFunction(()=>document.getElementById('diskPath').value==='C:\\');
 assert.equal(await page.locator('#diskPath').inputValue(),'C:\\');
 await page.getByRole('button',{name:'Elegir archivo',exact:true}).click();
 await page.click('#diskGrantRecipientChoose');
 await page.locator('.peer-picker input').fill('ana');
 await page.locator('.peer-picker input').press('Enter');
 assert.ok(await page.inputValue('#diskGrantRecipient'));
 await page.locator('#diskGrant').click();
 await page.waitForFunction(()=>document.getElementById('diskStatus').textContent.includes('Archivo compartido'));
 assert.ok(operations.some(o=>o.request?.operation==='grant-file' && o.request.path==='C:\\Nota local.txt' && !o.request.writable));
 await page.locator('#diskExplore').click();
 await page.getByRole('button',{name:'C:\\',exact:true}).click();
 // Local sharing requires an explicit recipient before the grant can be submitted.
 await page.locator('#diskGrantRecipient').selectOption({index:1});
 await page.locator('#diskPermission').selectOption('write');
 await page.locator('#diskGrant').click();
 await page.getByRole('button',{name:'Compartir unidad',exact:true}).click();
 await page.getByRole('button',{name:/Documentos <img/}).click();
 assert.equal(await page.locator('#diskFiles script').count(),0,'Untrusted filename executed markup');
 assert.equal(await page.locator('#diskShares img').count(),0,'Untrusted share name created markup');
 await page.getByRole('link',{name:'Descargar',exact:true}).waitFor();
 assert.equal(await page.getByRole('link',{name:'Descargar',exact:true}).count(),1);
 await page.locator('#diskUpload').setInputFiles({name:'upload.txt',mimeType:'text/plain',buffer:Buffer.from('file contents')});
 await page.waitForFunction(()=>document.getElementById('diskTransfer').textContent.includes('verificado'));
 const writes=operations.filter(o=>o.request?.operation==='write'); assert.equal(Buffer.from(writes[0].request.data,'base64').toString(),'file contents');
 assert.equal(operations.find(o=>o.request?.operation==='grant').request.version,'usb123');
 assert.equal(operations.find(o=>o.request?.operation==='grant').request.writable,true);
 assert.equal(operations.find(o=>o.request?.operation==='grant').request.allowDelete,false);
 const beforeMultiple=operations.length;
 await page.locator('#diskUpload').setInputFiles([
   {name:'one.bin',mimeType:'application/octet-stream',buffer:Buffer.alloc(150000,42)},
   {name:'empty.txt',mimeType:'text/plain',buffer:Buffer.alloc(0)},
   {name:'two.txt',mimeType:'text/plain',buffer:Buffer.from('second')}
 ]);
 await page.waitForFunction(()=>document.getElementById('diskTransfer').textContent.includes('3 de 3 archivos guardados y verificados'));
 const multiple=operations.slice(beforeMultiple).filter(o=>o.request?.operation==='begin-write');
 assert.deepEqual(multiple.map(o=>o.request.length),[150000,0,6]);
 assert.equal(await page.locator('#diskQueue [data-state=done]').count(),3);
 const folder=fileURLToPath(new URL('../../.artifacts/virtual-disk/upload-folder/',import.meta.url));
 mkdirSync(folder+'/nested',{recursive:true});
 writeFileSync(folder+'/root.txt','root'); writeFileSync(folder+'/nested/empty.txt','');
 const beforeFolder=operations.length;
 await page.locator('#diskFolderUpload').setInputFiles(folder);
 await page.waitForFunction(()=>document.getElementById('diskTransfer').textContent.includes('2 de 2 archivos guardados y verificados'));
 const folderOps=operations.slice(beforeFolder);
 assert.ok(folderOps.some(o=>o.request?.operation==='mkdir' && o.request.path==='upload-folder/nested'),'Directory structure was lost');
 assert.ok(folderOps.some(o=>o.request?.operation==='begin-write' && o.request.path==='upload-folder/nested/empty.txt'),'Relative file path was lost');
 slowWrite=true;
 const beforeCancel=operations.length;
 await page.locator('#diskUpload').setInputFiles([
   {name:'cancel.bin',mimeType:'application/octet-stream',buffer:Buffer.alloc(500000,1)},
   {name:'never.txt',mimeType:'text/plain',buffer:Buffer.from('never')}
 ]);
 await page.waitForFunction(()=>document.querySelector('#diskQueue [data-state=active]'));
 assert.equal(await page.locator('#diskDevice').isDisabled(),true,'Destination changed while uploading');
 await page.locator('#diskCancel').click();
 await page.waitForFunction(()=>document.getElementById('diskCancel').hidden);
 assert.equal(operations.slice(beforeCancel).filter(o=>o.request?.operation==='commit').length,0,'Cancelled upload was committed');
 assert.ok(operations.slice(beforeCancel).some(o=>o.request?.operation==='close'),'Cancellation did not close staging transfer');
 assert.equal(await page.locator('#diskQueue [data-state=cancelled]').count(),2);
 slowWrite=false;failWrite=true;
 await page.locator('#diskUpload').setInputFiles({name:'denied.txt',mimeType:'text/plain',buffer:Buffer.from('denied')});
 await page.waitForFunction(()=>document.getElementById('diskTransfer').textContent.includes('con error'));
 assert.equal(await page.locator('#diskQueue [data-state=error]').count(),1);
 failWrite=false;
 await page.locator('#diskSendFiles').setInputFiles({name:'send-from-phone.pdf',mimeType:'application/pdf',buffer:Buffer.from('portable document')});
 await page.waitForFunction(()=>document.querySelector('#diskQueue [data-state=done]')?.textContent.includes('send-from-phone.pdf'));
 assert.ok(operations.some(o=>o.request?.operation==='outbox' && o.request.recipient),'Quick send did not create a recipient-scoped outbox');
 assert.equal(share.writable,false,'Quick send gave recipient write access');
 await page.locator('#diskShareToggle').click();
 await page.locator('#diskReceive').click();
 await page.locator('#diskShareToggle').click();
 await page.waitForFunction(()=>document.getElementById('diskStatus').textContent.includes('Recepción activada'));
 assert.ok(operations.some(o=>o.request?.operation==='deposit-inbox' && o.request.expiresUtc),'Reception has no expiry');
 await page.locator('#diskByPerson').click();
 assert.ok(await page.locator('.disk-person-heading').isVisible());
 await page.locator('#diskPersonFilter').selectOption({index:2});
 await page.getByText('Sin accesos vigentes', {exact:true}).waitFor();
 await page.locator('#diskPersonFilter').selectOption({index:1});
 await page.locator('#diskAutomatic').check();
 await page.waitForFunction(()=>document.getElementById('diskStatus').textContent.includes('sin confirmación'));
 assert.deepEqual(automaticPermission,{certHash:share.recipient,action:'rule',capability:'disk.connect',effect:'allow'});
 await page.getByRole('button',{name:'Editar acceso',exact:true}).click();
 assert.equal(await page.locator('#diskAccessPermission').inputValue(),'deposit');
 assert.ok(await page.locator('#diskAccessPermission').isDisabled());
 await page.locator('#diskAccessExpiry').selectOption('0');
 await page.getByRole('button',{name:'Guardar acceso',exact:true}).click();
 await page.waitForFunction(()=>document.getElementById('diskStatus').textContent.includes('Acceso actualizado'));
 assert.ok(operations.some(o=>o.request?.operation==='update-grant' && o.request.shareId===share.id && o.request.expiresUtc===null && !o.request.writable));
 await page.locator('#diskByResource').click();
 share.volumeUnavailable=true;
 await page.locator('#diskRefresh').click();
 await page.locator('#diskRefresh').click();
 await page.locator('#diskFiles').getByText('El disco está desconectado. El acceso sigue guardado.').waitFor();
 assert.ok(await page.locator('#diskUploadLabel').isHidden());
 share.volumeUnavailable=false;
 await page.evaluate(()=>{window.__qp_is_android=true;});
 await page.locator('#diskRefresh').click();
 await page.locator('#diskShareToggle').click();
 await page.locator('#diskPickFolder').click();
 await page.waitForFunction(()=>document.getElementById('diskPath').value.startsWith('content://'));
 await page.locator('#diskGrant').click();
 await page.waitForFunction(()=>document.getElementById('diskStatus').textContent.includes('Carpeta compartida'));
 assert.ok(operations.some(o=>o.request?.operation==='grant' && o.request.path.startsWith('content://')),'Android tree was not shared');
 await page.getByRole('button',{name:/Documentos <img/}).click();
 await page.getByRole('button',{name:'Guardar en el móvil',exact:true}).click();
 await page.waitForFunction(()=>document.getElementById('diskStatus').textContent.includes('guardado y verificado'));
 assert.ok(operations.some(o=>o.shareId===share.id && o.path==='nota.txt'),'Native save lost the selected file');
 assert.equal(await page.getByRole('button',{name:'Montar unidad',exact:true}).count(),0,'Android offered Windows drive mounting');
 administrator=false; await page.locator('#diskRefresh').click();
 await page.waitForFunction(()=>document.getElementById('diskExplore').hidden);
 assert.equal(await page.locator('#diskGrantPanel').isVisible(),false);
 mkdirSync(fileURLToPath(new URL('../../.artifacts/virtual-disk/',import.meta.url)),{recursive:true});
 for(const width of [1280,390]){
   await page.setViewportSize({width,height:900});
   await page.evaluate(()=>window.scrollTo(0,0));
   assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'Disk view overflowed mobile viewport');
   await page.screenshot({path:fileURLToPath(new URL('../../.artifacts/virtual-disk/'+width+'.png',import.meta.url)),fullPage:true});
 }
 await page.getByRole('button',{name:'Revocar',exact:true}).click();
 await page.getByRole('button',{name:'Revocar acceso',exact:true}).click();
 await page.waitForFunction(()=>document.getElementById('diskFiles').textContent.includes('revocado'));
 assert.equal(await page.locator('#diskUploadLabel').isVisible(),false);
 await page.evaluate(()=>{window.__qp_is_android=false;});
 await page.setViewportSize({width:1280,height:900});
 await page.locator('#diskIncoming').click();
 for(const index of [1,2]){
   await page.locator('#diskDevice').selectOption({index});
   await page.locator('#diskConnect').click();
   await page.locator('#diskShares .disk-name').nth(index-1).click();
   const download=new URL(await page.getByRole('link',{name:'Descargar'}).getAttribute('href'),url);
   assert.equal(download.searchParams.get('peerId'),connectedPeers[index-1]);
   assert.equal(await page.locator('#diskUploadLabel').isVisible(),index===2);
   await page.getByRole('button',{name:'Montar unidad',exact:true}).click();
   await page.locator('#diskActions .disk-mounted').waitFor();
   await page.locator('#diskAutoMount').check();
   await page.waitForFunction(()=>document.querySelector('#diskAutoMount').checked && !document.querySelector('#diskAutoMount').disabled);
 }
 assert.deepEqual(mounts.map(m=>m.peerId),connectedPeers);
 assert.ok(mounts.every(m=>m.automatic));
 await page.locator('#diskUnits summary').click();
 await page.screenshot({path:'.artifacts/virtual-disk/incoming.png',fullPage:true});
 await page.locator('.disk-unit').first().getByRole('button',{name:'Desmontar y olvidar'}).click();
 await page.waitForFunction(()=>document.querySelector('#diskStatus').textContent.includes('Desmontaje pendiente'));
 assert.equal(await page.locator('.disk-unit').first().getByRole('button',{name:'Abrir unidad'}).count(),0);
 await page.locator('.disk-unit').first().getByRole('button',{name:'Reintentar desmontaje'}).click();
 await page.waitForFunction(()=>document.querySelectorAll('.disk-unit').length===1);
 assert.equal(mounts[0].peerId,connectedPeers[1]);
 await page.evaluate(()=>{window.__qp_is_android=true;});
 await page.setViewportSize({width:390,height:844});
 await page.locator('#diskRefresh').click();
 await page.getByRole('button',{name:'Guardar en el móvil',exact:true}).click();
 await page.waitForFunction(()=>document.querySelector('#diskStatus').textContent.includes('guardado y verificado'));
 assert.ok(operations.some(o=>o.peerId===connectedPeers[1] && o.shareId===share.id && o.path==='nota.txt'));
 assert.ok(await page.locator('#diskUnits').isHidden());
 // The selected peer stalls. The other contact must remain usable with the same share ID.
 delayedRefresh = Promise.withResolvers();
 const stalled = page.waitForRequest(req => req.url().endsWith('/virtual-disk/operation') &&
   req.postDataJSON()?.peerId === connectedPeers[1] && req.postDataJSON()?.request?.operation === 'shares', {timeout:5000});
 try {
   await page.locator('#diskRefresh').click();
   await stalled;
   await page.locator('#diskShares .disk-name').filter({hasText:'Proyecto nuevo'}).click({timeout:4000});
   await page.waitForFunction(()=>document.querySelector('#diskFilesTitle').textContent==='Proyecto nuevo' &&
     !document.querySelector('#diskPath').disabled, null, {timeout:4000});
   assert.ok(await page.locator('#diskUploadLabel').isHidden());
 } finally {
   delayedRefresh.resolve();
   delayedRefresh = undefined;
 }
 await page.locator('#diskRefresh').click();
 await page.waitForFunction(()=>document.querySelector('#diskFilesTitle').textContent==='Proyectos');
 assert.ok(await page.locator('#diskUploadLabel').isHidden(), 'A late response restored the previous writable contact');
 await page.locator('#diskOutgoing').click();
 await page.evaluate(() => {
   const current = QP.state.status;
   const snapshot = {...current, savedPeers:[], peers:[{...current.peers[0], isTrusted:false}]};
   QP.state.status = snapshot;
   QP.emit('status_updated', snapshot);
 });
 await page.locator('#diskShareToggle').click();
 await page.waitForFunction(() => document.getElementById('diskRecipientHelp').textContent.includes('contacto autorizado'));
 assert.ok(await page.locator('#diskSend').isDisabled());
 await page.locator('#diskAddContact').click();
 await page.locator('#addContactDialog').waitFor();
 await page.keyboard.press('Escape');
 await page.locator('#diskReviewContacts').click();
 const review = page.locator('[data-contact-filter="review"]');
 assert.equal(await review.getAttribute('aria-pressed'), 'true');
 assert.ok(await review.evaluate(element => document.activeElement === element));
 assert.deepEqual(errors,[]);
 console.log('PASS disk UI: batch and empty uploads, cancellation, failures, quick send/receive, Android tree picker/save, escaping, revocation and desktop/mobile layout');
} finally { await closeBrowserFixture(browser, server); }

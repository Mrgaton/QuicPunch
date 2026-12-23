import {readVoiceSource} from '../Fixtures/VoiceSource.mjs';
import {launchBrowser,startPreviewServer,closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
import assert from 'node:assert/strict';
import {mkdirSync} from 'node:fs';
const server=startPreviewServer([]);let browser;
try{
 const url=await server.ready;browser=await launchBrowser();const page=await browser.newPage({viewport:{width:1366,height:960}}),errors=[];
 page.on('pageerror',e=>errors.push(e.message));
 const caps={nativeCaptureAvailable:true,graphicsAdapterCount:1,ffmpeg:{installed:true,platform:'windows'},nativeEncoders:[{Id:'h264_nvenc',Codec:'h264',Available:true,Hardware:true,Presets:['p1','p3','p5','p7']},{Id:'libx264',Codec:'h264',Available:true,Hardware:false,Presets:['ultrafast','veryfast','medium']},{Id:'libx265',Codec:'hevc',Available:true,Hardware:false}],displays:[{Id:'display:1',Name:'Monitor',Width:1920,Height:1080,Primary:true}],sources:[],frameRates:[30,60],resolutionHeights:[720,1080]};
 const decoder=(codecId,hardware,software)=>({codecId,hardware,software,status:hardware?'hardware':software?'software':'unsupported',reason:'Muestra local en caché',testWidth:640,testHeight:360});
 let peers=[{peerId:'10000000-0000-0000-0000-000000000001',name:'Ana <img src=x>',capabilities:{decoders:[decoder(1,true,true),decoder(5,false,true),decoder(3,false,false)]}},
  {peerId:'10000000-0000-0000-0000-000000000002',name:'Elena',capabilities:{decoders:[decoder(1,true,true),decoder(5,true,false),decoder(3,false,false)]}}];
 await page.route('**/api/voice/media-capabilities*',r=>r.fulfill({json:caps}));
 await page.route('**/api/voice/native-video**',r=>r.fulfill({json:{local:{available:true,decoderMask:58,decoders:[decoder(1,true,true),decoder(5,false,true),decoder(3,false,false)]},peers,streams:[]}}));
 await page.route('**/voice.js',r=>r.fulfill({contentType:'text/javascript',body:readVoiceSource().replace(/\}\)\(\);\s*$/,'window.openCodecSettings=()=>openScreenSettingsModal("video");})();')}));
 await page.goto(url+'call.html');await page.waitForFunction(()=>window.openCodecSettings);await page.evaluate(()=>openCodecSettings());
 const row=codec=>page.locator('.codec-row').filter({has:page.locator(`input[value=${codec}]`)}),chip=codec=>row(codec).locator('button.codec-chip'),mine=codec=>row(codec).locator('span.codec-chip');
 const host=page.locator('#screenCodecOptions'),encoder=page.locator('#screenEncoderSelect');
 await chip('h264').and(page.locator('[data-support=all]')).waitFor();
 assert.equal(await page.locator('.codec-row').count(),5,'Automatic and one row per codec');
 for(const [codec,own,tone,text] of [['h264','GPU','all','GPU'],['hevc','CPU','some','GPU 1/2'],['vp9','—','blocked','2 no pueden'],['av1','—','pending','Sin datos']]){
  assert.equal(await mine(codec).textContent(),own,codec);
  assert.equal(await mine(codec).getAttribute('data-support'),own==='GPU'?'all':'none',codec);
  assert.equal(await chip(codec).getAttribute('data-support'),tone,codec);assert.equal(await chip(codec).textContent(),text,codec);
 }
 assert.ok(await host.locator('[value=auto]').isChecked());
 for(const codec of ['vp9','av1'])assert.ok(await host.locator(`[value=${codec}]`).isDisabled(),'A codec without an encoder cannot be chosen');
 await chip('hevc').click();
 const people=row('hevc').locator('.codec-receivers');
 assert.match(await people.innerText(),/Ana <img src=x>\s+CPU\s+Elena\s+GPU/);
 assert.equal(await host.locator('img').count(),0,'Names are text, never HTML');
 assert.ok(await host.locator('[value=auto]').isChecked(),'The indicator is informative and does not choose the codec');
 const before=await host.boundingBox();await mine('h264').hover();assert.deepEqual(await host.boundingBox(),before,'Hover changed the list layout');
 await host.locator('[value=h264]').check();
 assert.equal(await encoder.inputValue(),'h264_nvenc');
 await page.keyboard.press('ArrowDown');
 assert.ok(await host.locator('[value=hevc]').isChecked(),'The arrows move to the next available codec');
 assert.equal(await page.evaluate(()=>document.activeElement.dataset.focus),'hevc','Rendering again keeps the focus');
 assert.equal(await encoder.inputValue(),'libx265');assert.ok(await encoder.isDisabled(),'There is nothing to choose with a single engine');
 assert.ok(await people.isVisible(),'Rendering again keeps the detail open');
 assert.match(await page.locator('#mediaVideoPanel [data-plan]').textContent(),/H\.265 con tu CPU/);
 await host.locator('[value=h264]').check();await encoder.selectOption('libx264');
 assert.match(await page.locator('#mediaVideoPanel [data-plan]').textContent(),/H\.264 con tu CPU/);
 assert.equal(await page.evaluate(()=>JSON.parse(localStorage.getItem('qp_screen_config')).encoder),'libx264');
 mkdirSync('.artifacts/codec-settings',{recursive:true});
 for(const width of [1366,390,320]){await page.setViewportSize({width,height:960});await host.scrollIntoViewIfNeeded();assert.ok(await page.locator('.call-settings>.modal-body').evaluate(e=>e.scrollWidth<=e.clientWidth+1),`Overflow at ${width}px`);await page.screenshot({path:`.artifacts/codec-settings/${width}.png`});}
 peers=[];await page.evaluate(()=>QuicNetNativeVideo.refresh());
 await page.waitForFunction(()=>!document.querySelector('#screenCodecOptions button.codec-chip'),null,{timeout:4000});
 assert.deepEqual(errors,[]);console.log('PASS codec settings: own and recipient indicators, detail per person, escaped names, unavailable codecs, keyboard, engine choice and mobile.');
}finally{await closeBrowserFixture(browser,server);}

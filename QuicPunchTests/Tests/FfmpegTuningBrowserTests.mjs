import {readVoiceSource} from '../Fixtures/VoiceSource.mjs';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
// UI/API fixtures and a decoder spy: no real display, camera or hardware session.
import assert from 'node:assert/strict';
import {mkdirSync} from 'node:fs';

const server = startPreviewServer([]);
let browser;
try {
 const url = await server.ready;
 browser = await launchBrowser();
 const page=await browser.newPage({viewport:{width:1366,height:900}}),errors=[],starts=[];
 page.setDefaultTimeout(8000);
 let activeProfile, activeOptions, failNextApply=false;
 page.on('pageerror',e=>errors.push(e.message));
 const source=readVoiceSource();
 const bridge=`window.tuningTest={
  async setup(){
   voiceStatus={...await QP.getStatus(),activeVoiceCalls:[{peerId:'00000000-0000-0000-0000-000000000001',peerName:'Ana'}]};
   voiceState.activeCalls=[{peerId:'00000000-0000-0000-0000-000000000001',screenDecoderCodecMask:63}];
   QP.on('status_updated',()=>{voiceStatus.activeVoiceCalls=[...voiceState.activeCalls];renderVoice();});renderVoice();
  },open(){openScreenSettingsModal('video');},refresh:refreshVoice,
  decode(){const entry=createOrUpdateScreenTile('00000000-0000-0000-0000-000000000001','Ana',1280,720,1,30,false);QP.emit('native_video_state',{peerId:entry.peerId,mode:'software',width:1280,height:720,decoded:1,presented:1,dropped:0,decodeMs:1});}
 };})();`;
 await page.route('**/voice.js',r=>r.fulfill({contentType:'text/javascript',body:source.replace(/\}\)\(\);\s*$/,bridge)}));
 const sources=[{Id:'display:1',Name:'Pantalla de prueba',Width:1920,Height:1080,Kind:'display'},{Id:'hwnd:42',Name:'Editor de prueba',Width:1280,Height:720,Kind:'window'}];
 await page.route('**/api/voice/media-capabilities*',r=>r.fulfill({json:{ffmpeg:{platform:'windows',installed:true,nativeCaptureSupported:true},nativeCaptureAvailable:true,
  nativeEncoders:[{Id:'h264_nvenc',Codec:'h264',Available:true,Hardware:true,Presets:['p1','p2','p3','p4','p5','p6','p7'],RateControls:['cbr','vbr','crf']},{Id:'libx264',Codec:'h264',Available:true,Hardware:false,Presets:['ultrafast','superfast','veryfast','faster','fast','medium','slow'],RateControls:['cbr','vbr','crf']}],sources,displays:[{Id:'1',Width:1920,Height:1080,Primary:true}],frameRates:[30,60],resolutionHeights:[720,1080]}}));
 await page.route('**/api/voice/state',r=>r.fulfill({json:{activeCalls:[{peerId:'00000000-0000-0000-0000-000000000001',screenDecoderCodecMask:63}],
  isNativeScreenSharing:!!activeProfile,isScreenSharing:!!activeProfile,nativeEncoder:activeProfile,nativeSettings:activeOptions}}));
 await page.route('**/api/voice/screen-share/sources',r=>r.fulfill({json:{sources}}));
 await page.route('**/api/voice/screen-share/preview?**',r=>r.fulfill({contentType:'image/svg+xml',body:'<svg xmlns="http://www.w3.org/2000/svg" width="320" height="180"><rect width="320" height="180" fill="#355566"/></svg>'}));
 await page.route('**/api/voice/screen-share/native-start',r=>{
   const body=r.request().postDataJSON();starts.push(body);
   if(failNextApply){
     failNextApply=false;activeProfile={...activeProfile,Generation:starts.length};
     return r.fulfill({status:409,json:{error:'El codificador no pudo abrir el nuevo perfil.'}});
   }
   activeOptions=body;
   activeProfile={Encoder:body.encoder,Width:1280,Height:720,Fps:body.fps,CodecId:1,CaptureMode:'fixture',Generation:starts.length};
   return r.fulfill({json:{profile:activeProfile}});
 });
 await page.goto(url+'call.html');await page.waitForFunction(()=>window.tuningTest);await page.evaluate(()=>tuningTest.setup());await page.evaluate(()=>tuningTest.open());
 await page.waitForFunction(()=>document.getElementById('screenEncoderSelect').value==='h264_nvenc');
 assert.equal(await page.locator('#ffmpegInstallationGuide').isHidden(),true);
 assert.equal(await page.locator('#screenSourceSelect,#screenSourcePickerBtn').count(),0);
 const effort=page.locator('#screenEffortInput'),effortText=page.locator('#screenEffortRow output'),bar=page.locator('#screenApplyBar'),applied=page.locator('#screenApplyStatus');
 const saved=()=>page.evaluate(()=>JSON.parse(localStorage.getItem('qp_screen_config')||'{}'));
 assert.equal(await page.locator('.call-settings details').count(),0,'Settings must not hide controls inside disclosures');
 assert.equal(await effortText.textContent(),'P3');
 await effort.fill('5');assert.equal(await effortText.textContent(),'P6');assert.equal((await saved()).encoderPreset,'p6');
 assert.ok(await bar.isHidden(),'There is nothing to apply before sharing');
 await page.locator('[data-media=rateControl][value=crf]').check();
 assert.ok(await page.locator('#screenQualityRow').isVisible());
 await page.locator('[data-media=rateControl][value=vbr]').check();
 assert.ok(await page.locator('#screenQualityRow').isHidden());
 await page.locator('#closeScreenModalBtn').click();
 await page.evaluate(()=>tuningTest.open());assert.equal(await effortText.textContent(),'P6');
 await page.locator('#closeScreenModalBtn').click();
 await page.click('#voicePanelScreenBtn');await page.locator('#screenNativeCaptureModal').waitFor({state:'visible'});
 assert.equal(await page.locator('#screenCaptureReceivers').count(),0,'Receiver inventory belongs only in video settings');
 assert.equal(starts.length,0,'Opening the source picker must not start capture');
 await page.locator('.capture-source-card').filter({hasText:'Editor de prueba'}).click();
 await page.locator('#screenCaptureEncodingBtn').click();
 assert.ok(await page.locator('#screenShareSettingsModal').isVisible());
 assert.equal(await page.locator('#screenNativeCaptureModal').isHidden(),true);
 assert.ok((await page.locator('.call-settings').boundingBox()).width > 900,'Settings must use a spacious dialog');
 await page.locator('#screenFpsSelect').selectOption('30');await page.locator('#closeScreenModalBtn').click();
 await page.locator('#screenNativeCaptureModal').waitFor();
 assert.match(await page.locator('#screenCaptureQuality [data-plan]').textContent(),/30 FPS/);
 assert.equal(await page.locator('#screenCaptureGallery [aria-selected=true]').getAttribute('data-source-id'),'hwnd:42');
 assert.equal(starts.length,0,'Editing encoder settings must preserve the picker without starting capture');
 await page.locator('#screenCaptureEncodingBtn').click();await page.keyboard.press('Escape');
 await page.locator('#screenNativeCaptureModal').waitFor();
 assert.equal(await page.locator('#screenCaptureGallery [aria-selected=true]').getAttribute('data-source-id'),'hwnd:42');
 await page.locator('#screenNativeCaptureStart').click();
 await page.waitForFunction(()=>document.querySelector('.is-local-stream'));
 assert.equal(starts[0].source,'hwnd:42');assert.equal(starts[0].encoderPreset,'p6');
 assert.equal(starts[0].rateControl,'vbr');assert.equal(starts[0].fps,30);assert.equal(starts[0].shareAudio,false);
 await page.evaluate(()=>tuningTest.refresh()); // The server announces the new state after a start.
 await page.evaluate(()=>tuningTest.open());assert.equal(await effortText.textContent(),'P6');assert.ok(await bar.isHidden());
 await effort.fill('1');await bar.waitFor();assert.equal(starts.length,1,'A change is not applied to a live stream by itself');
 await page.locator('#screenApplyNow').click();
 await applied.getByText('Aplicado · 1280×720 · 30 FPS').waitFor();
 assert.equal(starts.length,2);assert.equal(starts[1].source,'hwnd:42');assert.equal(starts[1].encoderPreset,'p2');
 assert.equal(starts[1].expectedGeneration,1);assert.equal((await saved()).encoderPreset,'p2');
 assert.equal(await page.locator('#screenNativeCaptureModal').isHidden(),true,'Applying a preset must keep the active capture source');
 await page.locator('#screenFpsSelect').selectOption('60');await page.locator('#screenApplyDiscard').click();
 assert.equal(await page.locator('#screenFpsSelect').inputValue(),'30');assert.equal((await saved()).fps,30);assert.equal(starts.length,2,'Discarding must not restart the capture');
 failNextApply=true;
 await page.locator('#screenFpsSelect').selectOption('60');await page.locator('#screenApplyNow').click();
 await applied.getByText(/no pudo abrir el nuevo perfil\. Sigues compartiendo a 1280×720 · 30 FPS/).waitFor();
 assert.equal(starts[2].expectedGeneration,2);
 await page.locator('#screenApplyDiscard').click();assert.equal((await saved()).fps,30);assert.ok(await bar.isHidden());
 await page.evaluate(()=>tuningTest.decode());
 await page.evaluate(()=>localStorage.setItem('qp_native_playback',JSON.stringify({decoder:'software',bufferMs:350,maxQueueFrames:64})));
 await page.locator('#screenEncoderSelect').selectOption('libx264');
 assert.equal((await saved()).encoderPreset,'','An encoder switch must clear an incompatible native preset');
 assert.equal(await effortText.textContent(),'veryfast');
 await effort.fill('5');assert.equal(await effortText.textContent(),'medium');
 for(const width of [1366,390]){await page.setViewportSize({width,height:900});assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));}
 activeProfile=activeOptions=undefined;
 await page.reload();await page.waitForFunction(()=>window.tuningTest);await page.evaluate(()=>tuningTest.setup());await page.evaluate(()=>tuningTest.open());
 await page.waitForFunction(()=>document.querySelector('#screenEffortRow output').textContent==='medium');
 assert.equal(await page.locator('#screenResolutionSelect option[value="1080"]').count(),1,'An idle settings panel must not keep the resolution limit of the last captured window');
 await page.waitForFunction(()=>JSON.parse(localStorage.getItem('qp_native_playback')).decoder==='auto');
 assert.equal(await page.inputValue('#nativePlaybackPreset'),'350');
 mkdirSync('.artifacts/ffmpeg-tuning',{recursive:true});
 for(const width of [1366,390]){
  await page.setViewportSize({width,height:900});await page.locator('#screenEncoderGroup').scrollIntoViewIfNeeded();
  await page.screenshot({path:`.artifacts/ffmpeg-tuning/presets-${width}.png`,animations:'disabled'});
 }
 await page.setViewportSize({width:1366,height:900});
  await page.evaluate(()=>QP.emit('screen_decoder_diagnostic',{peerId:'00000000-0000-0000-0000-000000000001',config:{supported:true,
  diagnostic:{codec:'avc1.640028',width:1920,height:1080,mode:'prefer-software',reason:'GPU no disponible. CPU aceptada para este perfil.'}}}));
 assert.equal(await page.locator('#mediaReceptionTab,#mediaReceptionPanel').count(),0);
 await page.screenshot({path:'.artifacts/ffmpeg-tuning/reception-1366.png',animations:'disabled'});
 await page.evaluate(()=>QP.emit('screen_decoder_diagnostic',{peerId:'00000000-0000-0000-0000-000000000001',config:{supported:false,
  diagnostic:{codec:'avc1.640028',width:1920,height:1080,mode:null,reason:'<img src=x onerror=alert(1)> No hay decodificador por software.'}}}));
 await page.locator('#closeScreenModalBtn').click();
 assert.ok(await page.locator('#screenCompatibilityNotice').isVisible());
 assert.equal(await page.locator('#screenCompatibilityNotice img').count(),0,'Remote diagnostic text must never become HTML');
 assert.match(await page.locator('#screenCompatibilityNotice').textContent(),/Ana no puede reproducir .*Elige otro códec/);
 await page.locator('#screenCompatibilityNotice button').click();
 assert.equal(await page.locator('#mediaVideoTab').getAttribute('aria-selected'),'true');
 await page.evaluate(()=>QP.emit('screen_decoder_diagnostic',{peerId:'00000000-0000-0000-0000-000000000001',config:{supported:true}}));
 assert.ok(await page.locator('#screenCompatibilityNotice').isHidden(),'A compatible renegotiation must dismiss the old warning');
 await page.locator('#closeScreenModalBtn').click();
 await page.evaluate(()=>{tuningTest.decode();QP.emit('native_video_state',{peerId:'00000000-0000-0000-0000-000000000001',mode:'pending',width:1280,height:720,decoded:0,presented:0,dropped:0,decodeMs:0,error:'Perfil nativo no compatible'});});
 assert.match(await page.locator('[data-stream-peer-id="00000000-0000-0000-0000-000000000001"] .screen-tile-codec').textContent(),/Perfil nativo no compatible/);
 await page.evaluate(()=>QP.emit('screen_share_stopped',{peerId:'00000000-0000-0000-0000-000000000001'}));
 // Version 1 stored every manual choice as sharpness or motion, and its variable mode meant constant quality.
 await page.evaluate(()=>localStorage.setItem('qp_screen_config',JSON.stringify({content:'detail',resolution:'720',fps:30,bitrate:6000000,codec:'h264',encoder:'libx264',encoderPreset:'fast',rateControl:'vbr',quality:21})));
 await page.reload();await page.waitForFunction(()=>window.tuningTest);await page.evaluate(()=>tuningTest.setup());await page.evaluate(()=>tuningTest.open());
 await page.waitForFunction(()=>document.getElementById('screenEncoderSelect').value==='libx264');
 assert.ok(await page.locator('#mediaVideoPanel [data-media=content][value=custom]').isChecked());
 assert.ok(await page.locator('[data-media=rateControl][value=crf]').isChecked());
 assert.equal(await page.locator('#screenQualityInput').inputValue(),'21');
 assert.match(await page.locator('#mediaVideoPanel [data-plan]').textContent(),/^1280×720 · 30 FPS · H\.264 con tu CPU · hasta 6 Mb\/s$/);
 assert.deepEqual(errors,[]);

 // Android: one encoder per codec, without presets or CRF, and its sound is chosen when sharing.
 const phone=await browser.newContext({viewport:{width:412,height:915},screen:{width:412,height:915},deviceScaleFactor:2.625,userAgent:'Mozilla/5.0 (Linux; Android 16; wv)'}),android=await phone.newPage();
 android.setDefaultTimeout(8000);
 let sent;
 android.on('pageerror',e=>errors.push(e.message));
 await android.route('**/voice.js',r=>r.fulfill({contentType:'text/javascript',body:source.replace(/\}\)\(\);\s*$/,bridge)}));
 await android.route('**/api/voice/media-capabilities*',r=>r.fulfill({json:{ffmpeg:{platform:'android',installed:true,nativeCaptureSupported:true},nativeCaptureAvailable:true,sources:[],displays:[],
  nativeEncoders:[{Id:'h264_mediacodec',Codec:'h264',Available:true,Hardware:true,Presets:[],RateControls:['cbr','vbr']}]}}));
 await android.route('**/api/voice/state',r=>r.fulfill({json:{activeCalls:[{peerId:'00000000-0000-0000-0000-000000000001',screenDecoderCodecMask:63}]}}));
 await android.route('**/api/voice/screen-share/platform-start',r=>{sent=r.request().postDataJSON();return r.fulfill({json:{profile:{Encoder:'MediaCodec',Width:864,Height:1920,Fps:sent.fps,CodecId:1,Generation:1}}});});
 await android.addInitScript(()=>localStorage.setItem('qp_screen_config',JSON.stringify({version:2,content:'custom',resolution:'1080',fps:120,rateControl:'crf',encoderPreset:'p6'})));
 await android.goto(url+'call.html');await android.waitForFunction(()=>window.tuningTest);await android.evaluate(()=>tuningTest.setup());await android.evaluate(()=>tuningTest.open());
 await android.waitForFunction(()=>/GPU/.test(document.querySelector('#mediaVideoPanel [data-plan]').textContent));
 for(const id of ['screenEncoderRow','screenEffortRow','screenShareAudioRow'])assert.ok(await android.locator('#'+id).isHidden(),id+' has no effect on Android');
 assert.ok(await android.locator('label:has(> [data-media=rateControl][value=crf])').isHidden());
 assert.ok(await android.locator('[data-media=rateControl][value=vbr]').isChecked(),'CRF becomes variable');
 for(const id of ['screenGopInput','screenBufferInput','screenAudioBitrateSelect','androidRemoteScreenCapture'])assert.ok(await android.locator('#'+id).isVisible(),id);
 assert.match(await android.locator('#mediaVideoPanel [data-plan]').textContent(),/^1920×864 · 60 FPS/,'The size comes from the phone display');
 await android.locator('#screenEncoderGroup').scrollIntoViewIfNeeded();
 await android.screenshot({path:'.artifacts/ffmpeg-tuning/android-412.png',animations:'disabled'});
 await android.locator('#closeScreenModalBtn').click();await android.locator('#voicePanelScreenBtn').click();
 await android.locator('#androidShareScreenAudio').check();await android.locator('#androidScreenSharePicker button[value=share]').click();
 await android.waitForFunction(()=>document.querySelector('.is-local-stream'));
 assert.deepEqual([sent.width,sent.height,sent.fps,sent.encoder,sent.encoderPreset,sent.rateControl,sent.shareAudio,sent.source],[1920,864,60,'auto',null,'vbr',true,'desktop']);
 await phone.close();
 assert.deepEqual(errors,[]);
 console.log('PASS FFmpeg tuning: presets, persistence, picker round trip, apply/discard/failure while sharing, migration, warnings, Android and mobile layout');
}finally{await closeBrowserFixture(browser, server);}

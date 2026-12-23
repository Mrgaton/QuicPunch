import {readVoiceSource} from '../Fixtures/VoiceSource.mjs';
import {launchBrowser, startPreviewServer, closeBrowserFixture, sampleCssColors, contrastRatio} from '../Fixtures/BrowserFixture.mjs';
// Exercise the real picker against fake source/preview endpoints; no screen is shared.

import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page=await browser.newPage({viewport:{width:1440,height:900}}), errors=[];
  page.on('pageerror',error=>errors.push(error.message));
  const names=['Escritorio completo','Pantalla 1 · principal','Pantalla 2','Navegador','Terminal 1','Terminal 2','Editor de texto','Archivos','Música','Correo','Agenda','Calculadora'];
  const sources=names.map((Name,i)=>({Id:i===0?'desktop':`source:${i}`,Name,Kind:i<3?'display':'window',Width:i?1920:2560,Height:i?1080:1440}));
  let sourceList=sources, slowResolve, pausePreview;
  const receivers = [{peerId:'ana',peerName:'Ana'}, {peerId:'luis',peerName:'Luis'}];
  await page.route('**/voice.js',route=>route.fulfill({contentType:'text/javascript',body:readVoiceSource().replace(/\}\)\(\);\s*$/,
    'window.testCapturePicker = async () => { voiceState.activeCalls=' + JSON.stringify(receivers) + '; await refreshMediaEvidence(); return chooseNativeSource(); };})();')}));
  await page.route('**/api/voice/native-video',route=>route.fulfill({json:{local:{decoders:[]},streams:[],peers:[
    {peerId:'ana',name:'Ana',capabilities:{decoderMask:2,profiles:[{codecId:1,width:1920,height:1080,fps:60,mode:'hardware',source:'mediacodec'}]}},
    {peerId:'luis',name:'Luis',capabilities:null}
  ]}}));
  await page.route('**/api/voice/media-capabilities*',route=>route.fulfill({json:{ffmpeg:{platform:'windows',installed:true,nativeCaptureSupported:true},
    nativeCaptureAvailable:true,systemAudioExcludesCall:true,sources:[],displays:[{Id:'1',Width:2560,Height:1440,RefreshRate:120,Primary:true}],
    nativeEncoders:[{Id:'h264_nvenc',Codec:'h264',Available:true,Hardware:true,Presets:['p1','p3','p5'],RateControls:['cbr','vbr','crf']}]}}));
  await page.route('**/api/voice/screen-share/sources',async route=>{
    const result=sourceList;
    if(slowResolve) {const wait=slowResolve;slowResolve=null;await wait;}
    await route.fulfill({json:{sources:result}});
  });
  await page.route('**/api/voice/screen-share/preview?**',async route=>{
    if (pausePreview && new URL(route.request().url()).searchParams.get('source') === 'source:1') {
      const wait = pausePreview; pausePreview = null;
      await wait();
      return route.fulfill({status:503,body:''});
    }
    return route.fulfill({contentType:'image/svg+xml',body:'<svg xmlns="http://www.w3.org/2000/svg" width="640" height="360"><rect width="640" height="360" fill="#182d38"/><rect x="40" y="35" width="560" height="290" rx="12" fill="#314b5b"/><rect x="60" y="65" width="520" height="35" fill="#8ad7bc"/><text x="65" y="155" fill="white" font-size="28">Vista previa de prueba</text></svg>'});
  });
  await page.goto(url+'voice.html');
  await page.waitForFunction(()=>typeof window.testCapturePicker==='function');
  const modal=page.locator('#screenNativeCaptureModal'), search=page.locator('#screenCaptureSearch');
  const options=page.locator('#screenCaptureGallery [role=option]');
  const selected=()=>page.locator('#screenCaptureGallery [aria-selected=true]').getAttribute('data-source-id');
  const settle=()=>page.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))));
  async function open(){
    await page.locator('.nav-link[data-page=voice]').focus();
    await page.evaluate(()=>{window.pickerChoice=null;window.testCapturePicker(true).then(choice=>window.pickerChoice=choice);});
    await modal.waitFor();await page.waitForFunction(()=>document.querySelectorAll('#screenCaptureGallery [role=option]').length===12);
    await page.waitForFunction(()=>document.activeElement?.getAttribute('aria-selected')==='true');
  }
  await open();assert.equal(await selected(),'source:1','The primary display is the initial choice');
  const frame = page.locator('[data-source-id="source:1"] img');
  await page.waitForFunction(()=>document.querySelectorAll('#screenCaptureGallery img').length===12&&[...document.querySelectorAll('#screenCaptureGallery img')].every(img=>img.complete&&img.naturalWidth));
  const firstFrame = await frame.getAttribute('src');
  let resumePreview;
  const previewRequested = new Promise(requested=>{
    pausePreview = () => new Promise(resolve=>{resumePreview=resolve;requested();});
  });
  await previewRequested;
  const heldFrame = await frame.getAttribute('src');
  resumePreview();await settle();
  assert.ok(firstFrame&&heldFrame,'A background refresh removed the last loaded frame');
  assert.equal(await frame.count(),1,'A failed refresh discarded the last loaded frame');
  await page.waitForFunction(previous=>document.querySelector('[data-source-id="source:1"] img').getAttribute('src')!==previous,heldFrame);
  const plan = modal.locator('[data-plan]'), note = modal.locator('[data-plan-note]');
  assert.match(await plan.textContent(),/^1280×720 · 30 FPS · H\.264 con tu GPU · hasta 4 Mb\/s$/);
  assert.equal(await note.textContent(),'Ajustado a lo que puede recibir Luis.');
  await page.locator('[data-source-id=desktop]').click();
  await page.locator('#screenCaptureResolutionSelect').selectOption('native');
  await page.locator('#screenCaptureFpsSelect').selectOption('120');
  assert.ok(await modal.locator('[data-media=content][value=custom]').isChecked(),'A manual size or rate is a custom quality');
  assert.match(await plan.textContent(),/^2560×1440 · 120 FPS/);
  await modal.locator('[data-media=content][value=detail]').check();
  assert.match(await plan.textContent(),/^2560×1440 · 30 FPS/);
  await page.locator('#screenCaptureSound input').check();
  const saved = await page.evaluate(()=>JSON.parse(localStorage.getItem('qp_screen_config')));
  assert.deepEqual([saved.content,saved.shareAudio],['detail',true]);
  assert.ok(await modal.isVisible(),'Changing the quality must not start sharing');
  await page.locator('[data-source-id=desktop]').click();
  const columns=await options.evaluateAll(buttons=>{const y=buttons[0].getBoundingClientRect().top;return buttons.filter(button=>Math.abs(button.getBoundingClientRect().top-y)<2).length;});
  assert.ok(columns>1,'Desktop gallery must have multiple columns');
  assert.equal(columns,3,'Displays and windows are separate groups');
  await page.keyboard.press('ArrowRight');assert.equal(await selected(),'source:1');
  await page.keyboard.press('ArrowDown');assert.equal(await selected(),'source:4');
  await page.keyboard.press('ArrowUp');assert.equal(await selected(),'source:1');
  await page.keyboard.press('ArrowLeft');assert.equal(await selected(),'desktop');
  await page.keyboard.press('ArrowUp');await page.keyboard.press('ArrowLeft');assert.equal(await selected(),'desktop','Navigation escaped the grid boundary');
  await page.keyboard.type('Terminal');
  await page.waitForFunction(()=>document.querySelectorAll('#screenCaptureGallery [role=option]').length===2);
  assert.equal(await search.inputValue(),'Terminal');assert.equal(await options.count(),2);assert.equal(await selected(),'source:4');
  await page.keyboard.press('Enter');await modal.waitFor({state:'hidden'});assert.equal(await page.evaluate(()=>window.pickerChoice),'source:4');
  await open();await page.keyboard.type('nada parecido');
  await page.waitForFunction(()=>!document.querySelector('#screenCaptureGallery [role=option]'));
  assert.match(await page.locator('#screenCaptureStatus').textContent(),/No hay nada con ese nombre/);
  assert.equal(await page.locator('#screenNativeCaptureStart').isDisabled(),true);
  await page.keyboard.press('Enter');assert.equal(await modal.isVisible(),true,'Enter selected a hidden source with no matches');
  await search.fill('');assert.equal(await options.count(),12);
  await page.keyboard.press('Escape');await modal.waitFor({state:'hidden'});
  assert.equal(await page.evaluate(()=>window.pickerChoice),'cancel');
  await page.waitForFunction(()=>document.activeElement===document.querySelector('.nav-link[data-page=voice]'));
  // Reopening must not leave keyboard listeners or stale source selection behind.
  await open();await page.keyboard.press('Tab');
  assert.ok(await page.evaluate(()=>document.getElementById('screenNativeCaptureModal').contains(document.activeElement)),'Tab escaped the dialog');
  await page.keyboard.press('Control+a'); // A shortcut on a button must not become search text.
  assert.equal(await search.inputValue(),'');
  await page.evaluate(()=>getSelection().removeAllRanges());
  for(const theme of ['dark']) {
    await page.evaluate(theme=>document.documentElement.dataset.theme=theme,theme);
    await page.waitForTimeout(200); // Measure the final theme after button color transitions.
    for(const [width,height] of [[1440,900],[390,844],[320,568],[844,390]]) {
      await page.setViewportSize({width,height});await settle();
      const controls = await page.locator('.capture-source-card, .capture-picker .btn').evaluateAll(buttons => {
        return buttons.map(button => {
          let background = button;
          while (getComputedStyle(background).backgroundColor === 'rgba(0, 0, 0, 0)') background = background.parentElement;
          return {text:button.textContent, foreground:getComputedStyle(button.querySelector('strong') || button).color,
            background:getComputedStyle(background).backgroundColor};
        });
      });
      const samples = await sampleCssColors(page, controls.flatMap(({foreground, background}) => [foreground, background]));
      const contrast = controls.map(control => ({...control, ratio:contrastRatio(samples[control.foreground].channels, samples[control.background].channels)}));
      assert.ok(contrast.every(item=>item.ratio>=4.5),`Unreadable controls in ${theme} at ${width}px: ${JSON.stringify(contrast.filter(item=>item.ratio<4.5))}`);
      assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'Picker overflows horizontally');
      await options.last().click();await page.keyboard.press('ArrowUp');
      const focused=await page.evaluate(()=>{const r=document.activeElement.getBoundingClientRect(),body=document.querySelector('.capture-picker>.modal-body').getBoundingClientRect();return r.bottom>body.top&&r.top<body.bottom&&scrollY===0;});
      assert.ok(focused,'Keyboard-selected source was not scrolled into view');
      await options.first().click();
      await page.locator('.capture-picker>.modal-body').evaluate(body=>body.scrollTop=0);
      
      await page.screenshot({path:`.artifacts/screen-picker-${theme}-${width}.png`});
      if (width<=760) {
        const firstSource = await options.first().boundingBox();
        const footer = await modal.locator('.modal-foot').boundingBox();
        assert.ok(firstSource.y+firstSource.height<=footer.y,'The first source is below the initial viewport');
        assert.ok(await page.locator('#screenNativeCaptureStart').isVisible());
      }
    }
  }
  await page.keyboard.press('Escape');await open();
  let release;slowResolve=new Promise(resolve=>release=resolve);
  await page.locator('#screenCaptureRefresh').click();await page.keyboard.press('Escape');
  release();await settle();assert.equal(await modal.isVisible(),false,'A late refresh reopened the picker');
  assert.deepEqual(errors,[]);
  console.log('PASS screen picker: dark contrast, initial focus, type-to-search, quality plan, spatial arrows, Enter, no-result safety, Escape/focus return, reopen, mobile and late refresh');
} finally {await closeBrowserFixture(browser, server);}

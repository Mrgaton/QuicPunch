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
  await page.route('**/api/voice/screen-share/sources',async route=>{
    const result=sourceList;
    if(slowResolve) {const wait=slowResolve;slowResolve=null;await wait;}
    await route.fulfill({json:{sources:result}});
  });
  await page.route('**/api/voice/screen-share/preview?**',async route=>{
    if (pausePreview && new URL(route.request().url()).searchParams.get('source') === 'desktop') {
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
    await page.waitForFunction(()=>document.activeElement===document.getElementById('screenCaptureSearch'));
  }
  await open();assert.equal(await selected(),'desktop');
  const preview = page.locator('#screenCapturePreview');
  const previewStatus = page.locator('#screenCaptureSelection');
  await page.waitForFunction(()=>[...document.querySelectorAll('#screenCaptureGallery img')].every(img=>img.complete&&img.naturalWidth));
  const firstFrame = await preview.getAttribute('src');
  let resumePreview;
  const previewRequested = new Promise(requested=>{
    pausePreview = () => new Promise(resolve=>{resumePreview=resolve;requested();});
  });
  await previewRequested;
  assert.equal(await preview.getAttribute('src'),firstFrame,'A background refresh removed the last loaded frame');
  assert.equal(await previewStatus.textContent(),'Escritorio completo');
  resumePreview();
  await previewStatus.getByText(/Se muestra la última vista previa/).waitFor();
  assert.equal(await preview.getAttribute('src'),firstFrame,'A failed refresh discarded the last loaded frame');
  await page.locator('#screenCaptureRefresh').click();
  await page.waitForFunction(previous=>document.getElementById('screenCapturePreview').getAttribute('src')!==previous &&
    document.getElementById('screenCaptureSelection').textContent==='Escritorio completo',firstFrame);
  const quality = modal.locator('[data-screen-quality]');
  assert.equal(await quality.locator('[data-quality-selected]').textContent(),'Automática');
  assert.match(await quality.locator('[data-quality-recommended]').textContent(),/1280×720 · 30 FPS/);
  await quality.getByText('Por destinatario').press('Enter');
  assert.ok(await modal.isVisible(),'Expanding receiver details must not start sharing');
  assert.match(await quality.textContent(),/1080 · 60 FPS anunciado por MediaCodec/);
  assert.match(await quality.textContent(),/LuisCapacidad pendiente de comprobar/);
  await quality.getByRole('button',{name:'Usar recomendación'}).click();
  assert.equal(await page.locator('#screenCaptureResolutionSelect').inputValue(),'720');
  assert.equal(await page.locator('#screenCaptureFpsSelect').inputValue(),'30');
  await page.locator('#screenCaptureResolutionSelect').selectOption('1440');
  await page.locator('#screenCaptureFpsSelect').selectOption('120');
  assert.equal(await page.locator('#screenCaptureContentSelect').inputValue(),'detail');
  assert.match(await quality.locator('[data-quality-selected]').textContent(),/2560×1440 · 120 FPS/);
  assert.match(await quality.locator('[data-quality-message]').textContent(),/supera la recomendación/);
  await quality.getByText('Por destinatario').click();
  await search.focus();
  const columns=await options.evaluateAll(buttons=>{const y=buttons[0].getBoundingClientRect().top;return buttons.filter(button=>Math.abs(button.getBoundingClientRect().top-y)<2).length;});
  assert.ok(columns>1,'Desktop gallery must have multiple columns');
  await page.keyboard.press('ArrowRight');assert.equal(await selected(),'source:1');
  await page.keyboard.press('ArrowDown');assert.equal(await selected(),sources[1+columns].Id);
  await page.keyboard.press('ArrowUp');assert.equal(await selected(),'source:1');
  await page.keyboard.press('ArrowLeft');assert.equal(await selected(),'desktop');
  await page.keyboard.press('ArrowUp');await page.keyboard.press('ArrowLeft');assert.equal(await selected(),'desktop','Navigation escaped the grid boundary');
  await page.keyboard.type('Terminal');
  await page.waitForFunction(()=>document.querySelectorAll('#screenCaptureGallery [role=option]').length===2);
  assert.equal(await search.inputValue(),'Terminal');assert.equal(await options.count(),2);assert.equal(await selected(),'source:4');
  await page.keyboard.press('Enter');await modal.waitFor({state:'hidden'});assert.equal(await page.evaluate(()=>window.pickerChoice),'source:4');
  await open();await page.locator('#screenCaptureWindows').click();
  await page.keyboard.type('Navegador');await page.waitForFunction(()=>document.querySelectorAll('#screenCaptureGallery [role=option]').length===1);assert.equal(await options.count(),1);assert.equal(await selected(),'source:3');
  await page.locator('#screenCaptureDisplays').click();assert.equal(await options.count(),0);
  assert.equal(await page.locator('#screenNativeCaptureStart').isDisabled(),true);
  await search.focus();await page.keyboard.press('Enter');assert.equal(await modal.isVisible(),true,'Enter selected a hidden source with no matches');
  await search.fill('');await page.locator('#screenCaptureAll').click();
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
      await page.locator('#screenCaptureGallery').evaluate(grid=>grid.scrollTop=0);
      await page.screenshot({path:`.artifacts/screen-picker-${theme}-${width}.png`});
      if (width<=760) {
        const firstSource = await options.first().boundingBox();
        const footer = await modal.locator('.modal-foot').boundingBox();
        assert.ok(firstSource.y+firstSource.height<=footer.y,'The first source is below the initial viewport');
        await page.getByRole('button',{name:'Ir a los ajustes de calidad'}).press('Space');
        assert.equal(await page.evaluate(()=>document.activeElement?.id),'screenCaptureResolutionSelect');
        await page.screenshot({path:`.artifacts/screen-picker-quality-${theme}-${width}.png`});
      }
    }
  }
  await page.keyboard.press('Escape');await open();
  let release;slowResolve=new Promise(resolve=>release=resolve);
  await page.locator('#screenCaptureRefresh').click();await page.keyboard.press('Escape');
  release();await settle();assert.equal(await modal.isVisible(),false,'A late refresh reopened the picker');
  assert.deepEqual(errors,[]);
  console.log('PASS screen picker: dark contrast, autofocus, type-to-search, spatial arrows, Enter, no-result safety, Escape/focus return, reopen, mobile and late refresh');
} finally {await closeBrowserFixture(browser, server);}

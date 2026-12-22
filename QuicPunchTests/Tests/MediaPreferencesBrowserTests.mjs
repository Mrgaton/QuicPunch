import {launchBrowser,startPreviewServer,closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
import assert from 'node:assert/strict';

const server=startPreviewServer(['--interactive']);
let browser;
try {
  const url=await server.ready;
  browser=await launchBrowser();
  const page=await browser.newPage({viewport:{width:1250,height:840}});
  const errors=[], sent=[];
  page.on('pageerror',error=>errors.push(error.message));
  const options=[{id:'default',name:'Sistema'},{id:'1',name:'USB'}];
  let offline=false, removed=false, currentOutput='default';
  await page.route('**/api/voice/devices',route=>offline ? route.fulfill({status:503,json:{error:'No disponible'}}) : route.fulfill({json:{
    inputs:options,outputs:removed ? options.slice(0,1) : options,currentInput:'default',currentOutput
  }}));
  let held;
  await page.route('**/api/voice/device',route=>{
    const change=route.request().postDataJSON();
    sent.push(change);
    if (change.type==='output' && !held) { held=route; return; }
    if (change.type==='input') return route.fulfill({status:409,json:{error:'Micrófono ocupado',deviceId:'default'}});
    if (offline) return route.fulfill({status:503,json:{error:'Salida no disponible'}});
    if (change.type==='output') currentOutput=change.deviceId;
    return route.fulfill({json:{success:true,deviceId:change.deviceId}});
  });
  await page.goto(url+'settings.html?section=media');
  await page.click('[data-open-media="audio"]');
  await page.selectOption('#speakerSelect','1');
  assert.equal(await page.isDisabled('#speakerSelect'),true);
  assert.equal(await page.isEnabled('#micSelect'),true);
  await page.selectOption('#micSelect','1');
  await page.waitForSelector('#micSelectStatus[data-error=true]');
  assert.match(await page.textContent('#micSelectStatus'),/ocupado/);
  assert.equal(await page.inputValue('#micSelect'),'default');
  await page.waitForSelector('#speakerSelectStatus[data-error=true]',{timeout:10000});
  assert.equal(await page.isEnabled('#speakerSelect'),true);
  assert.equal(await page.inputValue('#speakerSelect'),'default');
  await held.abort().catch(()=>{});
  await page.selectOption('#speakerSelect','1');
  await page.waitForSelector('#speakerSelect:enabled');
  await page.click('#testSpeakerBtn');
  await page.waitForFunction(()=>document.getElementById('speakerSelectStatus').textContent.includes('Prueba finalizada'));
  assert.deepEqual(sent.at(-1),{type:'test-output',deviceId:'1'});
  offline=true;
  const refreshFailure = page.waitForResponse(r=>r.url().endsWith('/api/voice/devices') && r.status()===503);
  await page.selectOption('#speakerSelect','default');
  await page.waitForSelector('#speakerSelectStatus[data-error=true]');
  assert.equal(await page.inputValue('#speakerSelect'),'1');
  assert.equal(await page.isEnabled('#speakerSelect'),true);
  await refreshFailure;
  offline=false;
  await page.selectOption('#speakerSelect','default');
  await page.waitForSelector('#speakerSelect:enabled');
  assert.equal(await page.inputValue('#speakerSelect'),'default');
  await page.selectOption('#speakerSelect','1');
  await page.waitForSelector('#speakerSelect:enabled');
  removed=true;
  await page.evaluate(()=>navigator.mediaDevices.dispatchEvent(new Event('devicechange')));
  await page.waitForSelector('#speakerSelect option[value="1"]:disabled',{state:'attached'});
  assert.match(await page.textContent('#speakerSelectStatus'),/ya no aparece/);
  await page.selectOption('#speakerSelect','default');
  await page.waitForSelector('#speakerSelect:enabled');
  assert.equal(await page.inputValue('#speakerSelect'),'default');
  assert.deepEqual(errors,[]);
  console.log('PASS stalled output, isolated input errors, recovery and local output test');
} finally { await closeBrowserFixture(browser,server); }

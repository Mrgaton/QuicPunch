import assert from 'node:assert/strict';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:1100,height:740}});
  const errors = [], sent = [];
  page.on('pageerror', e => errors.push(e.message));
  let revision = 0, session = null, microphoneError = null;
  await page.route('**/api/voice/virtual-devices/support', r =>
    r.fulfill({json:{receiver:true, cameraError:null, microphoneError}}));
  await page.route('**/api/voice/virtual-devices', async r => {
    if (r.request().method() === 'POST') {
      const body = r.request().postDataJSON();
      sent.push(body);
      if (body.action === 'request') session = {...body,id:'local',phase:'waiting',incoming:false,peerName:'Móvil'};
      else if (body.action === 'accept') session = {...session,phase:'active'};
      else session = null;
      revision++;
    }
    await r.fulfill({json:{revision,session}});
  });
  const emit = async value => {
    session = value;
    await page.evaluate(data => QP.emit('virtual_devices', data), {revision:++revision,session});
  };
  await page.goto(url + 'call.html');
  for (const [camera,microphone] of [[true,false],[false,true],[true,true]]) {
    await page.click('#virtualDeviceOpen');
    await page.waitForSelector('#virtualDevicePicker[open]');
    assert(await page.isDisabled('#virtualDeviceRequest'));
    if (camera) await page.check('#virtualCamera');
    if (microphone) await page.check('#virtualMicrophone');
    await page.click('#virtualDeviceRequest');
    await page.waitForSelector('#virtualDeviceBar');
    assert.deepEqual(sent.at(-1), {action:'request',peerId:await page.inputValue('#virtualDevicePeer'),camera,microphone});
    await emit({...session,phase:'active'});
    const detail = await page.textContent('#virtualDeviceDetail');
    assert.equal(detail.includes('OBS Virtual Camera'),camera);
    assert.equal(detail.includes('CABLE Output'),microphone);
    await page.click('#virtualDeviceStop');
    await page.waitForSelector('#virtualDeviceBar',{state:'hidden'});
    assert.deepEqual(sent.at(-1),{action:'stop',id:'local'});
  }
  microphoneError = 'Instala VB-CABLE';
  await page.click('#virtualDeviceOpen');
  await page.waitForSelector('#virtualDevicePicker[open]');
  assert(await page.isDisabled('#virtualMicrophone'));
  assert(await page.isEnabled('#virtualCamera'));
  await page.keyboard.press('Escape');
  await page.setViewportSize({width:320,height:568});
  await page.goto(url + 'index.html');
  const incoming = {incoming:true,phase:'pending',peerName:'Ana',camera:false,microphone:true,id:'incoming'};
  await emit(incoming);
  await page.waitForSelector('#virtualDeviceConsent');
  assert.match(await page.textContent('#virtualConsentCopy'),/Ana quiere usar el micrófono/);
  assert.equal(await page.evaluate(() => document.activeElement.id),'virtualDeviceReject');
  await page.keyboard.press('Escape');
  await page.waitForSelector('#virtualDeviceConsent',{state:'hidden'});
  assert.equal(sent.at(-1).action,'deny');
  await emit({...incoming,id:'next'});
  await page.click('#virtualDeviceAccept');
  await page.waitForSelector('#virtualDeviceBar');
  assert.deepEqual(sent.at(-1),{action:'accept',id:'next'});
  await emit({...incoming,id:'admin',administrator:true,phase:'active'});
  assert(await page.isHidden('#virtualDeviceConsent'));
  assert.match(await page.textContent('#virtualDeviceDetail'),/administrador/);
  await page.evaluate(() => QP.emit('virtual_devices',{revision:1,session:null}));
  assert(await page.isVisible('#virtualDeviceBar'));
  assert(await page.locator('#virtualDeviceBar').evaluate(el => el.scrollWidth <= el.clientWidth));
  await page.click('#virtualDeviceStop');
  await page.waitForSelector('#virtualDeviceBar',{state:'hidden'});
  assert.deepEqual(sent.at(-1),{action:'stop',id:'admin'});
  assert.deepEqual(errors,[]);
} finally { await closeBrowserFixture(browser,server); }

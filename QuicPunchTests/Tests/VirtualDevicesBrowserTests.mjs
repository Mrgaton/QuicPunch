import assert from 'node:assert/strict';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:1100,height:740}});
  page.setDefaultTimeout(7500);
  const errors = [], sent = [];
  page.on('pageerror', e => errors.push(e.message));
  let revision = 0, session = null, microphoneError = null;
  let probes = 0, cameraInstall = null;
  const installs = [];
  const pending = Promise.withResolvers();
  await page.route('**/api/voice/virtual-devices/support', r => ++probes === 1
    ? r.fulfill({status:503, json:{error:'Prueba de disponibilidad'}})
    : r.fulfill({json:{receiver:true, cameraError:cameraInstall && 'Falta ' + cameraInstall, cameraInstall,
      microphoneError, microphoneInstall:microphoneError ? 'vbcable' : null}}));
  await page.route('**/api/voice/virtual-devices/install', async r => {
    const body = r.request().postDataJSON();
    installs.push(body);
    if (installs.length === 1) {
      await pending.promise;
      return r.fulfill({json:{success:false,message:'Se canceló la instalación en Windows.'}});
    }
    if (body.component === 'vbcable') microphoneError = null;
    else cameraInstall = body.component === 'obs' ? 'ffmpeg' : null;
    await r.fulfill({json:{success:true,message:'Instalado.'}});
  });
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
  await page.waitForSelector('#voiceStartCallBtn');
  const opener = page.locator('#virtualDeviceOpen');
  assert.equal(await page.locator('#voiceIdleCallAction #virtualDeviceOpen').count(),0);
  const settings = () => page.click('#voiceScreenSettingsBtn');
  await settings();
  await page.waitForSelector('#mediaAudioPanel #virtualDeviceOpen');
  assert.match(await opener.innerText(),/Cámara y micrófono virtuales/);
  assert.equal(probes, 0, 'Showing the button must not require opening the device inventory');
  await page.click('#virtualDeviceOpen');
  await page.waitForSelector('#virtualDeviceOpen:enabled');
  assert.equal(probes, 1);
  assert(await page.isHidden('#virtualDevicePicker'));
  for (const [camera,microphone] of [[true,false],[false,true],[true,true]]) {
    if (!await opener.isVisible()) await settings();
    await page.click('#virtualDeviceOpen');
    await page.waitForSelector('#virtualDevicePicker[open]');
    assert(await page.isDisabled('#virtualDeviceRequest'));
    if (camera) await page.check('#virtualCamera');
    if (microphone) await page.check('#virtualMicrophone');
    await page.click('#virtualDeviceRequest');
    await page.waitForSelector('#virtualDeviceBar');
    assert(await page.isHidden('#screenShareSettingsModal'));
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
  await settings();
  await page.click('#virtualDeviceOpen');
  await page.waitForSelector('#virtualDevicePicker[open]');
  assert(await page.isDisabled('#virtualMicrophone'));
  assert(await page.isEnabled('#virtualCamera'));
  assert(await page.isHidden('#virtualCameraInstall'));
  await page.check('#virtualCamera');
  const installCable = page.getByRole('button',{name:'Instalar VB-CABLE'});
  const confirm = page.locator('body > dialog[open] .primary');
  await installCable.click();
  await page.waitForSelector('body > dialog[open]');
  assert.match(await page.textContent('body > dialog[open]'),/Install Driver/);
  await page.keyboard.press('Escape');
  await page.waitForSelector('body > dialog[open]', {state:'detached'});
  assert.deepEqual(installs,[]);
  await installCable.click();
  await confirm.click();
  await page.waitForSelector('#virtualMicrophoneInstall[aria-busy=true]');
  assert(await installCable.isDisabled());
  assert(await page.isDisabled('#virtualDeviceRequest'));
  assert.equal(await page.textContent('#virtualDeviceCancel'),'Cerrar');
  pending.resolve();
  await page.waitForSelector('#virtualDeviceHelp[data-error=true]');
  assert.match(await page.textContent('#virtualDeviceHelp'),/canceló/);
  assert(await page.isEnabled('#virtualDeviceRequest'));
  await installCable.click();
  await confirm.click();
  await page.waitForSelector('#virtualMicrophone:enabled');
  assert(await page.isHidden('#virtualMicrophoneInstall'));
  assert(await page.isChecked('#virtualCamera'));
  assert(!(await page.isChecked('#virtualMicrophone')));
  await page.keyboard.press('Escape');
  cameraInstall = 'obs';
  await page.setViewportSize({width:320,height:568});
  await page.click('#virtualDeviceOpen');
  for (const name of ['OBS Studio','FFmpeg']) {
    await page.getByRole('button',{name:'Instalar ' + name}).click();
    await confirm.click();
  }
  await page.waitForSelector('#virtualCamera:enabled');
  assert(await page.locator('#virtualDevicePicker').evaluate(el => el.scrollWidth <= el.clientWidth));
  assert.deepEqual(installs,['vbcable','vbcable','obs','ffmpeg'].map(component => ({component,confirmed:true})));
  await page.setViewportSize({width:1100,height:740});
  await page.keyboard.press('Escape');
  await page.click('#closeScreenModalBtn');
  const peerId = '00000000-0000-0000-0000-000000000002';
  await page.evaluate(peerId => QP.emit('voice_state', {activeCalls:[
    {peerId:'00000000-0000-0000-0000-000000000001',peerName:'Ana',volume:1},
    {peerId,peerName:'Mi ordenador',volume:1}
  ]}), peerId);
  const card = page.locator('[data-call-peer-id="' + peerId + '"]');
  const summary = card.locator('.voice-person-menu > summary');
  const deviceAction = card.getByRole('button',{name:'Usar su cámara o micrófono'});
  assert.equal(await page.locator('.voice-dock #virtualDeviceOpen').count(),0);
  for (const width of [1280,820,320]) {
    await page.setViewportSize({width,height:620});
    await summary.click();
    await deviceAction.waitFor();
    if (width > 760) await page.waitForFunction(() => {
      const menu = document.querySelector('.voice-person-menu[open] .voice-person-popover').getBoundingClientRect();
      return menu.top >= 0 && menu.bottom <= document.querySelector('.voice-dock').getBoundingClientRect().top + 1;
    });
    await deviceAction.click();
    await page.waitForSelector('#virtualDevicePicker[open]');
    assert.equal(await page.inputValue('#virtualDevicePeer'),peerId);
    assert(await page.isDisabled('#virtualDeviceRequest'));
    await page.keyboard.press('Escape');
    assert(await summary.evaluate(el => document.activeElement === el));
  }
  await summary.click();
  await deviceAction.click();
  await page.check('#virtualMicrophone');
  await page.click('#virtualDeviceRequest');
  await page.waitForSelector('#virtualDeviceBar');
  assert.deepEqual(sent.at(-1),{action:'request',peerId,camera:false,microphone:true});
  await page.click('#virtualDeviceStop');
  await page.waitForSelector('#virtualDeviceBar',{state:'hidden'});
  await page.evaluate(() => QP.emit('voice_state', {activeCalls:[]}));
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

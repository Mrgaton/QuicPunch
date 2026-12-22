import assert from 'node:assert/strict';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer(['--interactive','--empty']);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:320,height:350}});
  const invitation = page.getByRole('dialog',{name:'Códigos de invitación'});
  for (const [path, start, picker, add, search] of [
    ['chat.html','chatFirstContactBtn',null,'chatFirstContactBtn',null],
    ['call.html','voiceStartCallBtn','voiceDrawer','voiceAddContactBtn','voiceContactSearch']
  ]) {
    await page.goto(url + path);
    await page.waitForFunction(() => QP.state.status);
    await page.locator('#' + start).click();
    if (picker) {
      await page.waitForFunction(id => document.activeElement?.id === id, add);
      assert.equal(await page.locator('#' + search).isVisible(), false);
      await page.locator('#' + add).click();
    }
    await invitation.waitFor();
    if (picker) assert.equal(await page.locator('#' + picker).isVisible(), false);
    assert.equal(await page.locator('#invitationShare').isVisible(), true);
    await page.evaluate(() => Object.defineProperty(navigator,'clipboard',{configurable:true,value:{writeText:async text=>window.copied=text}}));
    await invitation.getByRole('button',{name:'Copiar invitación WAN'}).click();
    assert.equal(await page.evaluate(()=>window.copied), 'QP://PREVIEW-INVITATION-NOT-A-REAL-TOKEN');
    assert.equal(await invitation.getByRole('button',{name:'Copiar invitación Tor'}).isDisabled(),true);
    assert.ok(await invitation.evaluate(d=>d.scrollWidth<=d.clientWidth));
    assert.equal(new URL(page.url()).pathname, '/' + path);
    await invitation.locator('#connectTokenBtn').click();
    assert.match(await invitation.locator('#connectFeedback').innerText(), /Pega una invitación/);
    await page.keyboard.press('Escape');
    await page.waitForFunction(id => document.activeElement?.id === id, add);
    if (picker) assert.equal(await page.locator('#' + picker).isVisible(), true);
  }
  let respond;
  await page.route('**/api/connect-token', route => { respond = options => route.fulfill(options); });
  await page.locator('#voiceAddContactBtn').click();
  await invitation.locator('#tokenInput').fill('identidad-ficticia');
  const firstSearch = page.waitForRequest('**/api/connect-token');
  await invitation.locator('#connectTokenBtn').click();
  await firstSearch;
  assert.match(await invitation.locator('#connectFeedback').innerText(),/Buscando/);
  assert.equal(await invitation.locator('#tokenInput').inputValue(),'identidad-ficticia');
  await respond({status:504,json:{success:false,error:'Sin respuesta UDP'}});
  await invitation.getByText('Sin respuesta UDP',{exact:true}).waitFor();
  assert.equal(await invitation.locator('#tokenInput').inputValue(),'identidad-ficticia');
  const retry = page.waitForRequest('**/api/connect-token');
  await invitation.getByRole('button',{name:'Reintentar búsqueda'}).click();
  await retry;
  await respond({json:{success:true,certHash:'fixture-pin',isTrusted:false}});
  await invitation.locator('#reviewInvitation').waitFor();
  await page.evaluate(() => {
    const original = QP.getStatus;
    QP.getStatus = async () => ({verifiedContacts:[{id:'offline', name:'Contacto encontrado',certHash:'fixture-pin',isTrusted:false}]});
    window.restoreStatus = () => { QP.getStatus = original; };
  });
  await invitation.locator('#reviewInvitation').click();
  await page.getByRole('dialog',{name:'Revisar identidad'}).waitFor();
  await page.keyboard.press('Escape');
  await page.evaluate(() => restoreStatus());
  assert.match(await invitation.locator('#connectFeedback').innerText(),/Contacto encontrado/);
  assert.equal(await invitation.locator('#tokenInput').inputValue(),'');
  await invitation.locator('#returnFromInvitation').click();
  await page.locator('#voiceDrawer:not([hidden])').waitFor();
  assert.match(await page.url(), /call\.html$/);
  await page.goto(url + 'vpn.html');
  const layout = await page.locator('#lanMaskSummary').evaluate(mask => {
    const range = new Range();
    range.selectNodeContents(mask);
    return {lines:range.getClientRects().length, overflow:document.documentElement.scrollWidth > innerWidth};
  });
  assert.deepEqual(layout,{lines:1,overflow:false});
  console.log('PASS invitation modes, empty selectors, validation, return focus and narrow VPN layout');
} finally {
  await closeBrowserFixture(browser, server);
}

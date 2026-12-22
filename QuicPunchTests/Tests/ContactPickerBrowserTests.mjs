import {launchBrowser,startPreviewServer,closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
import assert from 'node:assert/strict';
const server=startPreviewServer(['--interactive']);
let browser;
try {
  const url=await server.ready;
  browser=await launchBrowser();
  const page=await browser.newPage({viewport:{width:320,height:650}});
  const errors=[];
  page.on('pageerror',error=>errors.push(error.message));
  await page.goto(url+'virtual-disk.html');
  await page.click('#diskShareToggle');
  await page.waitForFunction(()=>document.getElementById('diskRecipient').options.length>1);
  await page.evaluate(()=>{
    const select=document.getElementById('diskRecipient');
    const options=Array.from({length:1000},(_,i)=>new Option(i>=998?'Álex':'Contacto '+i,'key-'+i));
    select.replaceChildren(new Option('Elige un contacto',''),...options);
  });
  await page.click('#diskRecipientChoose');
  const dialog=page.locator('dialog.peer-picker[open]');
  const rows=dialog.getByRole('option');
  assert.equal(await rows.count(),60);
  await dialog.getByRole('combobox').fill('alex');
  assert.equal(await rows.count(),2);
  assert.notEqual(await rows.first().innerText(),await rows.last().innerText());
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Enter');
  assert.equal(await page.inputValue('#diskRecipient'),'key-999');
  await page.click('#diskRecipientChoose');
  await dialog.getByRole('combobox').fill('no coincide');
  await page.keyboard.press('Enter');
  assert.equal(await rows.count(),0);
  assert.ok(await dialog.isVisible());
  assert.equal(await page.evaluate(()=>QP.dismissWorkflowDialog()),true);
  await page.waitForFunction(()=>document.activeElement.id==='diskRecipientChoose');
  assert.equal(await page.inputValue('#diskRecipient'),'key-999');
  assert.deepEqual(errors,[]);
  console.log('PASS 1,000 contacts, accent-insensitive search, duplicate names, keyboard and Android back');
} finally { await closeBrowserFixture(browser,server); }

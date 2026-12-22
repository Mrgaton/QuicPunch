import assert from 'node:assert/strict';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer();
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:1280, height:880}});
  const peerId = '00000000-0000-0000-0000-000000000001';
  const name = 'Proyecto de arquitectura con un nombre especialmente largo.zip';
  const fileId = 'incoming';
  const calls = [], errors = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route(/\/api\/chat\/(download|pause|cancel|open)-file$/, route => {
    calls.push({path:new URL(route.request().url()).pathname, body:route.request().postDataJSON()});
    if (calls.at(-1).body.openFolder === false)
      return route.fulfill({status:404, json:{success:false, error:'File not found on disk.'}});
    return route.fulfill({json:{success:true}});
  });
  await page.goto(url + 'chat.html?peer=' + peerId);
  await page.locator('#messageInput:not([disabled])').waitFor();
  await page.evaluate(({peerId, fileId, name}) => {
    for (const [id, filename, isMe] of [[fileId, name, false], ['outgoing', 'prova paz.pkt', true]]) {
      const offer = {type:'file_offer', fileId:id, name:filename, size:1000, path:isMe ? 'local' : undefined};
      onRealtimeMessage({peerId, msgId:id, message:JSON.stringify(offer), timestampMs:Date.now(), isMe, isConfirmed:true, sender:'Ana'});
    }
  }, {peerId, fileId, name});
  const incoming = page.locator('[data-message-id=incoming]');
  const outgoing = page.locator('[data-message-id=outgoing]');
  const action = label => incoming.getByRole('button', {name:label + ': ' + name, exact:true});
  const emit = (event, data) => page.evaluate(({event, data}) => QP.emit('chat_file_' + event, data),
    {event, data:{peerId, fileId, total:1000, ...data}});
  const checkLayout = async width => {
    await page.setViewportSize({width, height:840});
    const result = await page.locator('#messages').evaluate(box => {
      const buttons = [...box.querySelectorAll('.file-action')];
      return {
        overflow:box.scrollWidth - box.clientWidth,
        clipped:buttons.some(button => {
          const rect = button.getBoundingClientRect(), bubble = button.closest('.message').getBoundingClientRect();
          return rect.left < bubble.left || rect.right > bubble.right;
        }),
        minTarget:Math.min(...buttons.map(b => Math.min(b.offsetWidth, b.offsetHeight))),
        icons:buttons.every(b => b.querySelector('svg use')?.getBBox().width > 0)
      };
    });
    assert.ok(result.overflow <= 1 && !result.clipped, 'Clipped file controls at ' + width);
    assert.ok(result.minTarget >= (width <= 680 ? 44 : 36));
    assert.ok(result.icons, 'Missing button icon');
    assert.equal(await incoming.locator('.file-extension').textContent(), '.zip');
  };

  await action('Descargar').waitFor();
  await checkLayout(1280);
  await checkLayout(390);
  await action('Descargar').click();
  await action('Pausar').waitFor();
  const pause = await action('Pausar').elementHandle();
  await pause.focus();
  await emit('progress', {percent:45, received:450});
  await emit('verifying', {percent:45, received:450});
  assert.ok(await pause.evaluate(button => button === document.activeElement));
  await pause.press('Enter');
  await action('Reanudar').waitFor();
  assert.equal(await incoming.getByRole('progressbar').getAttribute('aria-valuenow'), '45');
  await checkLayout(320);
  await action('Descartar descarga').click();
  await action('Descargar').waitFor();
  await emit('error', {error:'Conexión interrumpida'});
  await action('Reintentar').click();
  await action('Pausar').waitFor();
  await emit('complete', {path:'saved', name});
  await action('Abrir').click();
  await incoming.getByRole('alert').waitFor();
  assert.match(await incoming.getByRole('alert').textContent(), /No se encontró/);
  await action('Mostrar en la carpeta').click();
  await incoming.getByRole('alert').waitFor({state:'hidden'});
  await emit('progress', {fileId:'outgoing', isUpload:true, percent:60, received:600});
  await outgoing.getByRole('button', {name:/Cancelar envío/}).waitFor();
  await emit('sent', {fileId:'outgoing'});
  await outgoing.getByRole('button', {name:/Mostrar en la carpeta/}).click();
  await checkLayout(320);
  assert.deepEqual(calls.map(c => c.path), ['download','pause','cancel','download','open','open','open'].map(kind => '/api/chat/' + kind + '-file'));
  assert.deepEqual(calls[0].body, {peerId, fileId, name, size:1000});
  assert.deepEqual(calls[3].body, calls[0].body);
  assert.deepEqual(calls.slice(4).map(c => c.body), [
    {peerId, fileId, openFolder:false}, {peerId, fileId, openFolder:true}, {peerId, fileId:'outgoing', openFolder:true}
  ]);
  assert.deepEqual(errors, []);
  console.log('PASS chat file controls, focus across progress, pause/discard/retry, open/folder and narrow layouts');
} finally { await closeBrowserFixture(browser, server); }

import assert from 'node:assert/strict';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:1440,height:900}});
  const alice = '00000000-0000-0000-0000-000000000001';
  const bob = '00000000-0000-0000-0000-000000000002';
  const timestamp = Date.now() - 60000;
  const incoming = (msgId, message, index, peerId = alice) => ({peerId, msgId, message, timestampMs:timestamp + index, sender:'Ana', isMe:false});
  const photo = JSON.stringify({type:'image', name:'Foto.png', data:'/api/chat/view-file?fileId=000000000000000000000000000000e1'});
  const outgoing = {peerId:alice, msgId:'photo', message:photo, timestampMs:timestamp + 30, sender:'Tú', isMe:true, isConfirmed:false};
  const history = [incoming('offscreen', photo, 0), ...Array.from({length:24}, (_, index) =>
    incoming(`line-${index}`, `Mensaje ${index + 1}`, index + 1)), outgoing, incoming('other-peer', photo, 32, bob)];
  const readRequests = [];
  await page.route('**/api/chat/messages?**', route => {
    const peerId = new URL(route.request().url()).searchParams.get('peerId');
    return route.fulfill({json:{messages:history.filter(item => item.peerId === peerId), nextBefore:null}});
  });
  await page.route('**/api/chat/view-file?**', async route => route.fulfill({response:await page.request.get(url + 'quicnet-icon.png')}));
  await page.route('**/api/chat/read', route => {
    readRequests.push(route.request().postDataJSON());
    return route.fulfill({json:{success:true}});
  });
  await page.goto(url + 'chat.html?peer=' + alice);
  await page.bringToFront();
  const row = page.locator('[data-message-id="photo"]');
  const receipt = row.locator('.chat-check');
  await receipt.waitFor();
  assert.equal(await receipt.textContent(), 'Enviado');
  await row.locator('img').evaluate(img => { window.originalAttachment = img; });
  const emit = (event, data) => page.evaluate(({event, data}) => QP.emit(event, data), {event, data});
  await emit('chat_read', {peerId:bob, msgIds:['photo']});
  assert.equal(await receipt.getAttribute('data-state'), 'sent');
  await emit('chat_ack', {peerId:alice, msgId:'photo'});
  assert.equal(await receipt.textContent(), 'Entregado');
  await emit('chat_read', {peerId:alice, msgIds:['photo']});
  await emit('chat_ack', {peerId:alice, msgId:'photo'});
  assert.equal(await receipt.textContent(), 'Visto');
  assert.equal(await row.locator('img').evaluate(img => img === window.originalAttachment), true,
    'A receipt replaced the attachment element');

  const reads = () => readRequests.flatMap(request => request.msgIds);
  const box = page.locator('#messages');
  await page.waitForFunction(() => { const node = document.getElementById('messages');
    return node.scrollHeight - node.scrollTop - node.clientHeight <= 1; }, null, {timeout:5000});
  const requestFor = msgId => page.waitForRequest(request => request.url().endsWith('/api/chat/read') &&
    request.postDataJSON().msgIds.includes(msgId));
  const visibleRead = requestFor('new-visible');
  await emit('chat_msg', incoming('new-visible', 'Recibido con el chat abierto', 31));
  await visibleRead;
  assert.equal(reads().includes('offscreen'), false, 'An offscreen attachment was marked as read');
  // Content that grows before its scroll event arrives must not look like the user going up.
  assert.equal(await box.evaluate(async node => {
    node.dispatchEvent(new Event('scroll'));
    const last = node.lastElementChild;
    last.style.minHeight = `${last.offsetHeight + 400}px`;
    node.dispatchEvent(new Event('scroll'));
    for (let i = 0; i < 5; i++) await new Promise(requestAnimationFrame);
    const left = node.scrollHeight - node.scrollTop - node.clientHeight;
    last.style.minHeight = '';
    return left <= 1;
  }), true, 'The chat stopped following the newest message when its content grew');
  const scrolledRead = requestFor('offscreen');
  await box.evaluate(node => { node.scrollTop = 0; });
  await scrolledRead;
  assert.ok(readRequests.every(request => request.peerId === alice));
  assert.equal(reads().includes('other-peer'), false);
  assert.equal(reads().includes('photo'), false, 'The client sent a read receipt for its own message');

  await page.setViewportSize({width:390,height:844});
  await row.scrollIntoViewIfNeeded();
  const bubble = await row.locator('.message').boundingBox();
  const image = await row.locator('img').boundingBox();
  const footer = await row.locator('.message-footer').boundingBox();
  assert.ok(Math.abs(image.x + image.width / 2 - (bubble.x + bubble.width / 2)) < 2);
  assert.ok(footer.y >= image.y + image.height);
  assert.ok(bubble.x >= 0 && bubble.x + bubble.width <= 390);
  await page.screenshot({path:'.artifacts/chat-receipts-mobile.png'});
  console.log('PASS delivery and read receipts, viewport visibility, attachment reuse and mobile alignment');
} finally {
  await closeBrowserFixture(browser, server);
}

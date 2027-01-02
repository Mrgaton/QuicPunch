import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
// Exercise the actual chat picker against fixture contacts; no native app or real peers.

import assert from 'node:assert/strict';
import {writeFile} from 'node:fs/promises';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:1600, height:1000}}), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  const chatPath = '/chat.html?peer=00000000-0000-0000-0000-000000000001';
  await page.goto(new URL(chatPath, url).href);
  await page.waitForFunction(() => !document.getElementById('emojiBtn').disabled);
  const button = page.locator('#emojiBtn'), picker = page.locator('#emojiPopover'), search = page.locator('#emojiSearch');
  const input = page.locator('#messageInput');
  await input.fill('Hola mundo');
  await input.evaluate(node => node.setSelectionRange(5, 10));
  await button.click();
  assert.equal(await search.evaluate(node => node === document.activeElement), true);
  assert.equal(await button.getAttribute('aria-expanded'), 'true');
  await picker.locator('.emoji-section').nth(9).waitFor({state:'attached'});
  assert.ok(await picker.locator('.emoji-item').count() > 1800, 'The picker must offer the whole set');
  const first = picker.locator('.emoji-item').first();
  await search.fill('corazon rojo');
  assert.equal(await first.textContent(), '❤️');
  for (const word of ['café', 'coffee']) {
    await search.fill(word);
    assert.ok((await picker.locator('.emoji-item').allTextContents()).slice(0, 4).includes('☕'), word);
  }
  await search.fill('inexistente');
  assert.equal(await picker.locator('.emoji-item').count(), 0);
  assert.equal(await page.locator('.emoji-empty').isVisible(), true);
  await search.fill('🔥');
  assert.equal(await picker.isVisible(), true, 'Searching must keep the picker open');
  await picker.getByRole('button', {name:'fuego', exact:true}).click();
  assert.equal(await input.inputValue(), 'Hola 🔥');
  assert.equal(await input.evaluate(node => node === document.activeElement), true);
  assert.equal(await picker.isVisible(), false);
  assert.equal(await button.getAttribute('aria-expanded'), 'false');
  await button.click();
  assert.equal(await search.inputValue(), '');
  assert.equal(await picker.locator('.emoji-section').first().locator('.emoji-item').first().textContent(), '🔥', 'The last emoji used comes first');
  // Categories jump to their section, and the skin tone applies to every emoji that accepts it.
  await picker.getByRole('button', {name:'Banderas', exact:true}).click();
  await page.waitForFunction(() => {
    const grid = document.getElementById('emojiGrid').getBoundingClientRect(), flags = document.querySelector('.emoji-section[data-group=Banderas]').getBoundingClientRect();
    return flags.top < grid.bottom && flags.bottom > grid.top;
  });
  await page.locator('#emojiTone').click();
  await page.getByRole('menuitemcheckbox', {name:'Tono oscuro', exact:true}).click();
  await search.fill('pulgar arriba');
  assert.equal(await first.textContent(), '👍🏿');
  await search.press('ArrowDown');
  assert.equal(await first.evaluate(node => node === document.activeElement), true, 'The keyboard reaches the results');
  await page.evaluate(() => localStorage.removeItem('qp_emoji_tone'));
  // Every emoji is drawn by the bundled font, not by the system.
  await page.evaluate(() => document.fonts.load('20px Twemoji', '😀'));
  assert.equal(await page.evaluate(() => document.fonts.check('20px Twemoji', '😀🔥👍🏿🇪🇸')), true);
  await search.fill('');
  await page.locator('#messages').click({position:{x:100,y:80}});
  assert.equal(await picker.isVisible(), false, 'A click on a non-focusable surface must dismiss');
  await button.click(); await input.focus();
  assert.equal(await picker.isVisible(), false, 'Moving keyboard focus outside must dismiss');
  await button.click(); await page.keyboard.press('Escape');
  assert.equal(await picker.isVisible(), false);
  assert.equal(await button.evaluate(node => node === document.activeElement), true);
  await button.click(); await button.click();
  assert.equal(await picker.isVisible(), false, 'The trigger must still toggle closed');
  await button.click(); await page.evaluate(() => window.dispatchEvent(new Event('blur')));
  assert.equal(await picker.isVisible(), false, 'Losing window focus must dismiss');
  await button.click(); await page.evaluate(() => QP.navigate('dashboard'));
  await picker.waitFor({state:'hidden'});
  await page.evaluate(path => QP.navigate(path), chatPath);
  for (const viewport of [{width:2560,height:1440}, {width:1280,height:720}, {width:720,height:450}]) {
    await page.setViewportSize(viewport); await button.click();
    const popup = await picker.boundingBox(), anchor = await button.boundingBox();
    assert.ok(popup.x >= 0 && popup.x + popup.width <= viewport.width && popup.y >= 0 && popup.y + popup.height <= anchor.y, 'Picker must fit above the trigger');
    assert.equal(await picker.evaluate(node => node.scrollWidth <= node.clientWidth), true, 'Picker must not scroll horizontally');
    await search.fill('heart');
    await page.screenshot({path:'.artifacts/emoji-picker-' + viewport.width + '.png'});
    await button.click();
  }
  // Names after a colon, as in other chats.
  await page.setViewportSize({width:1280, height:800});
  const menu = page.locator('#chatEmojiSuggestions'), rows = menu.getByRole('option'), selected = menu.locator('[aria-selected=true]');
  const names = () => menu.locator('.chat-emoji-code').allTextContents();
  await input.fill('');
  await input.pressSequentially('Hola :smil');
  await menu.waitFor();
  assert.deepEqual((await names()).slice(0, 2), [':smile:', ':smiley:']);
  assert.match(await menu.locator('p').textContent(), /:smil$/);
  assert.match(await selected.textContent(), /:smile:/, 'The best match must be ready to choose');
  assert.equal(await input.getAttribute('aria-activedescendant'), 'chatEmojiOption0');
  const box = await menu.boundingBox(), entry = await page.locator('.chat-message-entry').boundingBox();
  assert.ok(box.y >= 0 && box.y + box.height <= entry.y + 1, 'The menu must stay above the message');
  await page.screenshot({path:'.artifacts/emoji-suggestions.png'});
  await input.press('ArrowDown');
  assert.match(await selected.textContent(), /:smiley:/);
  await input.press('ArrowUp'); await input.press('ArrowUp');
  const last = await selected.evaluate(row => { const list = row.parentElement; return row === list.lastElementChild && row.offsetTop + row.offsetHeight <= list.scrollTop + list.clientHeight + 1; });
  assert.equal(last, true, 'The arrows go round and the chosen row stays visible');
  await input.press('ArrowDown'); await input.press('Enter');
  assert.equal(await input.inputValue(), 'Hola 😄 ', 'Enter chooses the emoji, it does not send');
  assert.equal(await menu.isVisible(), false);
  await input.pressSequentially(':corazon'); await menu.waitFor();
  assert.ok((await menu.locator('.chat-emoji-glyph').allTextContents()).includes('❤️'), 'Spanish names work too');
  await rows.nth(1).click();
  assert.equal(await menu.isVisible(), false);
  assert.equal(await input.evaluate(node => node === document.activeElement), true);
  await input.fill(''); await input.pressSequentially(':fire:');
  assert.equal(await input.inputValue(), '🔥 ', 'The whole name between colons becomes the emoji');
  // Two characters open the menu and one does not, also when going back.
  await input.fill(''); await input.pressSequentially(':');
  assert.equal(await menu.isVisible(), false, 'The colon alone opens nothing');
  await input.press('s');
  assert.equal(await menu.isVisible(), false, 'One character opens nothing');
  await input.press('m'); await menu.waitFor();
  await input.press('Backspace');
  assert.equal(await menu.isVisible(), false, 'Back to one character closes it');
  await input.fill(''); await input.pressSequentially(':10'); await menu.waitFor();
  assert.equal((await names())[0], ':100:');
  await input.fill(''); await input.pressSequentially(':+1'); await menu.waitFor();
  assert.ok((await menu.locator('.chat-emoji-glyph').first().textContent()).startsWith('👍'));
  // The one this person uses goes first among equals.
  await input.fill(''); await input.pressSequentially(':smi'); await menu.waitFor();
  await rows.filter({hasText:':smiley:'}).click();
  await input.fill(''); await input.pressSequentially(':smi'); await input.press('Escape');
  assert.equal(await menu.isVisible(), false, 'Escape leaves the text as it is');
  assert.equal(await input.inputValue(), ':smi');
  await input.pressSequentially('l'); await menu.waitFor();
  assert.ok((await names()).slice(0, 2).includes(':smiley:'));
  for (const text of ['10:30', 'https://quic', ':D', ':)', ':-D', ':xD', ':30', 'a:smile', ':xqzw']) {
    await input.fill(''); await input.pressSequentially(text);
    assert.equal(await menu.isVisible(), false, text + ' is not the name of an emoji');
  }
  await page.setViewportSize({width:390, height:700});
  await input.fill(''); await input.pressSequentially(':cat'); await menu.waitFor();
  const narrow = await menu.boundingBox();
  assert.ok(narrow.x >= 0 && narrow.x + narrow.width <= 390 && narrow.y >= 0, 'The menu must fit on a phone');
  await page.screenshot({path:'.artifacts/emoji-suggestions-phone.png'});
  await input.fill('');
  // The photo of each contact, for the notices of the system.
  const endpoint = new URL('/api/app/notice-pictures', url).href;
  let known = {};
  for (let wait = 0; Object.keys(known).length < 2 && wait < 50; wait++) { await page.waitForTimeout(100); known = await (await page.request.get(endpoint)).json(); }
  assert.ok(Object.keys(known).length >= 2 && Object.values(known).every(version => /^[0-9a-f]{16}$/.test(version)), 'Each contact needs its picture');
  const picture = await (await page.request.get(endpoint + '?preview=' + Object.keys(known)[0])).body();
  assert.ok(picture.subarray(1, 4).toString() === 'PNG' && picture.readUInt32BE(16) === 192 && picture.length < 256 * 1024);
  await writeFile('.artifacts/notice-picture.png', picture);
  // The second section gathers what was chosen more than once.
  await page.evaluate(() => { const hand = EmojiPicker.search('thumbsup', 1)[0]; EmojiPicker.used(hand); EmojiPicker.used(hand); });
  await button.click();
  assert.ok((await picker.locator('.emoji-section[data-group="Más usados"] .emoji-item').allTextContents()).some(emoji => emoji.startsWith('👍')));
  await button.click();
  assert.deepEqual(errors, []);
  console.log('PASS emoji picker: suggestions after a colon, full set, categories, recent, skin tone, bundled font, Spanish/English/accent/symbol search, empty results, caret insertion, outside pointer/focus, Escape, trigger, blur, navigation and viewport placement');
} finally { await closeBrowserFixture(browser, server); }

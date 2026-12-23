import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
// Speech to text around the model: consent, download, dictation, voice notes and settings.
// The recognizer is replaced by one that says how much audio it received; no model is needed.

import assert from 'node:assert/strict';
const server = startPreviewServer(['--chat']);
const recognizer = `onmessage = ({data}) => {
  if (data.type === 'load') setTimeout(() => postMessage({type:'ready', engine:data.engine === 'cpu' ? 'wasm' : 'webgpu'}), 50);
  else setTimeout(() => postMessage({type:'result', id:data.id, text:data.pcm.length > 16000 * 60 ? 'demasiado' : 'texto reconocido'}), 20);
};`;
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const context = await browser.newContext({viewport:{width:1100, height:800}}), page = await context.newPage(), errors = [], uploads = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('request', request => { if (request.method() === 'POST' && (request.postDataBuffer()?.length || 0) > 2000) uploads.push(request.url()); });
  await page.route('**/speech-worker.js', route => route.fulfill({contentType:'application/javascript', headers:{'cross-origin-embedder-policy':'require-corp'}, body:recognizer}));
  // A microphone that alternates speech-like noise and silence.
  await page.addInitScript(() => {
    window.speaking = true; window.openMicrophones = 0;
    Object.defineProperty(navigator.mediaDevices, 'getUserMedia', {configurable:true, value:async () => {
      if (window.denyMicrophone) throw new DOMException('no', 'NotAllowedError');
      const audio = new AudioContext(), tone = audio.createOscillator(), level = audio.createGain(), output = audio.createMediaStreamDestination();
      tone.connect(level).connect(output); tone.start();
      const timer = setInterval(() => { level.gain.value = window.speaking ? .4 : 0; }, 20);
      const track = output.stream.getAudioTracks()[0], stop = track.stop.bind(track);
      openMicrophones++;
      track.stop = () => { if (track.readyState === 'live') openMicrophones--; clearInterval(timer); stop(); void audio.close(); };
      return output.stream;
    }});
  });
  await page.goto(url + 'chat.html?peer=00000000-0000-0000-0000-000000000001');
  await page.waitForFunction(() => !document.getElementById('dictateBtn').disabled);
  const input = page.locator('#messageInput'), bar = page.locator('#dictationBar'), dialog = page.locator('.speech-dialog');

  // First use asks before downloading anything.
  await page.locator('#dictateBtn').click(); await dialog.waitFor();
  assert.match(await dialog.textContent(), /237 MB.*Hugging Face/);
  assert.equal((await page.evaluate(() => QP.api('/api/speech'))).downloading, false);
  await dialog.getByRole('button', {name:'Ahora no'}).click(); await dialog.waitFor({state:'detached'});
  assert.equal(await bar.isVisible(), false); assert.equal(await page.evaluate(() => openMicrophones), 0);
  await page.locator('#dictateBtn').click();
  await dialog.getByRole('button', {name:'Descargar 237 MB'}).click();
  await dialog.getByText(/Descargando/).waitFor();
  await bar.waitFor(); // It starts listening as soon as the download ends.

  // Dictated text goes where the cursor was and stays editable.
  await page.locator('#dictationDone').click(); await bar.waitFor({state:'hidden'});
  await input.fill('Antes  después'); await input.evaluate(node => node.setSelectionRange(6, 6));
  await page.locator('#dictateBtn').click(); await bar.waitFor();
  assert.equal(await page.locator('#dictateBtn').getAttribute('aria-pressed'), 'true');
  await page.waitForFunction(() => document.getElementById('messageInput').value === 'Antes texto reconocido después', null, {timeout:15000});
  await page.locator('#dictationCancel').click();
  assert.equal(await input.inputValue(), 'Antes  después', 'Discarding must leave the message as it was');
  assert.equal(await page.evaluate(() => openMicrophones), 0, 'The microphone must be released');
  // Enter sends once the last words have been written.
  await input.fill(''); await page.locator('#dictateBtn').click(); await bar.waitFor(); await page.waitForTimeout(600);
  const before = await page.locator('.message-row').count();
  await input.press('Enter');
  await page.waitForFunction(count => document.querySelectorAll('.message-row').length > count, before);
  assert.match(await page.locator('.message-row').last().textContent(), /texto reconocido/);
  assert.equal(await bar.isVisible(), false);
  // Silence writes nothing, and leaving the conversation turns the microphone off.
  await page.evaluate(() => { speaking = false; });
  await page.locator('#dictateBtn').click(); await bar.waitFor(); await page.waitForTimeout(700);
  assert.equal(await input.inputValue(), '');
  await page.locator('.dm-peer').last().click();
  assert.equal(await page.evaluate(() => openMicrophones), 0); assert.equal(await bar.isVisible(), false);
  await page.locator('.dm-peer').first().click();
  await page.evaluate(() => { denyMicrophone = true; });
  await page.waitForFunction(() => !document.getElementById('dictateBtn').disabled);
  await page.locator('#dictateBtn').click();
  await page.getByText('QuicNet no tiene permiso para usar el micrófono.').first().waitFor();

  // Voice notes are transcribed on request and the text survives new messages.
  const note = page.locator('.message-row:has(.chat-voice-card)').first();
  await note.locator('.chat-transcribe').click();
  await note.getByText('texto reconocido').waitFor();
  assert.equal(await note.locator('.chat-transcribe').isVisible(), false);
  await note.locator('.chat-voice-card').click({button:'right', position:{x:100, y:60}});
  await page.getByRole('menuitem', {name:'Copiar transcripción'}).waitFor(); await page.keyboard.press('Escape');
  await page.evaluate(() => { lastRenderedFingerprint = ''; document.getElementById('messages').replaceChildren(); renderChat(); });
  await note.getByText('texto reconocido').waitFor();
  assert.deepEqual(uploads, [], 'Audio must never leave the page');

  // Settings: engine, delete and download again.
  await page.goto(url + 'settings.html?section=media');
  await page.locator('#speechRemove').waitFor();
  assert.match(await page.locator('#speechState').textContent(), /sin conexión/);
  await page.locator('#speechEngine').selectOption('cpu');
  assert.equal(await page.evaluate(() => localStorage.getItem('qp_speech_engine')), 'cpu');
  await page.evaluate(() => SpeechText.prepare());
  assert.match(await page.locator('#speechEngineHelp').textContent(), /procesador/);
  await page.locator('#speechRemove').click(); await page.locator('dialog[open]').getByRole('button', {name:'Borrar', exact:true}).click();
  await page.locator('#speechDownload').waitFor(); assert.equal(await page.locator('#speechEngine').isVisible(), false);
  await page.locator('#speechDownload').click(); await page.locator('#speechProgress').waitFor();
  await page.locator('#speechCancel').click(); await page.locator('#speechDownload').waitFor();

  assert.deepEqual(errors, []);
  console.log('PASS speech to text: consent, download, dictation at the cursor, discard, send, silence, microphone release and denial, voice note transcription, settings');
} finally { await closeBrowserFixture(browser, server); }

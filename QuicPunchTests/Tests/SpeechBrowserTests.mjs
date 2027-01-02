import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
// Speech to text around the model: consent, download, dictation, voice notes and settings.
// The recognizer is replaced by one that says how much audio it received; no model is needed.

import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {runInNewContext} from 'node:vm';

// Model a microphone stopping 60 ms into an unfinished block.
const blocks = [];
let processor;
runInNewContext(readFileSync(new URL('../../QuicNet.Shared/wwwroot/speech-capture.js', import.meta.url), 'utf8'), {
  sampleRate:16000,
  AudioWorkletProcessor:class { port = {postMessage:message => blocks.push(message)}; },
  registerProcessor:(_, Capture) => { processor = new Capture(); }
});
processor.process([[new Float32Array(1600).fill(.25)]]);
processor.process([[new Float32Array(960).fill(.5)]]);
processor.port.onmessage({data:'flush'});
assert.deepEqual(blocks.map(block => block.tail?.length ?? block.length), [1600, 960]);
assert.equal(blocks[1].type, 'flushed');
assert.equal(blocks[1].tail.at(-1), .5);
assert.equal(processor.process([[new Float32Array(640)]]), false);

const server = startPreviewServer(['--chat']);
const recognizer = `onmessage = ({data}) => {
  if (data.type === 'load') setTimeout(() => postMessage({type:'ready', engine:data.engine === 'cpu' ? 'wasm' : 'webgpu'}), 50);
  else setTimeout(() => postMessage({type:'result', id:data.id, text:data.language === 'en' ? 'Yes, 3,5 now.' : data.pcm.length > 16000 * 60 ? 'demasiado' : 'texto reconocido'}), 20);
};`;
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const context = await browser.newContext({viewport:{width:1100, height:800}, locale:'es-ES',
    userAgent:'Mozilla/5.0 (Linux; Android 15; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Mobile Safari/537.36'}),
    page = await context.newPage(), errors = [], uploads = [];
  page.on('pageerror', error => errors.push(error.message));
  // The page hands the application the pictures for its notices; anything else of this size would be audio.
  page.on('request', request => { if (request.method() === 'POST' && !request.url().includes('/api/app/notice-pictures') &&
    (request.postDataBuffer()?.length || 0) > 2000) uploads.push(request.url()); });
  await page.route('**/speech-worker.js', route => route.fulfill({contentType:'application/javascript', headers:{'cross-origin-embedder-policy':'require-corp'}, body:recognizer}));
  // A microphone that alternates speech-like noise and silence.
  await page.addInitScript(() => {
    window.speaking = true; window.openMicrophones = 0; window.requests = []; window.tails = [];
    const send = Worker.prototype.postMessage;
    Worker.prototype.postMessage = function (message, transfer) {
      if (message.type === 'transcribe') requests.push({language:message.language, context:message.context?.length || 0, samples:message.pcm.length});
      return send.call(this, message, transfer);
    };
    window.AudioWorkletNode = class extends AudioWorkletNode {
      constructor(...args) {
        super(...args);
        this.port.addEventListener('message', ({data}) => { if (data.type === 'flushed') tails.push(data.tail.length); });
      }
    };
    Object.defineProperty(navigator.mediaDevices, 'getUserMedia', {configurable:true, value:async () => {
      if (window.denyMicrophone) throw new DOMException('no', 'NotAllowedError');
      const audio = new AudioContext(), tone = audio.createOscillator(), level = audio.createGain(), output = audio.createMediaStreamDestination();
      level.gain.value = window.speaking ? .4 : 0; // The timer comes late for the first samples.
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
  const input = page.locator('#messageInput'), bar = page.locator('#dictationBar'), setup = page.locator('.speech-setup');

  // First use asks before downloading anything (the dialog itself is covered by SpeechSetupBrowserTests).
  await page.locator('#dictateBtn').click(); await setup.waitFor();
  await setup.getByText(/696 MB desde Hugging Face/).waitFor();
  assert.equal((await page.evaluate(() => QP.api('/api/speech'))).downloading, false);
  await setup.getByRole('button', {name:'Cancelar sin configurar'}).click(); await setup.waitFor({state:'detached'});
  assert.equal(await bar.isVisible(), false); assert.equal(await page.evaluate(() => openMicrophones), 0);
  await page.locator('#dictateBtn').click();
  await setup.getByRole('button', {name:'Descargar 696 MB y dictar'}).click();
  await setup.getByText(/Descargando \d/).waitFor();
  await bar.waitFor(); // It starts listening as soon as the download ends.
  assert.equal(await setup.count(), 0);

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
  const last = await page.evaluate(() => ({samples:requests.at(-1).samples, tail:tails.at(-1)}));
  assert.equal(last.samples % 1600, last.tail, 'Sending must include the final block from the microphone');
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

  // Holding the microphone (or right clicking it) offers the options instead of recording.
  await page.locator('#dictateBtn').click({button:'right'});
  const panel = page.locator('.speech-options');
  await panel.waitFor();
  assert.equal(await bar.isVisible(), false); assert.equal(await page.evaluate(() => openMicrophones), 0);
  const choices = () => page.evaluate(() => JSON.parse(localStorage.getItem('qp_speech_options')));
  await panel.getByLabel('Idioma que hablas').selectOption('en');
  await panel.getByLabel('Escribir puntos, comas y signos').uncheck();
  await panel.getByLabel('Dar la frase por terminada tras una pausa').selectOption('60');
  await panel.getByLabel('Dónde se ejecuta').selectOption('cpu');
  await panel.getByText('Ahora usa el procesador.').waitFor();
  assert.deepEqual(await choices(), {language:'en', device:'cpu', pause:60, denoise:true, punctuation:false, microphone:'', microphoneName:''});
  assert.equal(await page.evaluate(() => SpeechText.transcribe(new Float32Array(16000), {own:true})), 'Yes 3,5 now', 'Decimals survive without punctuation');
  assert.equal((await page.evaluate(() => requests.at(-1))).language, 'en');
  // A recorded sentence accompanies what comes next, without its closing silence.
  await panel.getByRole('button', {name:'Grabar 5 s'}).click();
  await panel.getByText('QuicNet no tiene permiso para usar el micrófono.').waitFor();
  await page.evaluate(() => { denyMicrophone = false; speaking = false; });
  await panel.getByRole('button', {name:'Grabar 5 s'}).click();
  await panel.getByText(/No se ha oído nada/).waitFor({timeout:15000});
  assert.equal(await page.evaluate(() => SpeechText.reference()), null, 'Silence is not a reference');
  await page.evaluate(() => { speaking = true; });
  await panel.getByRole('button', {name:'Grabar 5 s'}).click();
  await panel.getByText(/Guardada en este equipo/).waitFor({timeout:15000});
  assert.equal(await page.evaluate(() => openMicrophones), 0);
  const sample = await page.evaluate(() => SpeechText.reference().length);
  assert.ok(sample > 16000 && sample <= 80000, 'Reference length ' + sample);
  await page.evaluate(() => SpeechText.transcribe(new Float32Array(16000)));
  assert.equal((await page.evaluate(() => requests.at(-1))).context, sample);
  // The other quality is downloaded only on request, and switching back needs no download.
  await panel.getByLabel('Modelo', {exact:true}).selectOption('light');
  await panel.getByRole('button', {name:'Descargar 430 MB'}).click();
  await panel.getByText('En uso.').waitFor();
  await page.keyboard.press('Escape'); await panel.waitFor({state:'detached'});
  await page.evaluate(() => SpeechOptions.open()); await panel.waitFor();
  assert.equal(await panel.getByLabel('Modelo', {exact:true}).inputValue(), 'full');
  await panel.getByText('Ahora usas Ligero.', {exact:false}).waitFor();
  await panel.getByRole('button', {name:'Usar este modelo'}).click();
  await panel.getByText('En uso.').waitFor();
  await panel.getByRole('button', {name:'Borrar'}).click();
  assert.equal(await page.evaluate(() => SpeechText.reference()), null);
  await page.keyboard.press('Escape'); await panel.waitFor({state:'detached'});
  // On a narrow phone screen the panel fits and scrolls inside itself.
  await page.setViewportSize({width:360, height:640});
  await page.evaluate(() => SpeechOptions.open()); await panel.waitFor();
  assert.ok(await panel.evaluate(node => node.scrollWidth <= node.clientWidth && node.getBoundingClientRect().right <= innerWidth));
  if (process.env.QUICNET_SPEECH_SHOTS) {
    await panel.screenshot({path:process.env.QUICNET_SPEECH_SHOTS + '/panel-movil.png'});
    await page.setViewportSize({width:1100, height:900});
    await panel.screenshot({path:process.env.QUICNET_SPEECH_SHOTS + '/panel.png'});
  }
  await page.keyboard.press('Escape'); await panel.waitFor({state:'detached'});
  await page.setViewportSize({width:1100, height:800});

  // Settings: options, delete and download again.
  await page.goto(url + 'settings.html?section=media');
  await page.locator('#speechRemove').waitFor();
  assert.match(await page.locator('#speechState').textContent(), /sin conexión/);
  await page.locator('#speechConfigure').click(); await panel.waitFor();
  await page.keyboard.press('Escape'); await panel.waitFor({state:'detached'});

  // Feedback uses the same local recognizer and keeps the text as an editable draft.
  const feedbackPosts = [];
  await page.route('**/api/app/feedback', async route => {
    if (route.request().method() === 'GET') return route.fulfill({json:{errors:[], limit:5}});
    feedbackPosts.push(route.request().postDataJSON());
    await route.fulfill({status:200, json:{ok:true}});
  });
  await page.locator('#settings-tab-feedback').click();
  await page.getByRole('button', {name:'Idioma y opciones de dictado'}).click();
  await panel.getByLabel('Idioma que hablas').selectOption('es');
  await page.keyboard.press('Escape'); await panel.waitFor({state:'detached'});

  const feedback = page.locator('#feedbackMessage'), feedbackBar = page.locator('#feedbackDictation');
  await feedback.fill('Antes  después');
  await feedback.evaluate(node => node.setSelectionRange(6, 6));
  await page.evaluate(() => { speaking = true; });
  await page.locator('#feedbackDictate').click(); await feedbackBar.waitFor();
  await page.waitForTimeout(500);
  await feedbackBar.getByRole('button', {name:'Listo'}).click();
  await feedbackBar.waitFor({state:'hidden'});
  const comment = 'Antes texto reconocido después';
  assert.equal(await feedback.inputValue(), comment);
  assert.equal(await page.textContent('#feedbackCount'), `${comment.length} / 1000`);
  assert.equal(await page.evaluate(() => sessionStorage.getItem('quicnet.feedbackDraft')), comment);
  assert.equal(await page.evaluate(() => requests.at(-1).language), 'es');
  assert.deepEqual(feedbackPosts, []);
  await page.locator('#sendFeedback').click();
  await page.locator('#feedbackStatus').filter({hasText:'Comentario recibido'}).waitFor();
  assert.deepEqual(feedbackPosts, [{message:comment}]);

  // A nearly full comment keeps the typed text on both sides of the cursor.
  await feedback.fill('x'.repeat(990) + ' fin');
  await feedback.evaluate(node => node.setSelectionRange(990, 990));
  await page.locator('#feedbackDictate').click(); await feedbackBar.waitFor();
  await page.waitForTimeout(500);
  await feedbackBar.getByRole('button', {name:'Listo'}).click();
  await feedbackBar.waitFor({state:'hidden'});
  assert.equal(await feedback.inputValue(), 'x'.repeat(990) + ' texto fin');
  assert.equal(await page.textContent('#feedbackCount'), '1000 / 1000');

  await page.locator('#feedbackDictate').click(); await feedbackBar.waitFor();
  await page.locator('#settings-tab-media').click();
  assert.equal(await page.evaluate(() => openMicrophones), 0);
  assert.equal(await feedbackBar.isVisible(), false);
  assert.deepEqual(uploads, [], 'Dictation audio must stay on the device');

  await page.locator('#speechRemove').click(); await page.locator('dialog[open]').getByRole('button', {name:'Borrar', exact:true}).click();
  await page.locator('#speechDownload').waitFor(); assert.equal(await page.locator('#speechRemove').isVisible(), false);
  await page.locator('#speechDownload').click(); await page.locator('#speechProgress').waitFor();
  await page.locator('#speechCancel').click(); await page.locator('#speechDownload').waitFor();

  assert.deepEqual(errors, []);
  console.log('PASS speech to text: consent, download, dictation at the cursor, discard, send, silence, microphone release and denial, voice note transcription, options panel, reference sentence, quality change, settings');
} finally { await closeBrowserFixture(browser, server); }

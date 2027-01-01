import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
// The setup asked before the first dictation: it only closes with its buttons, keeps nothing when cancelled,
// continues into dictation when confirmed and copes with systems that cannot list or open a microphone.

import assert from 'node:assert/strict';

const server = startPreviewServer(['--chat']);
const recognizer = `onmessage = ({data}) => {
  if (data.type === 'load') setTimeout(() => postMessage({type:'ready', engine:'wasm', problem:'No hay un adaptador compatible.'}), 20);
  else setTimeout(() => postMessage({type:'result', id:data.id, text:'texto reconocido'}), 20);
};`;
// Two microphones whose names are only known once the page has been allowed to listen.
function fakeMicrophones({setup, listed}) {
  if (setup) localStorage.setItem('qp_speech_setup', setup);
  window.openMicrophones = 0; window.constraints = []; window.granted = false;
  window.microphones = listed === false ? [] : [['default', 'Predeterminado'], ['mic-a', 'Micrófono integrado'], ['mic-b', 'Auriculares USB']];
  Object.defineProperty(navigator.mediaDevices, 'enumerateDevices', {configurable:true, value:async () => [
    ...microphones.map(([deviceId, label]) => ({kind:'audioinput', deviceId:granted ? deviceId : '', label:granted ? label : ''})),
    {kind:'audiooutput', deviceId:'speaker', label:'Altavoces'}
  ]});
  Object.defineProperty(navigator.mediaDevices, 'getUserMedia', {configurable:true, value:async ({audio}) => {
    if (window.denyMicrophone) throw new DOMException('no', window.denyMicrophone);
    const wanted = audio.deviceId?.exact || '';
    constraints.push(wanted);
    if (wanted && !microphones.some(([id]) => id === wanted)) throw new DOMException('no', 'OverconstrainedError');
    granted = true;
    const context = new AudioContext(), tone = context.createOscillator(), output = context.createMediaStreamDestination();
    tone.connect(output); tone.start();
    const track = output.stream.getAudioTracks()[0], stop = track.stop.bind(track);
    openMicrophones++;
    track.stop = () => { if (track.readyState === 'live') openMicrophones--; stop(); void context.close(); };
    return output.stream;
  }});
}

let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const errors = [];
  async function open({path = 'chat.html?peer=00000000-0000-0000-0000-000000000001', viewport = {width:1100, height:800}, ...fake} = {}) {
    const context = await browser.newContext({viewport, locale:'es-ES', hasTouch:viewport.width < 600}), page = await context.newPage();
    page.on('pageerror', error => errors.push(error.message));
    await page.route('**/speech-worker.js', route => route.fulfill({contentType:'application/javascript', headers:{'cross-origin-embedder-policy':'require-corp'}, body:recognizer}));
    // Only the first load sets the marker: a reload keeps what the application saved.
    await page.addInitScript(fake => { if (sessionStorage.getItem('seeded')) fake.setup = ''; sessionStorage.setItem('seeded', '1'); (new Function('return ' + fake.source)())(fake); },
      {...fake, source:fakeMicrophones.toString()});
    await page.goto(url + path);
    if (path.startsWith('chat')) await page.waitForFunction(() => !document.getElementById('dictateBtn').disabled);
    return page;
  }
  const stored = (page, key) => page.evaluate(key => localStorage.getItem(key), key);
  const shot = async (page, name) => { if (process.env.QUICNET_SPEECH_SHOTS) await page.screenshot({path:`${process.env.QUICNET_SPEECH_SHOTS}/${name}.png`}); };
  const speech = (page) => page.evaluate(() => QP.api('/api/speech'));

  const first = await open();
  const dialog = first.getByRole('dialog', {name:'Configura el dictado'}), bar = first.locator('#dictationBar');
  const microphone = dialog.getByLabel('Micrófono', {exact:true}), language = dialog.getByLabel('Idioma que hablas');
  const cancel = dialog.getByRole('button', {name:'Cancelar sin configurar'});

  // Transcribing a voice note is not dictating: it keeps its short download notice.
  await first.locator('.chat-transcribe').first().click();
  await first.locator('.speech-dialog').getByRole('button', {name:'Ahora no'}).click();
  assert.equal(await dialog.count(), 0);

  await first.locator('#dictateBtn').click(); await dialog.waitFor();
  assert.equal(await first.evaluate(() => document.activeElement.id), 'speechSetupMicrophone', 'The keyboard starts at the first choice');
  await first.waitForFunction(() => openMicrophones === 1 && document.querySelector('#speechSetupMicrophone').options.length === 3);
  assert.deepEqual(await microphone.locator('option').allTextContents(), ['Predeterminado del sistema', 'Micrófono integrado', 'Auriculares USB']);
  assert.equal(await language.inputValue(), 'es');
  await microphone.selectOption('mic-b');
  await first.waitForFunction(() => constraints.at(-1) === 'mic-b' && openMicrophones === 1);
  await language.selectOption('fr');
  await shot(first, 'asistente-escritorio');

  // Neither Escape, repeated, nor a click outside, nor Android «back», nor a forced close get out of it.
  await first.keyboard.press('Escape'); await first.keyboard.press('Escape'); await first.keyboard.press('Escape');
  assert.equal(await dialog.isVisible(), true);
  await dialog.getByText('Para salir, elige «Cancelar sin configurar»').waitFor();
  await first.mouse.click(5, 5);
  assert.equal(await first.evaluate(() => QP.dismissWorkflowDialog()), true);
  await first.evaluate(() => document.querySelector('.speech-setup').close());
  await first.waitForFunction(() => document.querySelector('.speech-setup')?.open);
  await first.mouse.click(5, 5);
  assert.equal(await dialog.isVisible(), true);
  assert.equal(await first.evaluate(() => openMicrophones), 1);

  // Cancelling keeps nothing and releases the microphone.
  await cancel.click(); await dialog.waitFor({state:'detached'});
  await first.waitForFunction(() => openMicrophones === 0);
  assert.equal(await bar.isVisible(), false);
  assert.equal(await stored(first, 'qp_speech_setup'), 'pending');
  assert.equal(await stored(first, 'qp_speech_options'), null);
  assert.equal(await first.evaluate(() => QP.dismissWorkflowDialog()), false, '«Back» recovers its usual behaviour');

  // A download can be cancelled with the setup, or left running behind.
  await first.locator('#dictateBtn').click(); await dialog.waitFor();
  assert.equal(await language.inputValue(), 'es', 'The cancelled language was not kept');
  await dialog.getByRole('button', {name:'Descargar 696 MB y dictar'}).click();
  await dialog.getByText(/Descargando \d/).waitFor();
  assert.equal(await first.evaluate(() => openMicrophones), 0, 'A long download does not keep listening');
  assert.equal(await dialog.getByRole('button', {name:'Descargando…'}).isDisabled(), true);
  await cancel.click(); await dialog.waitFor({state:'detached'});
  await first.waitForFunction(() => !SpeechText.status.downloading);
  assert.equal((await speech(first)).installed, false);
  await first.locator('#dictateBtn').click(); await dialog.waitFor();
  await dialog.getByLabel('Modelo de reconocimiento').selectOption('light');
  await dialog.getByRole('button', {name:'Descargar 430 MB y dictar'}).click();
  await dialog.getByRole('button', {name:'Seguir en segundo plano'}).click();
  await dialog.waitFor({state:'detached'});
  assert.equal(await stored(first, 'qp_speech_setup'), 'done');
  assert.equal(await bar.isVisible(), false);
  await first.waitForFunction(() => SpeechText.status.installed, null, {timeout:15000});

  // Whoever already had the model before this setup existed goes straight to dictating.
  const existing = await open();
  await existing.locator('#dictateBtn').click();
  await existing.locator('#dictationBar').waitFor();
  assert.equal(await existing.locator('.speech-setup').count(), 0);
  assert.equal(await stored(existing, 'qp_speech_setup'), 'existing');
  await existing.close();

  // Confirming with the keyboard saves and dictates at once, with the chosen microphone.
  const confirmed = await open({setup:'pending', viewport:{width:390, height:700}});
  const narrow = confirmed.getByRole('dialog', {name:'Configura el dictado'});
  await confirmed.locator('#dictateBtn').click(); await narrow.waitFor();
  await confirmed.waitForFunction(() => document.querySelector('#speechSetupMicrophone').options.length === 3);
  await narrow.getByLabel('Micrófono', {exact:true}).selectOption('mic-a');
  await narrow.getByLabel('Idioma que hablas').selectOption('it');
  assert.ok(await narrow.evaluate(node => {
    const box = node.getBoundingClientRect();
    return node.scrollWidth <= node.clientWidth && box.left >= 0 && box.right <= innerWidth && box.bottom <= innerHeight;
  }), 'The dialog fits a narrow phone');
  const confirm = narrow.getByRole('button', {name:'Descargar 696 MB y dictar'}).or(narrow.getByRole('button', {name:'Empezar a dictar'}));
  assert.ok(await confirm.evaluate(node => node.getBoundingClientRect().bottom <= innerHeight), 'The buttons stay in sight');
  await shot(confirmed, 'asistente-movil');
  await narrow.locator('.speech-setup-footer').scrollIntoViewIfNeeded();
  await narrow.evaluate(node => node.scrollTo(0, node.scrollHeight));
  await shot(confirmed, 'asistente-movil-final');
  await confirm.focus(); await confirmed.keyboard.press('Enter');
  await confirmed.locator('#dictationBar').waitFor();
  assert.equal(await narrow.count(), 0);
  assert.equal(await confirmed.evaluate(() => constraints.at(-1)), 'mic-a');
  const options = JSON.parse(await stored(confirmed, 'qp_speech_options'));
  assert.deepEqual([options.language, options.microphone, options.microphoneName], ['it', 'mic-a', 'Micrófono integrado']);
  await confirmed.locator('#dictationCancel').click();
  await confirmed.waitForFunction(() => openMicrophones === 0);

  // Not asked again; a microphone that changed its identifier is found by name, a missing one is replaced.
  await confirmed.reload();
  await confirmed.waitForFunction(() => !document.getElementById('dictateBtn').disabled);
  await confirmed.evaluate(() => { granted = true; microphones = [['default', 'Predeterminado'], ['mic-new', 'Micrófono integrado']]; });
  await confirmed.locator('#dictateBtn').click(); await confirmed.locator('#dictationBar').waitFor();
  assert.equal(await narrow.count(), 0);
  assert.equal(await confirmed.evaluate(() => constraints.at(-1)), 'mic-new');
  await confirmed.locator('#dictationCancel').click();
  await confirmed.evaluate(() => { microphones = [['default', 'Predeterminado']]; });
  await confirmed.locator('#dictateBtn').click(); await confirmed.locator('#dictationBar').waitFor();
  await confirmed.getByText('El micrófono elegido no está disponible.', {exact:false}).waitFor();
  assert.equal(await confirmed.evaluate(() => constraints.at(-1)), '');
  await confirmed.locator('#dictationCancel').click();
  // The options panel changes it later, and greys out what cannot be chosen.
  await confirmed.evaluate(() => SpeechOptions.open());
  const panel = confirmed.locator('.speech-options');
  await panel.getByText('Micrófono integrado (no disponible)').waitFor({state:'attached'});
  await panel.getByText('Sin tarjeta gráfica compatible').waitFor();
  assert.equal(await panel.getByLabel('Dónde se ejecuta').isDisabled(), true);
  await panel.getByLabel('Micrófono', {exact:true}).selectOption('');
  assert.equal(JSON.parse(await stored(confirmed, 'qp_speech_options')).microphone, '');
  await shot(confirmed, 'opciones-movil');
  await panel.getByText('Sin tarjeta gráfica compatible').scrollIntoViewIfNeeded();
  await shot(confirmed, 'opciones-sin-grafica');
  await confirmed.close();

  // A WebView that cannot list microphones (as WebKitGTK may) greys the choice and still works.
  const unlisted = await open({setup:'pending', listed:false});
  const plain = unlisted.getByRole('dialog', {name:'Configura el dictado'});
  await unlisted.locator('#dictateBtn').click(); await plain.waitFor();
  await plain.getByText('Se usa el del sistema').waitFor();
  assert.equal(await plain.getByLabel('Micrófono', {exact:true}).isDisabled(), true);
  assert.equal(await plain.getByRole('button', {name:'Detener prueba'}).isEnabled(), true);
  await shot(unlisted, 'asistente-sin-lista');
  await plain.getByRole('button', {name:'Empezar a dictar'}).click();
  await unlisted.locator('#dictationBar').waitFor();
  await unlisted.close();

  // A failed start of the download offers to try again instead of waiting for ever.
  const failing = await open({setup:'pending'});
  await failing.route('**/api/speech/install*', route => route.fulfill({status:500, json:{ok:false, error:'Sin espacio.'}}));
  await failing.route('**/api/speech', async route => {
    const status = await (await route.fetch()).json();
    await route.fulfill({json:{...status, installed:false, quality:'', qualities:status.qualities.map(entry => ({...entry, installed:false}))}});
  });
  const retry = failing.getByRole('dialog', {name:'Configura el dictado'});
  await failing.locator('#dictateBtn').click(); await retry.waitFor();
  await retry.getByRole('button', {name:/^Descargar .* y dictar$/}).click();
  await retry.getByText('No se pudo iniciar la descarga.', {exact:false}).waitFor();
  assert.equal(await retry.getByRole('button', {name:/^Reintentar la descarga/}).isEnabled(), true);
  await retry.getByRole('button', {name:'Cancelar sin configurar'}).click();
  await failing.close();

  // Without permission or without a microphone it says why, and the feedback form asks the same.
  const denied = await open({setup:'pending', path:'settings.html?section=feedback'});
  const blocked = denied.getByRole('dialog', {name:'Configura el dictado'});
  await denied.evaluate(() => { window.denyMicrophone = 'NotAllowedError'; });
  await denied.locator('#feedbackDictate').click(); await blocked.waitFor();
  await blocked.getByText('QuicNet no tiene permiso para usar el micrófono.').waitFor();
  await denied.evaluate(() => { window.denyMicrophone = 'NotFoundError'; });
  await blocked.getByRole('button', {name:'Probar micrófono'}).click();
  await blocked.getByText('Sin micrófono', {exact:true}).waitFor();
  await denied.evaluate(() => { window.denyMicrophone = ''; });
  await blocked.getByRole('button', {name:'Probar micrófono'}).click();
  await denied.waitForFunction(() => !document.querySelector('#speechSetupMicrophone').disabled && openMicrophones === 1);
  await blocked.getByRole('button', {name:'Empezar a dictar'}).click();
  await denied.locator('#feedbackDictation').waitFor();

  // Settings can repeat it: cancelling keeps what there was, saving does not start dictating.
  const again = await open({path:'settings.html?section=media', viewport:{width:390, height:700}});
  await again.evaluate(() => {
    localStorage.setItem('qp_speech_setup', 'done');
    localStorage.setItem('qp_speech_options', JSON.stringify({language:'de', microphone:'mic-a', microphoneName:'Micrófono integrado'}));
  });
  await again.reload();
  const button = again.getByRole('button', {name:'Repetir la configuración'});
  const review = again.getByRole('dialog', {name:'Configura el dictado'});
  await button.scrollIntoViewIfNeeded();
  await shot(again, 'ajustes-movil');
  await button.click(); await review.waitFor();
  await again.waitForFunction(() => document.querySelector('#speechSetupMicrophone').value === 'mic-a');
  assert.equal(await review.getByLabel('Idioma que hablas').inputValue(), 'de');
  assert.equal(await review.getByText('Es la primera vez', {exact:false}).count(), 0);
  const before = await stored(again, 'qp_speech_options');
  await review.getByLabel('Idioma que hablas').selectOption('fr');
  await review.getByLabel('Micrófono', {exact:true}).selectOption('mic-b');
  await again.keyboard.press('Escape');
  await review.getByText('Para salir, elige «Cancelar sin cambios»', {exact:false}).waitFor();
  await review.getByRole('button', {name:'Cancelar sin cambios'}).click(); await review.waitFor({state:'detached'});
  assert.equal(await stored(again, 'qp_speech_options'), before);
  assert.equal(await stored(again, 'qp_speech_setup'), 'done');
  await again.waitForFunction(() => openMicrophones === 0);
  await button.click(); await review.waitFor();
  await review.getByLabel('Idioma que hablas').selectOption('fr');
  await review.getByRole('button', {name:'Guardar', exact:true}).click(); await review.waitFor({state:'detached'});
  assert.equal(JSON.parse(await stored(again, 'qp_speech_options')).language, 'fr');
  await again.waitForFunction(() => openMicrophones === 0);
  assert.equal(await again.locator('#feedbackDictation').isVisible(), false);
  await again.close();

  assert.deepEqual(errors, []);
  console.log('PASS first dictation setup: microphone and level test, no accidental exit, cancel, download, background, existing users, keyboard, phone, unavailable microphones');
} finally { await closeBrowserFixture(browser, server); }

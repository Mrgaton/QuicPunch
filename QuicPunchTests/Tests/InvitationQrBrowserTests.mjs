import assert from 'node:assert/strict';
import {readFile, mkdir} from 'node:fs/promises';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer(['--interactive']);
const WAN = 'QP://' + 'Bz9kQ2xhdWRl'.repeat(5), TOR = 'QP://' + 'fm9uaW9uLXRvcg'.repeat(7);
let browser;
try {
  await mkdir('.artifacts', {recursive:true});
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:1280, height:860}, acceptDownloads:true}), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.goto(url);
  await page.waitForFunction(() => QP.state.status && QP.isWsConnected);
  const dialog = page.locator('#addContactDialog');
  const setNetworks = (wan, tor) => page.evaluate(({wan, tor}) => {
    window.qrStatus = {...(window.qrStatus || QP.state.status), wan:{desiredEnabled:!!wan, isStarted:!!wan}, tor:{desiredEnabled:!!tor, isStarted:!!tor}};
    qrStatus.node = {...qrStatus.node, wanToken:wan, torToken:tor};
    QP.getStatus = async () => qrStatus;
    QP.emit('status_updated', qrStatus);
  }, {wan, tor});
  // Lo que ve una cámara: la imagen dibujada, leída de nuevo.
  const shownCode = () => page.evaluate(async () => {
    const image = new Image();
    image.src = 'data:image/svg+xml,' + encodeURIComponent(new XMLSerializer().serializeToString(document.querySelector('#ownQr svg')).replace('<svg', '<svg width="500" height="500"'));
    await image.decode();
    const canvas = Object.assign(document.createElement('canvas'), {width:500, height:500}), context = canvas.getContext('2d');
    context.drawImage(image, 0, 0);
    return QuicNetQrReader.readFrame(context.getImageData(0, 0, 500, 500));
  });
  const asLink = code => code.replace('QP://', 'qp://');

  await setNetworks(WAN, TOR);
  await page.locator('#contactCodeTrigger').click();
  assert.equal(await page.locator('#ownQr svg').count(), 0, 'The QR is drawn only when asked for');
  await dialog.getByRole('button', {name:'Mi código', exact:true}).click();
  assert.equal(await page.locator('#ownQr svg').count(), 1);
  assert.equal(await shownCode(), asLink(WAN));
  assert.match(await page.locator('#ownCodeHelp').textContent(), /direcciones de red.*ambas son tuyas/);
  await dialog.getByRole('button', {name:'Tor', exact:true}).click();
  assert.equal(await page.locator('#ownQr svg').count(), 1, 'One identity at a time');
  assert.equal(await shownCode(), asLink(TOR));
  assert.equal(await page.locator('#ownCode').inputValue(), TOR);
  assert.match(await page.locator('#ownCodeHelp').textContent(), /No incluye tu dirección IP/);
  await page.screenshot({path:'.artifacts/invitation-qr-desktop.png'});

  // Un código nuevo sustituye al dibujado sin cerrar el diálogo.
  await setNetworks(WAN, TOR + 'nuevo');
  assert.equal(await shownCode(), asLink(TOR) + 'nuevo');
  await setNetworks(WAN, '');
  assert.equal(await page.locator('#ownQr svg').count(), 0);
  assert.match(await page.locator('#ownQr').textContent(), /Tor no está activo/);
  assert.equal(await page.locator('#copyOwnQr').isDisabled(), true);
  await setNetworks(WAN, TOR);

  // La imagen copiada y la guardada se leen igual y contienen solo la identidad elegida.
  await page.evaluate(() => Object.defineProperty(navigator, 'clipboard', {configurable:true, value:{
    write:async items => { window.copiedImage = await items[0].getType('image/png'); }, readText:async () => '',
    read:async () => [new ClipboardItem({'image/png':copiedImage})] }}));
  await page.locator('#copyOwnQr').click();
  await page.waitForFunction(() => window.copiedImage);
  assert.equal(await page.evaluate(() => QuicNetQrReader.readImage(copiedImage)), asLink(TOR));
  const download = page.waitForEvent('download');
  await dialog.getByRole('button', {name:'Guardar', exact:true}).click();
  const saved = await download;
  assert.equal(saved.suggestedFilename(), 'quicnet-tor.png');
  const savedImage = await readFile(await saved.path());
  // El servidor local admite 128 KB por solicitud, también con el código más largo.
  assert.ok(await page.evaluate(async () => (await QuicNetQr.png('x'.repeat(900), 'QuicNet')).size * 4 / 3 < 120 * 1024), 'The shared image fits in one request');

  // En Android se ofrece al sistema, con el aviso de salida de Tor delante.
  const shares = [];
  await page.route('**/api/app/share-image', route => {
    const body = route.request().postDataJSON();
    shares.push(body);
    return body.outsideTor ? route.fulfill({status:204}) :
      route.fulfill({status:409, json:{success:false, outsideTor:{ticket:'t', waitMs:100, kind:'share', target:'quicnet-qr.png'}}});
  });
  await page.evaluate(() => { QP.capabilities.platform = 'android'; QP.invitationCodes.show('own'); });
  await dialog.getByRole('button', {name:'Compartir', exact:true}).click();
  await page.getByRole('dialog', {name:'¿Compartir tu código fuera de Tor?'}).getByRole('button', {name:'Compartir fuera de Tor'}).click();
  await page.waitForFunction(() => !document.getElementById('sendOwnQr').disabled);
  assert.equal(shares.length, 2);
  assert.equal(Buffer.from(shares[1].image, 'base64').subarray(1, 4).toString(), 'PNG');
  await page.evaluate(() => { QP.capabilities.platform = 'desktop'; });

  // Leer una imagen busca al contacto sin otro paso.
  const searches = [];
  await page.route('**/api/connect-token', route => { searches.push(route.request().postDataJSON().token); return route.fulfill({json:{success:true, certHash:'pin', isTrusted:false}}); });
  await dialog.getByRole('button', {name:'Añadir a alguien'}).click();
  const searched = async count => { while (searches.length < count) await page.waitForTimeout(25); await page.waitForFunction(() => !document.getElementById('tokenInput').readOnly); };
  await page.locator('#invitationImage').setInputFiles({name:'qr.png', mimeType:'image/png', buffer:savedImage});
  await page.locator('#reviewInvitation').waitFor();
  assert.deepEqual(searches, [asLink(TOR)]);
  await page.locator('#pasteClipboardBtn').click();
  await searched(2);
  assert.deepEqual(searches, [asLink(TOR), asLink(TOR)], 'A copied picture is read too');
  const foreign = await page.evaluate(async () => [...new Uint8Array(await (await QuicNetQr.png('https://example.com', 'x')).arrayBuffer())]);
  await page.locator('#invitationImage').setInputFiles({name:'web.png', mimeType:'image/png', buffer:Buffer.from(foreign)});
  await page.getByText('Este QR no es una invitación de QuicNet.').waitFor();
  assert.equal(searches.length, 2);

  // La cámara: primero otro QR, después la invitación. Al acabar se apaga.
  await page.evaluate(() => {
    const canvas = Object.assign(document.createElement('canvas'), {width:1280, height:720}), context = canvas.getContext('2d');
    window.showToCamera = async text => { window.cameraImage = await createImageBitmap(await QuicNetQr.png(text, 'x')); };
    setInterval(() => {
      context.fillStyle = '#556'; context.fillRect(0, 0, 1280, 720);
      if (window.cameraImage) { context.save(); context.translate(640, 360); context.rotate(.2); context.drawImage(cameraImage, -230, -245, 460, 490); context.restore(); }
    }, 50);
    window.cameras = [];
    Object.defineProperty(navigator.mediaDevices, 'getUserMedia', {configurable:true, value:async options => {
      if (window.cameraFailure) throw new DOMException('', cameraFailure);
      const stream = canvas.captureStream(20); cameras.push({options, track:stream.getTracks()[0]}); return stream;
    }});
  });
  const scanButton = dialog.getByRole('button', {name:'Escanear QR'});
  await scanButton.click();
  await page.getByText('Encuadra el código QR de la otra persona.').waitFor();
  assert.equal(await page.evaluate(() => cameras[0].options.video.facingMode.ideal), 'environment');
  await page.evaluate(() => showToCamera('https://example.com'));
  await page.getByText('Este QR no es una invitación de QuicNet.').waitFor();
  assert.equal(await page.locator('#reviewInvitation').isVisible(), false, 'A previous result does not stay under the camera');
  await page.screenshot({path:'.artifacts/invitation-scan-desktop.png'});
  await page.evaluate(code => showToCamera(code), asLink(WAN));
  await searched(3);
  assert.equal(searches.at(-1), asLink(WAN));
  assert.equal(await page.evaluate(() => cameras[0].track.readyState), 'ended');
  assert.equal(await page.locator('#invitationForm').isVisible(), true);

  // Cancelar, cambiar de vista, atrás en Android y cerrar también apagan la cámara.
  await page.evaluate(() => { cameraImage = null; });
  const off = index => page.evaluate(index => cameras[index].track.readyState, index);
  const scan = async () => { await scanButton.click(); await page.getByText('Encuadra el código QR de la otra persona.').waitFor(); };
  await scan(); await dialog.getByRole('button', {name:'Cancelar'}).click(); assert.equal(await off(1), 'ended');
  assert.ok(await scanButton.evaluate(button => button === document.activeElement));
  await scan(); await dialog.getByRole('button', {name:'Mi código', exact:true}).click(); assert.equal(await off(2), 'ended');
  await dialog.getByRole('button', {name:'Añadir a alguien'}).click();
  await scan(); assert.equal(await page.evaluate(() => QP.dismissWorkflowDialog()), true); assert.equal(await off(3), 'ended');
  assert.equal(await dialog.evaluate(node => node.open), true, 'Back leaves the scanner first');
  await scan(); await page.locator('#closeAddContact').click();
  await page.waitForFunction(() => cameras[4].track.readyState === 'ended');
  await page.locator('#contactCodeTrigger').click();
  await page.evaluate(() => { cameraFailure = 'NotAllowedError'; });
  await scanButton.click();
  await page.getByText(/No hay permiso para usar la cámara/).waitFor();
  assert.equal(await page.locator('#invitationForm').isVisible(), true);
  await page.evaluate(() => { cameraFailure = null; });
  await page.locator('#closeAddContact').click();

  // Solo Tor: se abre directamente con esa identidad.
  await page.reload();
  await page.waitForFunction(() => QP.state.status && QP.isWsConnected);
  await page.evaluate(() => { delete window.qrStatus; });
  await setNetworks('', TOR);
  await page.locator('#contactCodeTrigger').click();
  await dialog.getByRole('button', {name:'Mi código', exact:true}).click();
  assert.equal(await shownCode(), asLink(TOR));
  await page.keyboard.press('Escape');

  // Móvil táctil: sin teclado al abrir, todo a la vista y sin desbordar.
  for (const [width, height] of [[390, 844], [320, 568]]) {
    const phone = await browser.newPage({viewport:{width, height}, hasTouch:true, isMobile:true, deviceScaleFactor:2});
    phone.on('pageerror', error => errors.push(error.message));
    await phone.goto(url);
    await phone.waitForFunction(() => QP.state.status && QP.isWsConnected);
    await phone.evaluate(({wan, tor}) => {
      const status = {...QP.state.status, wan:{isStarted:true}, tor:{isStarted:true}};
      status.node = {...status.node, wanToken:wan, torToken:tor}; QP.getStatus = async () => status; QP.emit('status_updated', status);
    }, {wan:WAN, tor:TOR});
    await phone.locator('#contactCodeTrigger').tap();
    assert.ok(await phone.locator('#scanInvitationBtn').evaluate(button => button === document.activeElement), 'Opening must not raise the keyboard');
    await phone.screenshot({path:`.artifacts/invitation-add-${width}.png`});
    await phone.getByRole('button', {name:'Mi código', exact:true}).tap();
    assert.ok(await phone.locator('#addContactDialog').evaluate(node => node.scrollWidth <= node.clientWidth), 'Overflow at ' + width);
    const box = await phone.locator('#ownQr').boundingBox();
    assert.ok(box.width >= 200 && box.y + box.height <= height, 'The whole QR is visible at ' + width);
    await phone.screenshot({path:`.artifacts/invitation-qr-${width}.png`});
    await phone.close();
  }
  assert.deepEqual(errors, []);
  console.log('PASS invitation QR: one identity at a time, copied, saved and shared images, camera, pictures, permissions and touch layout');
} finally { await closeBrowserFixture(browser, server); }

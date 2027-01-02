import {readVoiceSource} from '../Fixtures/VoiceSource.mjs';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
// Real media studio with fixture responses: no installation, microphone or screen capture.

import assert from 'node:assert/strict';
import {mkdirSync} from 'node:fs';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({ viewport: { width: 1280, height: 900 }, permissions: ['clipboard-read', 'clipboard-write'] }), errors = [];
  page.on('pageerror', error => errors.push(error.message));
  let installed = false, platform = 'windows', linuxSession = null, refreshes = 0, installs = 0, capture;
  let completeInstall;
  const installReply = new Promise(resolve => { completeInstall = resolve; });
  await page.route('**/voice.js', route => route.fulfill({ contentType: 'text/javascript', body: readVoiceSource().replace(/\}\)\(\);\s*$/, `window.testFfmpeg = { load: loadNativeCapabilities, prime() { voiceStatus = { ...(voiceStatus || {}), activeVoiceCalls: [{peerId:'fixture',peerName:'Prueba'}] }; voiceState.activeCalls = [{peerId:'fixture',peerName:'Prueba'}]; renderVoice(); }, open() { openScreenSettingsModal(); }, close: closeScreenSettingsModal, stop: stopScreenShare }; })();`) }));
  await page.route('**/api/voice/state', route => route.fulfill({ json: { activeCalls: [{ peerId: 'fixture', peerName: 'Prueba' }], backendName: 'Fixture', masterVolume: 1 } }));
  await page.route('**/api/voice/media-capabilities*', route => {
    if (route.request().url().includes('refresh=1')) refreshes++;
    const windows = platform === 'windows';
    const android = platform === 'android';
    const ffmpeg = { platform, system: windows ? 'Windows' : android ? 'Android' : 'Fedora Linux', installed: installed || android,
      nativeCaptureSupported: windows || android || !!linuxSession, version: installed ? 'ffmpeg version fixture' : null, canInstallWithWinGet: windows && !installed,
      captureBackend: linuxSession, canInstallForUser: !!linuxSession && !installed, canChooseExecutable: !!linuxSession,
      options: platform === 'android' || installed ? [] : [{ title: windows ? 'WinGet · yt-dlp.FFmpeg (recomendado)' : 'Fedora', command: windows ? 'winget install --id yt-dlp.FFmpeg --exact --source winget' : 'sudo dnf install ffmpeg-free', url: 'https://ffmpeg.org/download.html', note: windows ? 'Ejecuta el comando en Terminal de Windows. Si prefieres el ZIP, descomprímelo y añade su carpeta bin al PATH.' : 'Paquete oficial con un conjunto limitado de códecs.' }] };
    const nativeEncoders = android ? [{ Id: 'h264_mediacodec', Codec: 'h264', Available: true, Hardware: true }]
      : (windows || linuxSession) && installed ? [{ Id: 'libx264', Codec: 'h264', Available: true, Hardware: false }] : [];
    return route.fulfill({ json: { ffmpeg, nativeCaptureAvailable: !!nativeEncoders.length, nativeEncoders, sources: [], displays: [],
      audioBackend: 'Fixture', frameRates: [30, 60], resolutionHeights: [720, 1080] } });
  });
  await page.route('**/api/voice/ffmpeg/install', async route => {
    assert.equal(route.request().method(),'POST');
    if (platform === 'linux') {
      installed = true;
      return route.fulfill({json:{success:true,message:'FFmpeg instalado para tu usuario.'}});
    }
    if (++installs === 1) return route.fulfill({json:{success:false,message:'WinGet requiere una confirmación en Terminal.'}});
    await installReply;
    installed = true;
    return route.fulfill({json:{success:true,message:'FFmpeg detectado.'}});
  });
  await page.route('**/api/voice/screen-share/sources', route => route.fulfill({json:{sources:[{Id:'desktop',Name:'Pantalla de prueba',Width:1920,Height:1080}]}}));
  await page.route('**/api/voice/screen-share/native-start', route => {
    capture = route.request().postDataJSON();
    return route.fulfill({json:{profile:{Width:1280,Height:720,Fps:30,CodecId:1,Generation:1}}});
  });
  await page.route('**/api/voice/screen-share/stop', route => route.fulfill({json:{success:true}}));
  await page.goto(url + 'voice.html');
  await page.waitForFunction(() => typeof window.testFfmpeg === 'object');
  await page.evaluate(() => window.testFfmpeg.prime());
  await page.locator('#voicePanelShareBtn').click();await page.locator('#voicePanelScreenBtn').click();
  const panel = page.locator('#ffmpegInstallationGuide');
  await panel.getByText('FFmpeg no detectado', { exact: true }).waitFor();
  assert.equal(await page.locator('#screenNativeCaptureModal').isHidden(),true,'An unavailable encoder must show help before opening the source picker');
  assert.equal(await panel.locator('textarea').inputValue(), 'winget install --id yt-dlp.FFmpeg --exact --source winget');
  assert.equal(await panel.getByRole('link',{name:'Abrir descargas'}).getAttribute('href'),'https://ffmpeg.org/download.html');
  if (process.env.QUICNET_FFMPEG_SCREENSHOT) await page.screenshot({ path: process.env.QUICNET_FFMPEG_SCREENSHOT });
  mkdirSync('.artifacts/ffmpeg-setup',{recursive:true});
  await page.screenshot({path:'.artifacts/ffmpeg-setup/windows-1280.png'});
  await page.setViewportSize({ width: 320, height: 568 });
  assert.equal(await panel.evaluate(element => element.scrollWidth <= element.clientWidth + 1), true, 'The installation guide must fit at 320 px.');
  assert.equal(await panel.locator('textarea').evaluate(element => element.scrollHeight <= element.clientHeight + 1), true, 'The readonly command should display every line at 320 px.');
  await page.screenshot({path:'.artifacts/ffmpeg-setup/windows-320.png'});
  await page.setViewportSize({ width: 390, height: 844 });
  assert.equal(await panel.evaluate(element => element.scrollWidth <= element.clientWidth + 1), true, 'Commands must fit narrow mobile views.');
  await page.screenshot({path:'.artifacts/ffmpeg-setup/windows-390.png'});
  await panel.getByRole('button', { name: 'Copiar comando' }).click();
  await panel.getByRole('button', { name: /Comando copiado|Comando seleccionado/ }).waitFor();
  await panel.getByRole('button', { name: 'Volver a detectar' }).click();
  await panel.getByRole('status').getByText('QuicNet sigue sin encontrar FFmpeg.').waitFor();
  await panel.getByRole('button', { name: 'Instalar con WinGet' }).click();
  await panel.getByRole('status').getByText('WinGet requiere una confirmación en Terminal.').waitFor();
  assert.ok(await panel.getByText('Guía y descargas').isVisible());
  await panel.getByRole('button', { name: 'Instalar con WinGet' }).click();
  await panel.getByRole('status').getByText(/WinGet está descargando/).waitFor();
  assert.equal(await panel.getByRole('button',{name:'Instalar con WinGet'}).isDisabled(),true);
  completeInstall();
  await panel.getByText('Captura de pantalla disponible').waitFor();
  assert.ok(refreshes >= 2, 'Installation must request a fresh detection');
  assert.equal(await panel.locator('textarea').count(), 0);
  assert.equal(capture,undefined,'Installing FFmpeg must not start a capture');
  await page.screenshot({path:'.artifacts/ffmpeg-setup/cpu-390.png'});
  await panel.getByRole('button',{name:'Elegir pantalla o ventana'}).click();
  await page.locator('#screenNativeCaptureModal').waitFor();
  await page.locator('#screenNativeCaptureStart').click();
  await page.waitForFunction(()=>document.querySelector('.is-local-stream'));
  assert.equal(capture.encoder,'libx264');
  assert.equal(capture.width,1280);
  assert.equal(capture.height,720);
  assert.equal(capture.fps,30);
  assert.equal(capture.bitrate,4_000_000);
  await page.evaluate(() => window.testFfmpeg.stop());
  installed = false; platform = 'linux';
  await page.evaluate(() => window.testFfmpeg.open());
  await page.evaluate(() => window.testFfmpeg.load(true));
  await panel.getByText(/Abre QuicNet desde tu sesión de escritorio/).waitFor();
  assert.equal(await panel.getByText('Ver instalación del sistema').count(),0);
  assert.equal(await panel.getByRole('button',{name:'Instalar FFmpeg para mi usuario'}).count(),0);
  linuxSession = 'x11';
  await page.evaluate(() => window.testFfmpeg.load(true));
  const portable = panel.getByRole('button', { name:'Instalar FFmpeg para mi usuario' });
  await portable.waitFor();
  assert.equal(await panel.getByRole('button', { name:'Elegir un FFmpeg existente' }).count(),1);
  await panel.getByText('Ver instalación del sistema').click();
  assert.equal(await panel.locator('textarea').inputValue(), 'sudo dnf install ffmpeg-free');
  assert.equal(await panel.getByRole('button',{name:'Instalar con WinGet'}).count(),0);
  await panel.getByText('Ver instalación del sistema').click();
  await page.screenshot({path:'.artifacts/ffmpeg-setup/linux-x11-390.png'});
  capture = undefined;
  await portable.click();
  await panel.getByText('Detección completada.', { exact: true }).waitFor();
  assert.equal(capture, undefined);
  await page.evaluate(() => window.testFfmpeg.close());
  linuxSession = 'wayland';
  await page.evaluate(() => window.testFfmpeg.load(true));
  await page.locator('#voicePanelShareBtn').click();await page.locator('#voicePanelScreenBtn').click();
  await page.waitForFunction(() => document.querySelector('.is-local-stream'));
  assert.equal(capture.source, 'wayland-portal');
  assert.equal(await page.locator('#screenNativeCaptureModal').isHidden(), true);
  await page.evaluate(() => window.testFfmpeg.stop());
  platform = 'android';
  linuxSession = null;
  await page.evaluate(() => window.testFfmpeg.load(true));
  assert.equal(await panel.isHidden(),true);
  assert.equal(await panel.locator('textarea').count(), 0);
  assert.equal(installs,2);
  assert.deepEqual(errors, []);
  console.log('PASS FFmpeg installation UI: preflight, WinGet failure/retry, automatic CPU profile, X11 and Android guidance.');
} finally { await closeBrowserFixture(browser, server); }

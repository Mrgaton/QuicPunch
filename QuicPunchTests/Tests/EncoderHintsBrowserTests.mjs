import assert from 'node:assert/strict';
import { launchBrowser, startPreviewServer, closeBrowserFixture } from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer(['--call', '--sharing']);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({ viewport: { width: 1366, height: 900 } });
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.goto(url + 'call.html');
  await page.locator('#voiceScreenSettingsBtn').click();
  await page.locator('#mediaVideoTab').click();
  const select = (name, value) => page.locator('#screen' + name + 'Select').selectOption(value);
  const choose = (key, value) => page.locator(`#mediaVideoPanel input[data-media="${key}"][value="${value}"]`).check();
  const hint = name => page.locator('#screen' + name + 'Hint').textContent();
  const saved = () => page.evaluate(() => JSON.parse(localStorage.getItem('qp_screen_config')));
  await page.waitForFunction(() => document.getElementById('screenEncoderSelect').value === 'hevc_nvenc', null, {timeout: 4000});
  assert.ok(await page.locator('#mediaVideoPanel input[data-media=codec][value=auto]').isChecked());
  await choose('codec', 'h264');
  await choose('rateControl', 'crf');
  await select('Resolution', '1080');
  await select('Fps', '60');
  await page.locator('#screenQualityInput').fill('4');
  const tracks = page.locator('#mediaVideoPanel input[type=range]');
  assert.equal(await tracks.count(), 5);
  for (const track of await tracks.all()) {
    const description = await track.getAttribute('aria-describedby');
    assert.match(await page.locator('#' + description).innerText(), /^Recomendado /);
    assert.match(await track.evaluate(input => getComputedStyle(input).getPropertyValue('--heatmap')), /linear-gradient/);
  }
  assert.equal(await hint('Bitrate'), 'Recomendado 10–18 Mb/s');
  assert.equal(await hint('Quality'), 'Recomendado 21–25');
  assert.equal(await hint('Effort'), 'Recomendado P3–P4');
  // NVENC answers when a receiver asks for a whole picture, so it never needs to send one at intervals.
  assert.equal(await hint('Buffer'), 'Recomendado 100–150 ms');
  assert.equal(await hint('Gop'), 'Recomendado Solo si hace falta');

  // Preview the lowest bitrate during a drag without saving it until release.
  const bitrate = page.locator('#screenBitrateInput');
  const band = () => bitrate.evaluate(input => ['--hint-start', '--hint-end'].map(key => input.style.getPropertyValue(key)));
  const initialBand = await band();
  const before = await saved();
  await bitrate.evaluate(input => {
    input.value = input.min;
    input.dispatchEvent(new Event('input', { bubbles: true }));
  });
  assert.deepEqual(await saved(), before);
  assert.deepEqual(await band(), initialBand, 'The recommendation must stay put during a drag');
  assert.equal(await hint('Buffer'), 'Recomendado 150–200 ms');
  assert.equal(await hint('Quality'), 'Recomendado 34–38');
  await bitrate.dispatchEvent('change');
  assert.equal((await saved()).bitrate, 500000);
  await bitrate.fill('10'); // 12 Mb/s
  assert.equal(await hint('Buffer'), 'Recomendado 100–150 ms');
  await select('Fps', '30');
  assert.equal(await hint('Bitrate'), 'Recomendado 8–12 Mb/s');
  assert.notDeepEqual(await band(), initialBand);
  const fullSize = await hint('Quality');
  await select('Resolution', '720');
  assert.equal(await hint('Bitrate'), 'Recomendado 4–6 Mb/s');
  assert.notEqual(await hint('Quality'), fullSize);
  const h264 = await hint('Quality');
  await choose('codec', 'hevc');
  assert.equal(await hint('Bitrate'), 'Recomendado 3–4 Mb/s');
  assert.equal((await saved()).bitrate, 12000000);
  assert.notEqual(await hint('Quality'), h264);
  await select('Encoder', 'libx265');
  assert.match(await hint('Effort'), /ultrafast/);
  assert.match(await hint('Gop'), / s$/, 'x265 cannot be asked for one');
  assert.equal(await page.locator('#screenQualityInput').inputValue(), '4');
  assert.equal((await saved()).quality, 4);
  await page.setViewportSize({ width: 320, height: 740 });
  assert.ok(await tracks.evaluateAll(inputs => inputs.every(input => {
    const range = input.parentElement;
    return input.clientWidth > 100 && range.scrollWidth <= range.clientWidth;
  })));

  await choose('codec', 'vp9');
  assert.equal(await hint('Bitrate'), 'Recomendado 3–4 Mb/s');
  await choose('codec', 'av1');
  assert.equal(await hint('Bitrate'), 'Recomendado 3–4 Mb/s');
  assert.ok(await page.locator('#screenQualityRow').isHidden());
  assert.equal(await hint('Buffer'), '', 'SVT-AV1 ignores the buffer in variable mode');
  await choose('rateControl', 'cbr');
  assert.match(await hint('Buffer'), /ms$/);
  await page.locator('#screenEncoderReset').click();
  assert.match(await hint('Effort'), /P3/);
  assert.deepEqual(errors, []);
} finally {
  await closeBrowserFixture(browser, server);
}

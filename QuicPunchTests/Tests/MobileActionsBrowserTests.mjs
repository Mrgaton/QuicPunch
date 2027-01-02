import assert from 'node:assert/strict';
import {devices} from 'playwright';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer(['--interactive']);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({...devices['Pixel 7'], deviceScaleFactor:1});
  const errors = [], changes = [];
  page.on('pageerror', e => errors.push(e.message));
  page.on('request', request => {
    if (new URL(request.url()).pathname === '/api/connection-mode') changes.push(request.postDataJSON().mode);
  });
  const widths = [320, 360, 361, 375, 390, 412, 450, 451, 680];
  await page.goto(url);
  for (const mode of ['wan', 'both', 'tor']) {
    if (mode !== 'wan') {
      await page.click('#connectionMenu summary');
      await page.click('#headerNetworkSwitch [data-connection-mode=' + mode + ']');
      if (mode === 'tor') await page.getByRole('dialog',{name:'¿Cambiar a Tor?'})
        .getByRole('button',{name:'Cambiar a Tor'}).click();
    }
    await page.locator('html[data-connection-mode=' + mode + ']').waitFor();
    for (const width of widths) {
      await page.setViewportSize({width, height:915});
      // Linux and some phones use wider letters than the default font of this computer.
      for (const font of ['', 'Verdana, "DejaVu Sans"']) {
        const header = await page.evaluate(font => {
          const bar = document.querySelector('.topbar');
          bar.style.fontFamily = font;
          const items = [...bar.querySelectorAll('.app-location a, .header-tool')];
          const rects = items.map(node => node.getBoundingClientRect());
          return {
            height:bar.offsetHeight,
            order:items.slice(1).map(node => node.id || node.parentElement.id),
            aligned:rects.every((r,i) => r.top === rects[0].top && r.height >= 44 && r.width >= 44 &&
              r.right <= innerWidth && (!i || r.left >= rects[i-1].right))
          };
        }, font);
        assert.deepEqual(header.order, ['connectionMenu','contactCodeTrigger','openNotificationHistory']);
        assert.ok(header.height === 52 && header.aligned, mode + ' at ' + width + 'px ' + font + ' ' + JSON.stringify(header));
      }
      await page.evaluate(() => document.querySelector('.topbar').removeAttribute('style'));
      if ([320,375,412].includes(width)) {
        await page.click('#connectionMenu summary');
        const rect = await page.locator('#connectionMenu .header-dropdown-panel').boundingBox();
        assert.ok(rect.x >= 0 && rect.x + rect.width <= width, 'Connection menu outside viewport');
        await page.keyboard.press('Escape');
      }
    }
  }

  await page.setViewportSize({width:412, height:915});
  await page.route(/\/api\/profile(\?network=tor)?$/, route => {
    const tor = route.request().url().endsWith('?network=tor');
    return route.fulfill({json:{customName:tor ? 'Tor demo' : 'WAN demo', deviceName:'Equipo',
      avatarUrl:tor ? '/quicnet-icon.png' : ''}});
  });
  await page.goto(url + 'settings.html');
  const wan = page.getByRole('radio',{name:'WAN',exact:true});
  const tor = page.getByRole('radio',{name:'Tor',exact:true});
  await page.waitForFunction(() => document.getElementById('profileDisplayName').value === 'WAN demo');
  await wan.press('ArrowRight');
  await page.waitForFunction(() => document.getElementById('profileDisplayName').value === 'Tor demo');
  await page.locator('#profilePhotoPreview img').waitFor();
  assert.ok(await tor.isChecked() && await tor.evaluate(node => node === document.activeElement));
  await wan.check();
  await page.waitForFunction(() => document.getElementById('profileDisplayName').value === 'WAN demo');
  await page.locator('#profilePhotoPreview img').waitFor({state:'detached'});
  assert.deepEqual(changes, ['both','tor'], 'Profile editing must not change the connection mode');

  await page.goto(url + 'virtual-disk.html');
  await page.click('#diskShareToggle');
  await page.waitForFunction(() => document.getElementById('diskRecipient').options.length > 1);
  for (const width of [...widths, 768, 1024, 1440]) {
    await page.setViewportSize({width,height:915});
    const result = await page.evaluate(() => {
      const field = document.getElementById('diskRecipientChoose');
      const style = getComputedStyle(field);
      const canvas = document.createElement('canvas').getContext('2d');
      canvas.font = style.font;
      const available = field.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight) - 20;
      const buttons = ['diskSend','diskReceive'].map(id => document.getElementById(id).getBoundingClientRect());
      return {
        readable:field.textContent === 'Elige un contacto' && canvas.measureText(field.textContent).width <= available,
        horizontal:buttons.every(r => r.height >= 44 && r.width > r.height * 2 && r.right <= innerWidth),
        overflow:document.documentElement.scrollWidth > innerWidth
      };
    });
    assert.deepEqual(result, {readable:true,horizontal:true,overflow:false}, 'Sharing at ' + width + 'px');
  }
  await page.setViewportSize({width:375,height:915});
  await page.locator('#diskRecipient').evaluate(field => {
    field.options[1].text = 'Nombre de contacto muy largo '.repeat(5);
  });
  await page.selectOption('#diskRecipient', {index:1});
  assert.ok(await page.locator('#diskSend').isEnabled());
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  assert.deepEqual(errors, []);
  console.log('PASS mobile header, network profile selection and disk sharing layout');
} finally { await closeBrowserFixture(browser,server); }

import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
import assert from 'node:assert/strict';

const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:1440,height:960}});
  page.setDefaultTimeout(5000);
  const errors = [], queries = [];
  let disabled = false;
  const delayed = Promise.withResolvers();
  page.on('pageerror', e => errors.push(e.message));
  const events = [
    '[10:52:01.123] [#abcd1234-00001] [info/discovery] [HELLO HANDLER] Node received a new message from 192.0.2.31',
    '[10:52:02.213] [#abcd1234-00002] [error/network] [ERROR] [QUIC] Could not connect to 192.0.2.45',
    '[10:52:03.711] [#abcd1234-00003] [warn/discovery] HELLO: Replay rejected from 192.0.2.20',
    '[10:52:04.105] [#abcd1234-00004] [info/stun] [STUN] Mapping refreshed',
    '[10:52:05.001] [#abcd1234-00005] [error/discovery] [ERROR] [HELLO HANDLER] Fallo <img> [::1]\n at Main()',
    '[10:52:06.212] [#abcd1234-00006] [info/apps] [CHAT] Archivo recibido',
    '[10:52:06.212] [#abcd1234-00007] [info/apps] [CHAT] Archivo recibido'
  ];
  await page.route('**/api/diagnostics/history', route => {
    const body = route.request().postDataJSON();
    queries.push(body);
    if (disabled) return route.fulfill({json:{files:[],entries:[],before:0,notice:'Historial desactivado'}});
    if (body.search === 'lenta') {
      delayed.resolve(route);
      return;
    }
    if (body.search === '"Replay rejected" -timeout')
      return route.fulfill({json:{entries:body.file === '2026-03-20' ? [events[2]] : [], before:0}});
    return route.fulfill({json:body.file ? {entries:body.before ? events.slice(0,1) : events.slice(-2), before:body.before ? 0 : 7}
      : {files:['2026-03-20_001','2026-03-20']}});
  });
  await page.goto(url + 'settings.html?section=diagnostics&tab=tab-activity-logs');
  await page.locator('#logs').waitFor();
  await page.locator('[data-subtab="tab-activity-logs"]').press('ArrowLeft');
  await page.locator('#tab-stun-mapping').waitFor();
  assert.equal(new URL(page.url()).searchParams.get('tab'),'tab-stun-mapping');
  await page.keyboard.press('End');
  await page.locator('#logs').waitFor();
  await page.evaluate(lines => renderLogs(lines), events);
  const rows = page.locator('.log-row');
  await page.locator('[data-id="abcd1234-00007"]').waitFor();
  assert.equal(await rows.count(),7);
  for (const width of [1440, 1024, 844, 390, 320]) {
    await page.setViewportSize({width,height:960});
    await page.evaluate(() => window.scrollTo(0,0));
    assert.ok(await page.evaluate(() => document.getElementById('logPause').getBoundingClientRect().bottom <=
      document.getElementById('logs').getBoundingClientRect().top &&
      document.documentElement.scrollWidth <= innerWidth &&
      ['logs','tab-activity-logs'].every(id => {
        const node = document.getElementById(id);
        return node.scrollWidth <= node.clientWidth;
      })), 'Horizontal overflow at ' + width);
    if ([1440,390].includes(width)) await page.screenshot({path:'.artifacts/diagnostico-eventos-' + width + '.png'});
  }
  await page.setViewportSize({width:1440,height:960});
  await page.getByRole('button',{name:'Errores',exact:true}).click();
  assert.equal(await rows.count(),2);
  await page.click('button[data-level="warn"]');
  assert.equal(await rows.count(),3);
  await page.click('#logDiscovery');
  assert.equal(await rows.count(),2);
  await page.fill('#logSearch','"Replay rejected" -timeout');
  assert.equal(await rows.count(),1);
  await page.fill('#logSearch','"Replay rejected" -replay');
  assert.equal(await rows.count(),0);
  await page.fill('#logSearch','"at Main"');
  assert.match(await rows.locator('.log-message').textContent(),/at Main/);
  await page.click('#logDiscovery');
  await page.fill('#logSearch','');
  await page.click('button[data-level="warn"]');
  await page.selectOption('#logCategory','discovery');
  assert.equal(await rows.count(),1);
  await page.fill('#logSearch','[::1] FALLO');
  assert.equal(await rows.locator('mark').count(),2);
  assert.equal(await rows.locator('img').count(),0);
  await rows.locator('summary').press('Enter');
  await rows.locator('pre').waitFor();
  assert.match(await rows.locator('pre').textContent(),/at Main/);
  assert.equal(await page.locator('#logPause').textContent(),'Reanudar');
  await page.evaluate(() => Object.defineProperty(navigator,'clipboard',{configurable:true,value:{writeText:async text=>{window.copied=text;}}}));
  await page.getByRole('button',{name:'Copiar ID'}).click();
  assert.equal(await page.evaluate(()=>window.copied),'abcd1234-00005');
  await page.click('#logReset');
  const next = [...events,'[10:53:00.001] [#abcd1234-00008] [info/tor] [TOR] Connected'];
  await page.evaluate(lines => renderLogs(lines), next);
  assert.equal(await rows.count(),7);
  await page.click('#logPause');
  assert.equal(await rows.count(),8);
  await page.click('#clearLogsBtn');
  assert.equal(await rows.count(),0);
  await page.click('#logHistory');
  await page.locator('#logOlder').waitFor();
  assert.equal(await rows.count(),2);
  for (const width of [320,390,1440]) {
    await page.setViewportSize({width,height:960});
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth &&
      document.getElementById('logFile').getBoundingClientRect().width > 100), 'History overflow at ' + width);
  }
  await page.click('#logOlder');
  await page.locator('#logNewer:enabled').waitFor();
  assert.equal(await rows.count(),1);
  assert.equal(queries.at(-1).before,7);
  await page.click('#logNewer');
  await page.locator('#logOlder:enabled').waitFor();
  await page.click('button[data-level="error"]');
  await page.click('button[data-level="warn"]');
  await page.fill('#logSearch','"Replay rejected" -timeout');
  await page.locator('#logSearch').press('Enter');
  await page.locator('[data-id="abcd1234-00003"]').waitFor();
  assert.equal(queries.at(-2).file,'2026-03-20_001');
  assert.equal(queries.at(-1).file,'2026-03-20');
  assert.equal(queries.at(-1).level,'error,warn');
  await page.click('#logReset');
  await page.selectOption('#logFile','2026-03-20');
  await page.selectOption('#logCategory','apps');
  await page.fill('#logSearch','archivo');
  await page.locator('#logSearch').press('Enter');
  await page.locator('#logOlder:enabled').waitFor();
  assert.equal(queries.at(-1).file,'2026-03-20');
  assert.equal(queries.at(-1).category,'apps');
  assert.equal(queries.at(-1).search,'archivo');
  await page.click('#logLive');
  await page.click('#logReset');
  await page.click('#logRestore');
  assert.equal(await rows.count(),8);
  await page.fill('#logSearch','lenta');
  await page.getByRole('button',{name:'Buscar en el historial'}).click();
  await page.getByText(/Buscando en 20\/03\/2026/).waitFor();
  const delayedRoute = await delayed.promise;
  await page.click('#logStop');
  await delayedRoute.fulfill({json:{entries:events, before:0}});
  assert.match(await page.locator('#logs').textContent(),/Búsqueda detenida/);
  disabled = true;
  await page.click('#logRefresh');
  await page.getByText('Historial desactivado').waitFor();
  assert.equal(await page.isDisabled('#logFile'),true);
  await page.click('#logLive');
  await page.click('#logReset');
  await page.evaluate(() => renderLogs(Array.from({length:180},(_,i) =>
    '[11:00:00.000] [#abcd3456-' + i + '] [info/system] Evento ' + i)));
  assert.equal(await rows.count(),150);
  await page.click('#logShowAll');
  assert.equal(await rows.count(),188);
  assert.equal(await page.locator('#logPause').textContent(),'Reanudar');
  assert.deepEqual(errors,[]);
  console.log('PASS event log filtering, identity, live pause, clear/restore, archive navigation and responsive layout');
} finally { await closeBrowserFixture(browser, server); }

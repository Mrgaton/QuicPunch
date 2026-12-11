import { launchBrowser, startPreviewServer, closeBrowserFixture } from '../../QuicPunchTests/Fixtures/BrowserFixture.mjs';
import { writeFile } from 'node:fs/promises';

const server = startPreviewServer(['--interactive']);
const output = '.artifacts/ui-audit-2026-12-03';
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const result = {};
  for (const [name, path] of Object.entries({
    inicio: '', mensajes: 'chat.html?peer=00000000-0000-0000-0000-000000000001',
    llamadas: 'call.html', disco: 'virtual-disk.html',
    notificaciones: 'settings.html?section=notifications', contactos: 'settings.html?section=contacts'
  })) {
    result[name] = [];
    for (let sample = 0; sample < 3; sample++) {
      const page = await browser.newPage({viewport: {width: 1440, height: 900}});
      const origin = new URL(url).origin;
      await page.route('**/*', route => new URL(route.request().url()).origin === origin ? route.continue() : route.abort());
      await page.addInitScript(() => {
        window.auditLab = {lcpMs: null, longTasksMs: 0, shifts: []};
        new PerformanceObserver(list => {
          for (const {startTime} of list.getEntries()) window.auditLab.lcpMs = Math.round(startTime);
        }).observe({type: 'largest-contentful-paint', buffered: true});
        new PerformanceObserver(list => {
          for (const entry of list.getEntries().filter(e => !e.hadRecentInput)) {
            const sources = entry.sources.map(({node}) => node?.id ? '#' + node.id : node?.nodeName).filter(Boolean);
            window.auditLab.shifts.push({time: Math.round(entry.startTime), value: entry.value, sources});
          }
        }).observe({type: 'layout-shift', buffered: true});
        new PerformanceObserver(list => {
          for (const {duration} of list.getEntries()) window.auditLab.longTasksMs += duration;
        }).observe({type: 'longtask', buffered: true});
      });
      await page.goto(url + path);
      await page.waitForFunction(() => window.QP?.state.status);
      // A fixed lab window captures async startup paints without counting interactions or resizing.
      await page.waitForTimeout(1000);
      result[name].push(await page.evaluate(() => {
        const {shifts, ...metrics} = window.auditLab;
        let cls = 0, windowStart = -Infinity, previous = -Infinity, sum = 0;
        for (const {time, value} of shifts) {
          if (time - previous >= 1000 || time - windowStart >= 5000) { windowStart = time; sum = 0; }
          sum += value;
          cls = Math.max(cls, sum);
          previous = time;
        }
        const entries = performance.getEntriesByType('resource').filter(entry => entry.name.startsWith(location.origin + '/'));
        return {...metrics, cls, shifts, scripts: entries.filter(e => e.initiatorType === 'script').length,
          localBytes: entries.reduce((sum, e) => sum + e.transferSize, 0)};
      }));
      await page.close();
    }
  }
  await writeFile(output + '/laboratorio.json', JSON.stringify(result, null, 2));
} finally { await closeBrowserFixture(browser, server); }

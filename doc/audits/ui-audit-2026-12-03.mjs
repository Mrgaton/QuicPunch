import { mkdir, readFile, writeFile } from 'node:fs/promises';
import { launchBrowser, startPreviewServer, closeBrowserFixture } from '../../QuicPunchTests/Fixtures/BrowserFixture.mjs';

const output = '.artifacts/ui-audit-2026-12-03';
const axeSource = await readFile(output + '/node_modules/axe-core/axe.min.js', 'utf8');
const sections = ['profile', 'notifications', 'startup', 'updates', 'privacy', 'feedback', 'connection', 'contacts', 'diagnostics'];
const screens = {
  inicio: ['/', '#view-dashboard'],
  mensajes: ['/chat.html?peer=00000000-0000-0000-0000-000000000001', '#view-chat'],
  llamadas: ['/call.html', '#view-voice'],
  verJuntos: ['/watch.html', '#view-watch'],
  salaQuicWatch: ['/watch/', 'main'],
  vpn: ['/vpn.html', '#view-vpn'],
  velocidad: ['/speedtest.html', '#view-speedtest'],
  disco: ['/virtual-disk.html', '#view-virtual-disk'],
  onboarding: ['/onboarding.html', 'main'],
  aviso: ['/privacy.html', 'main'],
  ayuda: ['/updates-help.html', 'main'],
  ...Object.fromEntries(sections.map(section => [section, ['/settings.html?section=' + section, '#settings-' + section]]))
};
const widths = [320, 375, 390, 679, 680, 681, 768, 1024, 1200, 1201, 1440, 1920];
const server = startPreviewServer(['--interactive']);
let browser;
try {
  const url = await server.ready;
  const origin = new URL(url).origin;
  browser = await launchBrowser();
  const page = await browser.newPage({ viewport: {width: 1440, height: 900}, locale: 'es-ES', timezoneId: 'Europe/Madrid' });
  await page.route('**/*', route => new URL(route.request().url()).origin === origin ? route.continue() : route.abort());
  await page.route('**/api/onboarding', route => route.request().frame().url().includes('onboarding.html')
    ? route.fulfill({json: {required: true, saved: false, displayName: '', deviceName: 'Mi equipo', torName: 'tor-demo',
      startupSupported: true, startWithSystem: false, runInBackground: false, privacyVersion: 1}})
    : route.fallback());
  await page.addInitScript(() => {
    window.auditVitals = { lcpMs: null, shiftSum: 0, longTasksMs: 0 };
    for (const [type, handle] of [
      ['largest-contentful-paint', e => { window.auditVitals.lcpMs = Math.round(e.startTime); }],
      ['layout-shift', e => { if (!e.hadRecentInput) window.auditVitals.shiftSum += e.value; }],
      ['longtask', e => { window.auditVitals.longTasksMs += e.duration; }]
    ]) {
      if (PerformanceObserver.supportedEntryTypes.includes(type)) new PerformanceObserver(list => list.getEntries().forEach(handle)).observe({type, buffered: true});
    }
  });
  const result = {};
  let events = [];
  page.on('pageerror', error => events.push(['exception', error.message]));
  page.on('console', message => { if (message.type() === 'error') events.push(['console', message.text().replaceAll(origin, '')]); });
  page.on('response', response => {
    if (response.status() >= 400 && new URL(response.url()).origin === origin) events.push([response.status(), new URL(response.url()).pathname]);
  });
  await mkdir(output, {recursive: true});
  for (const [name, [path, selector]] of Object.entries(screens)) {
    events = [];
    await page.setViewportSize({width: 1440, height: 900});
    const response = await page.goto(url + path.slice(1));
    const surface = page.locator(selector);
    await surface.waitFor({timeout: 8000});
    if (name === 'onboarding') await page.locator('.onboarding-modes:not([disabled])').waitFor();
    if (sections.includes(name) || path === '/' || selector.startsWith('#view-')) await page.waitForFunction(() => window.QP?.state.status);
    await page.evaluate(() => document.fonts.ready);
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    const navigation = await page.evaluate(() => ({
      ...window.auditVitals,
      scripts: performance.getEntriesByType('resource').filter(entry => entry.initiatorType === 'script').length,
      localBytes: performance.getEntriesByType('resource').filter(entry => entry.name.startsWith(location.origin + '/')).reduce((sum, entry) => sum + entry.transferSize, 0)
    }));
    const item = result[name] = {path, status: response.status(), navigation, matrix: [], scans: {}, events};
    await page.evaluate(axeSource);
    for (const width of widths) {
      await page.setViewportSize({width, height: width <= 681 ? 844 : 900});
      const geometry = await page.evaluate(() => {
        const {scrollWidth} = document.documentElement;
        const outliers = [...document.querySelectorAll('body *')].filter(e => {
          if (!e.checkVisibility({checkOpacity: true, checkVisibilityCSS: true}) || e.closest('.sr-only')) return false;
          const box = e.getBoundingClientRect();
          return box.width > 0 && box.right > innerWidth + 2;
        }).slice(0, 12).map(e => e.id ? '#' + e.id : e.tagName + '.' + [...e.classList].slice(0, 2).join('.'));
        return {width: innerWidth, height: innerHeight, scrollWidth, ...(scrollWidth > innerWidth ? {outliers} : {})};
      });
      item.matrix.push(geometry);
      if (width === 390 || width === 1440) {
        const screenshot = output + '/' + name + '-' + width + '.png';
        await page.screenshot({path: screenshot, animations: 'disabled', fullPage: false});
        const ax = await page.locator('body').ariaSnapshot();
        await writeFile(output + '/' + name + '-' + width + '.aria.yml', ax);
        const violations = await page.evaluate(async () => {
          const {violations} = await axe.run({runOnly: {type: 'tag', values: ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']}});
          return violations.map(({id, impact, nodes}) => ({id, impact, nodes: nodes.map(({target, failureSummary}) => ({target, failureSummary}))}));
        });
        item.scans[width] = { screenshot, violations };
      }
    }
    await writeFile(output + '/matrix.json', JSON.stringify({browser: browser.version(), screens: result}, null, 2));
    console.log(name, 'overflow', item.matrix.filter(v => v.scrollWidth > v.width).map(v => v.width), 'axe', Object.values(item.scans).map(s => s.violations.map(v => v.id)), 'events', item.events.length);
  }
} finally {
  await closeBrowserFixture(browser, server);
}

import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { writeFile } from 'node:fs/promises';
import { firefox, webkit } from 'playwright';
import { launchBrowser, startPreviewServer, closeBrowserFixture } from '../../QuicPunchTests/Fixtures/BrowserFixture.mjs';

const output = '.artifacts/ui-audit-2026-12-03';
const server = startPreviewServer(['--interactive']);
const paths = ['/','/chat.html','/call.html','/watch.html','/watch/','/vpn.html','/speedtest.html','/virtual-disk.html','/settings.html?section=connection','/settings.html?section=notifications','/privacy.html','/updates-help.html'];
const result = { engines: {}, keyboard: [], resize: [], labels: [], layout: {}, realServer: [] };
let chromium, host;
try {
  const url = await server.ready;
  async function localPage(browser, base, size, hasTouch = false) {
    const page = await browser.newPage({viewport: size, locale: 'es-ES', hasTouch});
    const origin = new URL(base).origin;
    await page.route('**/*', route => new URL(route.request().url()).origin === origin ? route.continue() : route.abort());
    return page;
  }
  for (const [name, engine] of Object.entries({firefox, webkit})) {
    const browser = await engine.launch();
    try {
      const page = await localPage(browser, url, {width: 1440, height: 900});
      const data = result.engines[name] = {version: browser.version(), routes: []};
      for (const path of paths) {
        const errors = [];
        const onError = error => errors.push(error.message);
        page.on('pageerror', onError);
        const response = await page.goto(url + path.slice(1));
        if (await page.locator('#view-dashboard').count()) await page.waitForFunction(() => window.QP?.state.status);
        const route = {path, status: response.status(), sizes: [], errors};
        for (const width of [1440, 390, 320]) {
          await page.setViewportSize({width, height: 844});
          route.sizes.push(await page.evaluate(() => ({
            width: innerWidth, scrollWidth: document.documentElement.scrollWidth,
            visibleMain: [...document.querySelectorAll('main')].some(e => e.getBoundingClientRect().width > 0)
          })));
        }
        page.off('pageerror', onError);
        data.routes.push(route);
      }
    } finally { await browser.close(); }
  }

  chromium = await launchBrowser();
  const page = await localPage(chromium, url, {width: 390, height: 844}, true);
  for (const [path, name] of [
    ['/settings.html?section=connection', 'conexion'],
    ['/settings.html?section=notifications', 'notificaciones'],
    ['/settings.html?section=contacts', 'contactos'],
    ['/','inicio']
  ]) {
    await page.goto(url + path.slice(1));
    await page.waitForFunction(() => window.QP?.state.status);
    const visited = new Set();
    for (let i = 0; i < 80; i++) {
      await page.keyboard.press('Tab');
      const entry = await page.evaluate(() => {
        const e = document.activeElement;
        if (e === document.body) return null;
        const b = e.getBoundingClientRect(), nav = document.querySelector('.nav-wrap').getBoundingClientRect();
        window.auditFocusIds ||= new Map();
        if (!window.auditFocusIds.has(e)) window.auditFocusIds.set(e, window.auditFocusIds.size + 1);
        const index = window.auditFocusIds.get(e);
        const key = e.id || e.getAttribute('aria-label') || e.textContent.trim().slice(0, 80) || e.outerHTML.slice(0, 100);
        const fullyUnderNav = b.height > 0 && b.top >= nav.top && b.bottom <= nav.bottom &&
          b.left >= nav.left && b.right <= nav.right && !e.closest('.nav-wrap') &&
          !!document.elementFromPoint(b.x + b.width / 2, b.y + b.height / 2)?.closest('.nav-wrap');
        return {index, key, fullyUnderNav, top: b.top, bottom: b.bottom, navTop: nav.top};
      });
      if (!entry || visited.has(entry.index)) break;
      if (entry.fullyUnderNav) {
        result.keyboard.push({name, step: i + 1, ...entry});
        if (!result.keyboard.some(item => item.name === name && item.step < i + 1))
          await page.screenshot({path: output + '/foco-' + name + '.png'});
      }
      visited.add(entry.index);
    }
    const desktop = await localPage(chromium, url, {width: 1440, height: 900});
    await desktop.goto(url + path.slice(1));
    await desktop.locator('#navCollapseBtn').click();
    const labelSelectors = name === 'inicio' ? ['#selfPresenceButton', '.contact-card-name.has-settings > button'] : ['#selfPresenceButton'];
    for (const selector of labelSelectors) {
      const node = desktop.locator(selector).first();
      await node.waitFor();
      result.labels.push({path, selector, ...await node.evaluate(e => ({
        visible: e.innerText.trim(), ariaLabel: e.getAttribute('aria-label')
      })), snapshot: await node.ariaSnapshot()});
    }
    await desktop.close();
  }
  await page.goto(url + 'settings.html?section=connection');
  const summary = page.locator('.connection-transport > summary');
  await summary.tap();
  await page.locator('#torTransportMode').waitFor();
  await page.locator('#torTransportMode').selectOption('Snowflake');
  const cdp = await page.context().newCDPSession(page);
  await cdp.send('Emulation.setPageScaleFactor', {pageScaleFactor: 2});
  result.resize.push(await page.evaluate(() => ({visualScale: visualViewport.scale, width: innerWidth, scrollWidth: document.documentElement.scrollWidth})));
  await cdp.send('Emulation.setPageScaleFactor', {pageScaleFactor: 1});

  const layoutPage = await localPage(chromium, url, {width: 1440, height: 900});
  await layoutPage.goto(url + 'settings.html?section=connection');
  await layoutPage.waitForFunction(() => window.QP?.state.status);
  const measureCards = () => layoutPage.evaluate(() => {
    const height = selector => document.querySelector(selector).getBoundingClientRect().height;
    const top = selector => document.querySelector(selector).getBoundingClientRect().top + scrollY;
    return {
      wanHeight: height('#wanConnectionCard'), torHeight: height('#torConnectionCard'),
      wanInvite: top('#copyWanInline'), torInvite: top('#copyTorInline'),
      wanPrivacy: top('#wanConnectionCard > a'), torPrivacy: top('#torConnectionCard > a')
    };
  });
  result.layout.connectionClosed = await measureCards();
  await layoutPage.locator('.connection-transport > summary').click();
  result.layout.connectionMethodOpen = await measureCards();
  await layoutPage.locator('.connection-transport > summary').click();
  await layoutPage.locator('[data-connection-code="wan"]').click();
  result.layout.wanCodeOpen = await measureCards();
  await layoutPage.screenshot({path: output + '/conexion-codigo-wan.png'});
  await layoutPage.keyboard.press('Escape');
  await layoutPage.locator('[data-connection-code="tor"]').click();
  result.layout.torCodeOpen = await measureCards();
  await layoutPage.screenshot({path: output + '/conexion-codigo-tor.png'});
  await layoutPage.keyboard.press('Escape');
  await layoutPage.emulateMedia({forcedColors: 'active', reducedMotion: 'reduce'});
  await layoutPage.locator('.connection-transport > summary').focus();
  await layoutPage.keyboard.press('Tab');
  await layoutPage.keyboard.press('Shift+Tab');
  result.layout.adaptedSummary = await layoutPage.locator('.connection-transport > summary').evaluate(e => ({
    focused: e.matches(':focus-visible'), outline: getComputedStyle(e).outlineStyle,
    forcedColors: matchMedia('(forced-colors: active)').matches,
    reducedMotion: matchMedia('(prefers-reduced-motion: reduce)').matches
  }));
  await layoutPage.close();

  host = spawn('dotnet', ['run', '--project', 'QuicPunchTests', '-c', 'Test', '--no-build', '--', '--serve-webui-preview'], {stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true});
  const real = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(Error('WebUiServer startup timed out')), 20000);
    host.once('error', error => { clearTimeout(timer); reject(error); });
    host.once('exit', code => { clearTimeout(timer); reject(Error('WebUiServer exited: ' + code)); });
    host.stdout.on('data', data => {
      const match = data.toString().match(/WEBUI-TEST-URL=(http:\/\/127\.0\.0\.1:\d+\/)/);
      if (match) { clearTimeout(timer); resolve(match[1]); }
    });
  });
  const realPage = await localPage(chromium, real, {width: 1440, height: 900});
  const realErrors = [];
  realPage.on('pageerror', error => realErrors.push(error.message));
  realPage.on('response', response => {
    if (response.status() >= 400) realErrors.push(response.status() + ' ' + new URL(response.url()).pathname);
  });
  for (const path of ['/', '/settings.html?section=connection', '/settings.html?section=notifications']) {
    const response = await realPage.goto(real + path.slice(1));
    const main = realPage.locator('main:visible').first();
    await main.waitFor();
    if (path.includes('section=connection')) {
      await realPage.locator('.connection-transport > summary').click();
      await realPage.locator('#torTransportMode').waitFor();
    }
    result.realServer.push({path, status: response.status(), title: await realPage.title(), errors: realErrors.splice(0)});
  }
} finally {
  if (host && host.exitCode === null) {
    const exited = once(host, 'exit');
    host.stdin.end();
    await exited;
  }
  await closeBrowserFixture(chromium, server);
  await writeFile(output + '/interacciones.json', JSON.stringify(result, null, 2));
}

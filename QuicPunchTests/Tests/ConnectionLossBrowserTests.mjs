import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;

/** Opens a page whose live connection the test can cut and restore. */
async function open(url, path, viewport, connected = true) {
  const page = await browser.newPage({viewport}), errors = [];
  page.setDefaultTimeout(8000);
  page.on('pageerror', error => errors.push(error.message));
  let live = null, down = !connected;
  await page.routeWebSocket(/\/ws/, socket => {
    if (down) { socket.close(); return; }
    socket.connectToServer(); live = socket;
  });
  await page.goto(url + path);
  if (connected) await page.waitForFunction(() => QP.state.status && QP.isWsConnected);
  return {page, errors, notice: page.locator('#connectionNotice'), retry: page.locator('#retryConnectionBtn'),
    cut: async (stayDown = true) => { down = stayDown; await live.close(); }, restore: () => { down = false; }};
}

const layout = page => page.evaluate(() => {
  const notice = document.getElementById('connectionNotice').getBoundingClientRect();
  const tools = document.querySelector('.header-tools').getBoundingClientRect();
  return {
    covered: tools.height > 0 && tools.top < notice.bottom && tools.bottom > notice.top,
    scrollY: document.scrollingElement.scrollHeight - innerHeight,
    scrollX: document.documentElement.scrollWidth - innerWidth
  };
});

try {
  const url = await server.ready;
  browser = await launchBrowser();
  const desktop = {width: 1440, height: 810};

  const lost = async ([path, viewport]) => {
    const name = `${path || 'contacts'} ${viewport.width}`, t = await open(url, path, viewport);
    const before = await layout(t.page);
    await t.cut(false);
    await t.page.waitForFunction(() => !QP.isWsConnected);
    await t.page.waitForFunction(() => QP.isWsConnected);
    await t.page.waitForTimeout(1300);
    assert.ok(await t.notice.isHidden(), `${name}: a short cut must not show the notice`);

    await t.cut();
    await t.notice.waitFor();
    // The measured height of the top reaches the panes in the next frame.
    await t.page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))));
    const after = await layout(t.page);
    assert.equal(after.covered, false, `${name}: the notice must not cover the page tools`);
    assert.ok(after.scrollX <= 0, `${name}: horizontal scroll`);
    if (before.scrollY <= 0) assert.ok(after.scrollY <= 0, `${name}: the notice must not make the page scroll (${after.scrollY}px)`);
    if (!path && viewport === desktop) assert.ok(before.scrollY <= 0, `Contacts must fit in the window (${before.scrollY}px)`);

    await t.retry.click();
    await t.notice.getByText('Comprueba que la aplicación sigue abierta.').waitFor();
    assert.ok(await t.retry.isEnabled());
    t.restore();
    await t.retry.click();
    await t.notice.waitFor({state: 'hidden'});
    assert.deepEqual(t.errors, [], name);
  };

  const neverLoaded = async () => {
    const t = await open(url, '', desktop, false);
    await t.notice.waitFor();
    assert.ok(await t.page.locator('#headerNetworkStatus').isHidden(), 'Nothing is being checked without a connection');
    await t.page.getByRole('heading', {name: 'No se pudieron cargar los contactos'}).waitFor({timeout: 20000});
    for (const id of ['homeContactCount', 'homeAllFilterCount', 'homeSavedFilterCount'])
      assert.equal(await t.page.locator('#' + id).evaluate(node => getComputedStyle(node).visibility), 'hidden', `${id}: an unknown figure must not read 0`);
    t.restore();
    await t.retry.click();
    await t.page.locator('#homeContacts [data-contact-key]').first().waitFor();
    assert.ok(await t.notice.isHidden());
    assert.ok(await t.page.locator('#homeContactCount').evaluate(node => getComputedStyle(node).visibility === 'visible'));
    assert.deepEqual(t.errors, []);
  };

  await Promise.all([neverLoaded(), ...[['', desktop], ['', {width: 390, height: 844}], ['chat.html', desktop], ['call.html', desktop], ['settings.html', desktop]].map(lost)]);
  console.log('Connection loss browser tests passed.');
} finally {
  await closeBrowserFixture(browser, server);
}

// Pools privados en Ajustes, Privacidad: lista, crear, invitar, entrar, renovar, pausar, salir y pegar la invitación en Conectar.
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
import {mkdirSync} from 'node:fs';
import assert from 'node:assert/strict';

const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport:{width:1280,height:900}}), requests = [], errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.addInitScript(() => {
    window.copied = []; window.copyFails = false;
    Object.defineProperty(navigator, 'clipboard', {value:{writeText:async text => { if (window.copyFails) throw new Error('no'); window.copied.push(text); }}});
    document.execCommand = () => false;
  });
  let pools = [], next = 1;
  const invitation = id => `qp://pool/secreto-${id}`;
  const member = (name, contact) => ({name, contact, certHash:btoa(name)});
  const state = () => ({success:true, fault:null, limitPerNetwork:4, pools});
  await page.route('**/api/pools', async route => {
    if (route.request().method() === 'GET') return route.fulfill({json:state()});
    const body = route.request().postDataJSON(), pool = pools.find(item => item.id === body.id);
    requests.push(body);
    const fail = (status, error) => route.fulfill({status, json:{success:false, error}});
    const info = item => route.fulfill({json:{success:true, id:item.id, name:item.name, network:item.network, invitation:invitation(item.id)}});
    const add = (name, network) => { pools = [...pools, {id:`p${next++}`, name, network, paused:false, networkActive:network === 'wan', connectedRelays:network === 'wan' ? 3 : 0, members:[]}]; return pools.at(-1); };
    switch (body.action) {
      case 'create': return body.name === 'lleno' ? fail(400, 'Puedes estar en 4 pools por red. Sal de uno antes de añadir otro.') : info(add(body.name, body.network));
      case 'invite': return info(pool);
      case 'renew': pool.id = `p${next++}`; pool.members = []; return info(pool);
      case 'preview': return body.invitation.includes('rota') ? fail(400, 'La invitación al pool está incompleta o dañada. Cópiala entera otra vez.')
        : route.fulfill({json:{success:true, name:'Taller', network:'tor', member:pools.some(item => item.name === 'Taller')}});
      case 'join': add('Taller', 'tor'); break;
      case 'pause': pool.paused = true; break;
      case 'resume': pool.paused = false; break;
      case 'leave': pools = pools.filter(item => item !== pool); break;
    }
    return route.fulfill({json:state()});
  });
  await page.goto(url);
  await page.waitForFunction(() => QP.state.status && QP.isWsConnected);
  await page.evaluate(() => QP.navigate('settings'));
  await page.locator('#settings-tab-privacy').click();
  const section = page.locator('#privatePools'), feedback = page.locator('#poolFeedback'), row = name => section.locator('[data-pool]', {hasText:name});
  const dialog = page.locator('dialog[open]');
  await section.waitFor({state:'visible'});
  assert.match(await section.locator('h3').textContent(), /En pruebas/);
  assert.equal(await page.locator('#discoveryToggle').isVisible(), true, 'Public discovery stays next to it');
  assert.equal(await page.locator('#poolList').isHidden(), true, 'An empty list takes no space');

  await page.locator('#poolName').fill('Amigos <b>');
  await page.keyboard.press('Enter');
  await row('Amigos <b>').waitFor();
  assert.deepEqual(requests.at(-1), {action:'create', name:'Amigos <b>', network:'wan'});
  assert.deepEqual(await page.evaluate(() => window.copied), ['qp://pool/secreto-p1']);
  assert.match(await feedback.textContent(), /creado.*Invitación copiada.*quien la tenga es miembro/s);
  assert.equal(await section.locator('b').count(), 0, 'Names are text');
  assert.equal(await page.locator('#poolInvitationRow').isHidden(), true);

  pools[0].members = [member('Lucía', true), member('Marcos', false)];
  await page.locator('#settings-tab-privacy').click();
  await page.waitForFunction(() => document.querySelector('#poolList').textContent.includes('Lucía, Marcos (no guardado)'));

  await page.evaluate(() => { window.copyFails = true; });
  await row('Amigos').getByRole('button', {name:'Invitar: Amigos <b>'}).click();
  await page.locator('#poolInvitationRow').waitFor({state:'visible'});
  assert.equal(await page.locator('#poolInvitation').inputValue(), 'qp://pool/secreto-p1', 'Without a clipboard the invitation can be copied by hand');
  await page.evaluate(() => { window.copyFails = false; });

  await page.locator('#poolName').fill('lleno');
  await page.locator('#poolCreate button').click();
  await page.waitForFunction(() => document.querySelector('#poolFeedback').dataset.state === 'error');
  assert.match(await feedback.textContent(), /4 pools por red/);
  assert.equal(await page.locator('#poolName').inputValue(), 'lleno', 'An error keeps what was typed');
  await page.locator('#poolName').fill('');

  // Entrar pide confirmación y dice qué verán los demás en esa red.
  await page.locator('#poolCode').fill('qp://pool/abc');
  await page.locator('#poolJoin button').click();
  await dialog.waitFor();
  assert.match(await dialog.textContent(), /Taller.*Tor.*seudónimo.*\.onion.*no tu IP/s);
  await page.keyboard.press('Escape');
  await dialog.waitFor({state:'detached'}).catch(() => {});
  assert.equal(requests.some(item => item.action === 'join'), false);
  assert.equal(await page.locator('#poolCode').inputValue(), 'qp://pool/abc');
  await page.waitForFunction(() => !document.querySelector('#poolJoin button').disabled);
  await page.locator('#poolJoin button').click();
  await dialog.getByRole('button', {name:'Entrar', exact:true}).click();
  await row('Taller').waitFor();
  assert.match(await row('Taller').textContent(), /En espera: activa Tor/);

  mkdirSync('.artifacts', {recursive:true});
  await page.mouse.move(0, 0);
  await section.screenshot({path:'.artifacts/pools-desktop.png'});

  await row('Amigos').getByRole('button', {name:/^Renovar clave/}).click();
  assert.match(await dialog.textContent(), /última dirección que vio de ti.*bloquéalo/s);
  await dialog.getByRole('button', {name:'Renovar clave', exact:true}).click();
  await page.waitForFunction(() => window.copied.length === 2);
  assert.equal(await page.locator('#poolInvitationRow').isHidden(), true, 'The old invitation is no longer shown');
  await row('Amigos').getByRole('button', {name:/^Pausar/}).click();
  await row('Amigos').getByRole('button', {name:/^Reanudar/}).waitFor();
  assert.match(await row('Amigos').textContent(), /En pausa/);
  await row('Amigos').getByRole('button', {name:/^Salir/}).click();
  await dialog.getByRole('button', {name:'Salir', exact:true}).click();
  await row('Amigos').waitFor({state:'detached'});

  for (const width of [390, 320]) {
    await page.setViewportSize({width, height:800});
    assert.equal(await section.evaluate(node => [...node.querySelectorAll('*')].some(item => item.getBoundingClientRect().right > innerWidth + 1)), false, `Nothing overflows at ${width}px`);
    await section.scrollIntoViewIfNeeded();
    await section.screenshot({path:`.artifacts/pools-${width}.png`});
  }
  await page.setViewportSize({width:1280, height:900});

  // La invitación también vale en el campo de conectar, y nunca se envía como invitación a un equipo.
  const connects = [];
  await page.route('**/api/connect-token', route => { connects.push(1); return route.fulfill({status:400, json:{success:false, error:'no'}}); });
  pools = [];
  const connect = text => page.evaluate(value => { document.querySelector('#tokenInput').value = value; connectToken(); }, text);
  await connect('qp://pool/rota');
  await page.waitForFunction(() => document.querySelector('#connectFeedback').textContent.includes('incompleta o dañada'));
  await connect(' qp://pool/abc ');
  await dialog.getByRole('button', {name:'Entrar', exact:true}).click();
  await page.waitForFunction(() => document.querySelector('#connectFeedback').textContent.includes('Ya estás en el pool'));
  assert.equal(await page.locator('#tokenInput').inputValue(), '');
  assert.equal(connects.length, 0);
  assert.deepEqual(errors, []);
  console.log('Private pools passed');
} finally { await closeBrowserFixture(browser, server); }

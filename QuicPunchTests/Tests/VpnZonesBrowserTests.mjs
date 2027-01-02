import assert from 'node:assert/strict';
import {join} from 'node:path';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer();
const capture = process.env.QUICNET_VPN_ZONE_CAPTURES;
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage({viewport: {width: 1280, height: 860}});
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  const localIdentity = 'A7'.repeat(32);
  const contact = {identity: '01'.repeat(32), name: 'Ana · Portátil'};
  const localMember = {identity: localIdentity, name: 'Mi portátil', address: '10.0.0.10', reserved: true};
  const sample = (id, name, kind, subnet, address, members, enabled = true) => ({
    zone: {id, name, kind, subnet, revision: 1, allowAddressRequests: false, owner: localIdentity, members: [{...localMember, address}, ...members]},
    state: enabled ? 'active' : 'paused', enabled, localIdentity, owned: true, mtu: 1420, file: `${id}.conf`, fileChanged: false,
    settings: {allow: 'all', uploadLimit: 0, downloadLimit: 0, forward: [], peers: []},
    connectedPeers: enabled ? members.length : 0, connectedMembers: enabled ? members.map(member => member.identity) : []
  });
  const workspace = {requiresAdmin: true, folder: 'C:\\vpn', newFiles: [], suggestions: ['10.0.1.0/24', '192.168.21.0/24'], contacts: [contact, {identity: '02'.repeat(32), name: 'Luis'}], zones: [
    sample('games', 'Juegos con amigos', 0, '10.0.2.0/24', '10.0.2.10', [{...contact, address: '10.0.2.11', reserved: false}]),
    sample('services', 'Servicios', 1, '192.168.20.0/24', '192.168.20.10', [{identity: '03'.repeat(32), name: 'Servidor multimedia', address: '192.168.20.11', reserved: true}], false)
  ]};
  const validInvitation = 'qzone1.invitacion-de-prueba';
  await page.route('**/api/vpn/zones/invitation', route => {
    assert.equal(route.request().method(), 'POST');
    if (route.request().postDataJSON().code !== validInvitation)
      return route.fulfill({status: 400, json: {error: 'El código de invitación no es válido.'}});
    return route.fulfill({json: {name: 'Zona de Ana', owner: contact.name, ownerIdentity: contact.identity,
      subnet: '10.20.0.0/24', address: '10.20.0.10', access: 'icmp'}});
  });
  // Un megabyte por segundo de Ana, que comparte una red y ha cortado dos paquetes.
  await page.route('**/api/vpn/zones/stats', route => route.fulfill({json: {zones: workspace.zones.map(item => {
    const peers = item.zone.members.filter(member => member.identity !== localIdentity).map(member => {
      const connected = item.connectedMembers.includes(member.identity);
      return {identity: member.identity, connected, lastSeen: null, sent: 0, received: 0, totalSent: 2097152, totalReceived: 5242880, sendRate: 0, receiveRate: connected ? 1048576 : 0,
        blockedPackets: 2, limitedPackets: 0, unagreedPackets: 0, mtu: 1372, localMtu: 1420, remoteMtu: 1372, rtt: 8, endpoint: null, negotiated: true, offers: ['192.168.50.0/24'], uses: [], access: 'all', remoteLimit: 0};
    });
    const sum = key => peers.reduce((total, peer) => total + peer[key], 0);
    return {id: item.zone.id, connected: item.connectedPeers, totalSent: sum('totalSent'), totalReceived: sum('totalReceived'), since: null, sendRate: 0, receiveRate: sum('receiveRate'),
      sendHistory: [0, 0], receiveHistory: [0, sum('receiveRate')], peers};
  })}}));
  let configText = '# Mi red\n[Interface]\nAddress = 10.0.2.10/24\n', reviewed;
  await page.route(/\/api\/vpn\/zones\/config/, route => {
    if (route.request().method() === 'GET') {
      const member = new URL(route.request().url()).searchParams.get('for');
      return route.fulfill({json: {file: 'games.conf', path: 'C:\\vpn\\games.conf', text: member ? '# Archivo de Ana\n' : configText, changed: false}});
    }
    reviewed = route.request().postDataJSON().config;
    if (reviewed.includes('DNS')) return route.fulfill({status: 400, json: {error: 'Línea 4: «DNS» no existe en [Interface].'}});
    return route.fulfill({json: {kind: 'update', id: 'games', revision: 1, name: 'Juegos con amigos', changes: [{level: 'warn', text: 'Se comparte <b>192.168.1.0/24</b>.'}]}});
  });
  const {promise: zonesResponseReady, resolve: releaseZonesResponse} = Promise.withResolvers();
  await page.route('**/api/vpn/zones', async route => {
    if (route.request().method() === 'GET') {
      await zonesResponseReady;
      return route.fulfill({json: workspace});
    }
    const data = route.request().postDataJSON();
    let item = workspace.zones.find(entry => entry.zone.id === data.id);
    let code;
    if (data.action === 'create') {
      if (data.subnet === '10.0.0.0/24') return route.fulfill({status: 400, json: {success: false, error: 'La subred coincide con una red en uso.'}});
      item = sample('created', data.name, data.kind, data.subnet, data.address || '192.168.21.1', []);
      workspace.zones.push(item);
    } else if (data.action === 'preferences') {
      item.enabled = data.enabled;
      item.state = data.enabled ? 'active' : 'paused';
      item.connectedMembers = data.enabled ? item.zone.members.slice(1).map(member => member.identity) : [];
      item.connectedPeers = item.connectedMembers.length;
    } else if (data.action === 'invite') {
      assert.equal(data.identity, '02'.repeat(32));
      code = 'qzone1.codigo-exclusivamente-de-prueba';
    } else if (data.action === 'settings') {
      item.settings = data.settings;
      if (data.mtu) item.mtu = data.mtu;
    } else if (data.action === 'import') {
      assert.equal(data.config, reviewed, 'What is applied is exactly what was reviewed');
      configText = data.config;
    } else if (data.action === 'allow-address-requests') {
      item.zone.allowAddressRequests = data.enabled;
    } else if (data.action === 'delete') {
      workspace.zones.splice(workspace.zones.indexOf(item), 1);
    } else if (data.action === 'reserve') {
      item.zone.members.find(member => member.identity === data.identity).address = data.address;
    } else if (data.action === 'request-address') {
      item.zone.members[0].address = data.address;
    } else if (data.action === 'join') {
      assert.equal(data.code, validInvitation);
      item = sample('joined', 'Zona de Ana', 0, '10.20.0.0/24', '10.20.0.10', []);
      item.owned = false;
      item.zone.owner = contact.identity;
      item.zone.allowAddressRequests = true;
      item.settings.allow = data.access;
      workspace.zones.push(item);
    }
    return route.fulfill({json: {success: true, id: item.zone.id, workspace, code, delivering: data.action === 'invite'}});
  });

  let restartRequests = 0;
  await page.route('**/api/restart-as-admin', route => {
    restartRequests++;
    return route.fulfill({json: {success: false}});
  });
  await page.goto(url);
  await page.locator('.nav a[data-page=vpn]').press('Enter');
  releaseZonesResponse();
  await page.getByRole('heading', {name: 'Las que alojas'}).waitFor();
  await page.locator('#vpnSummary').getByText('1 de 2').waitFor();
  await page.locator('#vpnSummary').getByText('↓ 1.0 MB/s').waitFor();
  if (capture) await page.screenshot({path: join(capture, 'zones-permissions.png')});
  await page.getByRole('button', {name: 'Reiniciar como administrador'}).click();
  await page.getByText('No se pudo elevar los permisos.').waitFor();
  assert.equal(restartRequests, 1);
  assert.ok(await page.getByRole('button', {name: 'Reiniciar como administrador'}).isEnabled(), 'A rejected elevation can be retried');
  workspace.requiresAdmin = false;
  await page.locator('#vpnAdminNotice').waitFor({state: 'hidden'});
  if (capture) await page.screenshot({path: join(capture, 'zones-desktop.png')});
  await page.setViewportSize({width: 390, height: 844});
  if (capture) await page.screenshot({path: join(capture, 'zones-mobile.png')});
  await page.getByRole('button', {name: 'Abrir zona Juegos con amigos'}).click();
  await page.getByRole('heading', {name: 'Juegos con amigos'}).waitFor();
  assert.ok(await page.getByRole('button', {name: 'Copiar IP 10.0.2.10'}).first().isVisible());
  if (capture) await page.screenshot({path: join(capture, 'zone-detail-mobile.png')});
  const device = name => page.locator('.vpn-zone-device').filter({hasText: name});
  await device('Ana').getByText('Conectado · 8 ms · MTU 1372').waitFor();
  await device('Ana').getByText('↓ 5.0 MB  ↑ 2.0 MB').waitFor();
  const dialog = page.getByRole('dialog');
  await page.getByRole('button', {name: 'Configurar Ana · Portátil'}).click();
  await dialog.getByText('2 por acceso · 0 por velocidad · 0 sin acuerdo').waitFor();
  await dialog.getByLabel('Qué puede abrir en este equipo').selectOption('ports');
  await dialog.getByLabel('Puertos permitidos').fill('tcp/22');
  await dialog.getByLabel('Bajada máxima (Mbit/s)').fill('2.5');
  await dialog.getByText('Tráfico que va por fuera de la zona').click();
  await dialog.getByLabel('Tráfico tuyo que pasa por Ana · Portátil').selectOption('some');
  assert.equal(await dialog.getByLabel('Redes', {exact: true}).inputValue(), '192.168.50.0/24', 'What the member shares is suggested');
  await dialog.getByText('Conexión', {exact: true}).click();
  await dialog.getByLabel('Solo desde estas redes').fill('203.0.113.0/24');
  if (capture) await page.screenshot({path: join(capture, 'peer-mobile.png')});
  assert.ok(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth), 'The member dialog fits a phone');
  await dialog.getByRole('button', {name: 'Guardar'}).click();
  await device('Ana').getByText('192.168.50.0/24 sale por aquí').waitFor();
  const saved = workspace.zones[0].settings.peers[0];
  assert.deepEqual({allow: saved.allow, down: saved.downloadLimit, up: saved.uploadLimit, routes: saved.routes, from: saved.from, forward: saved.forward, blocked: saved.blocked},
    {allow: 'tcp/22', down: 2500000, up: 0, routes: ['192.168.50.0/24'], from: ['203.0.113.0/24'], forward: null, blocked: false});
  if (capture) await page.screenshot({path: join(capture, 'zone-configured-mobile.png')});

  await page.getByRole('tab', {name: 'Equipos'}).focus();
  await page.keyboard.press('ArrowRight');
  await page.getByText('Solo tú decides las direcciones.').waitFor();
  await page.getByRole('switch', {name: 'Los miembros pueden cambiar su IP'}).check();
  await page.getByText('Cualquiera puede pedir otra dirección libre y la recibe.').waitFor();
  assert.equal(await page.evaluate(() => document.activeElement.getAttribute('aria-label')), 'Los miembros pueden cambiar su IP', 'A switch keeps the focus after redrawing');
  await page.getByRole('button', {name: 'Cambiar el MTU'}).click();
  await dialog.getByLabel('MTU (1200 a 9000)').fill('1380');
  await dialog.getByRole('button', {name: 'Guardar'}).click();
  await page.getByText('1380 bytes como máximo').waitFor();
  assert.equal(workspace.zones[0].settings.peers.length, 1, 'Changing one setting keeps the others');
  if (capture) await page.screenshot({path: join(capture, 'zone-settings-mobile.png'), fullPage: true});

  await page.getByRole('tab', {name: 'Archivo'}).click();
  const editor = page.getByLabel('Configuración de la zona');
  await page.waitForFunction(() => document.querySelector('.vpn-editor')?.value.startsWith('# Mi red'));
  assert.ok(await page.getByRole('button', {name: 'Revisar cambios'}).isDisabled());
  await editor.fill('# Mi red\n[Interface]\nAddress = 10.0.2.10/24\nDNS = 1.1.1.1\n');
  await page.getByRole('button', {name: 'Revisar cambios'}).click();
  await page.getByText('Línea 4: «DNS» no existe').waitFor();
  workspace.zones[1].mtu = 1400; // Un cambio de fuera no puede llevarse lo que se está escribiendo.
  await page.waitForTimeout(3500);
  assert.match(await editor.inputValue(), /DNS/, 'A refresh never discards what is being written');
  await editor.fill('# Mi red\n[Interface]\nAddress = 10.0.2.10/24\nForward = 192.168.1.0/24\n');
  await page.getByRole('button', {name: 'Revisar cambios'}).click();
  await dialog.getByText('Se comparte <b>192.168.1.0/24</b>.').waitFor();
  if (capture) await page.screenshot({path: join(capture, 'zone-changes-mobile.png')});
  await dialog.getByRole('button', {name: 'Aplicar cambios'}).click();
  await dialog.waitFor({state: 'detached'});
  await page.waitForFunction(() => document.querySelector('.vpn-editor')?.value.includes('Forward'));
  await page.getByRole('tab', {name: 'Equipos'}).click();

  await page.getByRole('switch', {name: 'Activar Juegos con amigos'}).uncheck();
  await page.locator('.vpn-zone-power').getByText('Apagada', {exact: true}).first().waitFor();
  if (capture) await page.screenshot({path: join(capture, 'zone-paused-mobile.png')});
  await page.getByRole('button', {name: 'Invitar', exact: true}).click();
  await dialog.getByRole('button', {name: 'Generar invitación'}).click();
  assert.match(await page.getByLabel('Código, por si no le llega').inputValue(), /^qzone1\./);
  await page.keyboard.press('Escape');
  await dialog.waitFor({state: 'detached'});
  await page.getByRole('button', {name: 'Configurar Ana · Portátil'}).click();
  await dialog.getByText('Nombre, IP e identidad').click();
  await dialog.getByLabel('IP en la zona').fill('10.0.2.12');
  await dialog.getByRole('button', {name: 'Guardar'}).click();
  await page.getByRole('button', {name: 'Copiar IP 10.0.2.12'}).waitFor();

  await page.getByRole('button', {name: 'Mis zonas'}).click();
  await page.getByRole('button', {name: 'Crear zona', exact: true}).click();
  await dialog.getByLabel('Nombre de la zona').fill('Laboratorio de casa');
  await dialog.getByRole('radio', {name: /Servicios/}).check();
  assert.equal(await dialog.getByLabel('Subred IPv4').inputValue(), '192.168.21.0/24');
  if (capture) await page.screenshot({path: join(capture, 'zone-create-mobile.png')});
  await dialog.getByLabel('Subred IPv4').fill('10.0.0.0/24');
  await dialog.getByRole('button', {name: 'Crear zona', exact: true}).click();
  await dialog.getByRole('alert').filter({hasText: 'La subred coincide'}).waitFor();
  if (capture) await page.screenshot({path: join(capture, 'zone-conflict-mobile.png')});
  assert.equal(await dialog.getByLabel('Nombre de la zona').inputValue(), 'Laboratorio de casa');
  await dialog.getByLabel('Subred IPv4').fill('192.168.21.0/24');
  await dialog.getByRole('button', {name: 'Crear zona', exact: true}).click();
  await page.getByRole('heading', {name: 'Laboratorio de casa'}).waitFor();
  await page.setViewportSize({width: 320, height: 780});
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await page.getByRole('button', {name: 'Mis zonas'}).click();
  await page.getByRole('button', {name: 'Unirme a una zona'}).focus();
  await page.keyboard.press('Enter');
  assert.ok(await dialog.getByLabel('Código de invitación').evaluate(element => element === document.activeElement));
  await dialog.getByLabel('Código de invitación').fill('qzone1.caducada');
  await page.keyboard.press('Tab');
  await page.keyboard.press('Tab');
  await page.keyboard.press('Enter');
  await dialog.getByRole('alert').filter({hasText: 'El código de invitación no es válido.'}).waitFor();
  await dialog.getByLabel('Código de invitación').fill(validInvitation);
  await dialog.getByRole('button', {name: 'Revisar invitación'}).click();
  const invitation = page.getByRole('dialog', {name: 'Unirme a Zona de Ana'});
  await invitation.waitFor();
  assert.ok(await invitation.evaluate(dialog => dialog.scrollWidth <= dialog.clientWidth), 'Invitation details fit a 320 px phone');
  if (capture) {
    await invitation.locator('code').evaluate(code => { code.textContent = '84EC29C102FC'; });
    await page.screenshot({path: join(capture, 'zone-invitation-mobile.png')});
  }
  await invitation.getByText('10.20.0.0/24 · Tu IP 10.20.0.10').waitFor();
  assert.equal(await invitation.getByLabel('Qué puede abrir en este equipo').inputValue(), 'icmp', 'Joining opens nothing by default');
  await invitation.getByRole('button', {name: 'Aceptar invitación'}).click();
  await page.getByRole('heading', {name: 'Zona de Ana'}).waitFor();
  assert.equal(await page.getByRole('button', {name: 'Invitar', exact: true}).count(), 0, 'Only the zone owner sees member management');
  await page.getByRole('button', {name: 'Solicitar otra IP'}).click();
  await dialog.getByRole('textbox', {name: 'IP que quieres reservar'}).fill('10.20.0.18');
  await dialog.getByRole('button', {name: 'Solicitar IP'}).click();
  await page.getByRole('button', {name: 'Copiar IP 10.20.0.18'}).first().waitFor();
  await page.getByRole('tab', {name: 'Ajustes'}).click();
  await page.getByRole('button', {name: 'Salir', exact: true}).click();
  await page.getByRole('button', {name: 'Salir de la zona'}).click();
  await page.getByRole('heading', {name: 'Las que alojas'}).waitFor();
  assert.equal(await page.getByRole('heading', {name: 'A las que te conectas'}).count(), 0);
  await page.getByRole('switch', {name: 'Activar Servicios'}).check();
  await page.locator('#vpnSummary').getByText('2 de 3').waitFor();
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  assert.deepEqual(errors, []);
  console.log('PASS VPN zones browser: list, totals, members, settings, file, pause, invitation, error recovery and mobile layout');
} finally {
  await closeBrowserFixture(browser, server);
}

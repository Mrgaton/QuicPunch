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
    zone: {id, name, kind, subnet, revision: 1, allowAddressRequests: true, members: [{...localMember, address}, ...members]},
    state: enabled ? 'active' : 'paused', enabled, localIdentity, owned: true, mtu: 1420,
    connectedPeers: enabled ? members.length : 0, connectedMembers: enabled ? members.map(member => member.identity) : []
  });
  const workspace = {canPreviewMigration: true, suggestions: ['10.0.1.0/24', '192.168.21.0/24'], contacts: [contact], zones: [
    {...sample('primary', 'LAN principal', 0, '10.0.0.0/24', '10.0.0.8', []), isPrimary: true},
    sample('games', 'Juegos con amigos', 0, '10.0.2.0/24', '10.0.2.10', [{...contact, address: '10.0.2.11', reserved: false}]),
    sample('services', 'Servicios', 1, '192.168.20.0/24', '192.168.20.10', [{identity: '03'.repeat(32), name: 'Servidor multimedia', address: '192.168.20.11', reserved: true}], false)
  ]};
  const validInvitation = 'qzone1.invitacion-de-prueba';
  await page.route('**/api/vpn/zones/invitation', route => {
    assert.equal(route.request().method(), 'POST');
    if (route.request().postDataJSON().code !== validInvitation)
      return route.fulfill({status: 400, json: {error: 'El código de invitación no es válido.'}});
    return route.fulfill({json: {name: 'Zona de Ana', owner: contact.name, ownerIdentity: contact.identity,
      subnet: '10.20.0.0/24', address: '10.20.0.10'}});
  });
  await page.route('**/api/vpn/zones/migration', async route => {
    if (route.request().method() === 'GET') return route.fulfill({json: {
      revision: 5, subnet: '10.0.0.0/24', address: '10.0.0.8', mtu: 1420, fingerprint: 'fixture',
      members: [{name: contact.name, address: '10.0.0.11', routes: ['192.168.50.0/24']}],
      changes: ['Se conservan las IP mostradas y el MTU. La zona se guarda pausada.', 'Los miembros podrán comunicarse entre sí.']
    }});
    assert.deepEqual(route.request().postDataJSON(), {revision: 5, confirmed: true, fingerprint: 'fixture'});
    workspace.zones.push(sample('migration', 'VPN migrada', 1, '10.0.0.0/24', '10.0.0.8', [], false));
    return route.fulfill({json: {success: true, id: 'migration', workspace}});
  });
  let mtuRequests = 0;
  await page.route('**/api/vpn/zones/mtu', async route => {
    const data = route.request().postDataJSON();
    assert.deepEqual(data, {id: 'games', revision: 1});
    if (++mtuRequests === 2) return route.fulfill({status: 400, json: {success: false, error: 'La ruta cambió durante la medición.'}});
    await new Promise(resolve => setTimeout(resolve, 250));
    workspace.zones.find(item => item.zone.id === 'games').mtu = 1372;
    return route.fulfill({json: {success: true, mtu: 1372, measuredPeers: 1, workspace}});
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
      assert.equal(data.identity, contact.identity);
      code = 'qzone1.codigo-exclusivamente-de-prueba';
    } else if (data.action === 'primary-add') {
      assert.equal(data.identity, contact.identity);
      item.zone.members.push({...contact, address: '10.0.0.11', reserved: false});
    } else if (data.action === 'routing') {
      assert.equal(data.identity, contact.identity);
      item.routing = {gateway: contact.identity, routes: ['192.168.50.0/24'], forward: false};
    } else if (data.action === 'reserve') {
      item.zone.members.find(member => member.identity === data.identity).address = data.address;
    } else if (data.action === 'request-address') {
      item.zone.members[0].address = data.address;
    } else if (data.action === 'join') {
      assert.equal(data.code, validInvitation);
      item = sample('joined', 'Zona de Ana', 0, '10.20.0.0/24', '10.20.0.10', []);
      item.owned = false;
      workspace.zones.push(item);
    }
    return route.fulfill({json: {success: true, id: item.zone.id, workspace, code}});
  });

  await page.goto(url);
  await page.locator('.nav a[data-page=vpn]').press('Enter');
  try {
    await page.waitForFunction(() => document.activeElement.matches('#vpnLegacy h1'));
  } finally {
    releaseZonesResponse();
  }
  await page.getByRole('heading', {name: 'Mis zonas'}).waitFor();
  assert.equal(await page.evaluate(() => document.activeElement.id), 'vpnZonesTitle');
  assert.equal(await page.locator('#vpnLegacy').isVisible(), false);
  assert.match(await page.locator('#vpnZoneList article').first().innerText(), /LAN principal.*Red predeterminada/s);
  if (capture) await page.screenshot({path: join(capture, 'zones-desktop.png')});
  await page.setViewportSize({width: 390, height: 844});
  if (capture) await page.screenshot({path: join(capture, 'zones-mobile.png')});
  await page.getByRole('button', {name: 'Abrir zona LAN principal'}).click();
  await page.getByRole('button', {name: 'Añadir dispositivo'}).click();
  const add = page.getByRole('dialog', {name: 'Añadir a la LAN principal'});
  await add.getByRole('button', {name: 'Añadir dispositivo'}).click();
  await page.getByRole('button', {name: 'Copiar IP 10.0.0.11'}).waitFor();
  assert.equal(await page.getByText('Ajustes avanzados', {exact: true}).count(), 0);
  if (capture) await page.screenshot({path: join(capture, 'primary-lan-mobile.png')});
  await page.getByRole('button', {name: 'Mis zonas'}).click();
  await page.getByRole('button', {name: 'Abrir zona Juegos con amigos'}).click();
  await page.getByRole('heading', {name: 'Juegos con amigos'}).waitFor();
  assert.ok(await page.getByRole('button', {name: 'Copiar IP 10.0.2.10'}).first().isVisible());
  if (capture) await page.screenshot({path: join(capture, 'zone-detail-mobile.png')});
  await page.getByText('Ajustes avanzados', {exact: true}).click();
  await page.getByRole('button', {name: 'Buscar MTU óptimo'}).press('Enter');
  assert.equal(await page.getByRole('button', {name: 'Midiendo…'}).isDisabled(), true);
  await page.getByText('Aplicado tras medir 1 dispositivo.').waitFor();
  assert.ok(await page.getByText('1372 bytes', {exact: true}).isVisible());
  if (capture) await page.screenshot({path: join(capture, 'zone-mtu-mobile.png')});
  await page.getByRole('button', {name: 'Configurar rutas y salida'}).click();
  const routes = page.getByRole('dialog', {name: 'Rutas y salida de la zona'});
  await routes.getByLabel('Modo de salida').selectOption('use');
  await routes.getByRole('textbox', {name: 'Destinos IPv4 (CIDR)'}).fill('192.168.50.0/24');
  if (capture) await page.screenshot({path: join(capture, 'custom-route-mobile.png')});
  await routes.getByRole('button', {name: 'Guardar rutas'}).click();
  await page.getByText('Salida por Ana · Portátil').waitFor();
  await page.getByRole('button', {name: 'Buscar MTU óptimo'}).click();
  await page.getByText('La ruta cambió durante la medición.').waitFor();
  assert.ok(await page.getByText('1372 bytes', {exact: true}).isVisible());
  await page.getByText('Ajustes avanzados', {exact: true}).click();
  await page.getByRole('button', {name: 'Pausar zona'}).click();
  await page.getByRole('button', {name: 'Reanudar zona'}).waitFor();
  await page.getByText('Ajustes avanzados', {exact: true}).click();
  assert.equal(await page.getByRole('button', {name: 'Buscar MTU óptimo'}).isDisabled(), true);
  await page.getByText('Ajustes avanzados', {exact: true}).click();
  if (capture) await page.screenshot({path: join(capture, 'zone-paused-mobile.png')});
  await page.getByRole('button', {name: 'Invitar', exact: true}).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('button', {name: 'Generar invitación'}).click();
  assert.match(await page.getByLabel('Código para compartir con el dispositivo invitado').inputValue(), /^qzone1\./);
  await page.keyboard.press('Escape');
  await dialog.waitFor({state: 'detached'});
  await page.getByRole('button', {name: 'Editar IP'}).last().click();
  await dialog.getByRole('textbox').fill('10.0.2.12');
  await dialog.getByRole('button', {name: 'Guardar IP'}).click();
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
  await page.getByRole('button', {name: 'Configuración VPN anterior'}).click();
  assert.ok(await page.locator('#vpnLegacy').isVisible());
  await page.getByRole('button', {name: 'Configuración VPN anterior'}).click();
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
  await invitation.getByRole('button', {name: 'Aceptar invitación'}).click();
  await page.getByRole('heading', {name: 'Zona de Ana'}).waitFor();
  assert.equal(await page.getByRole('button', {name: 'Invitar', exact: true}).count(), 0, 'Only the zone owner sees member management');
  await page.getByRole('button', {name: 'Solicitar otra IP'}).click();
  await dialog.getByRole('textbox', {name: 'IP que quieres reservar'}).fill('10.20.0.18');
  await dialog.getByRole('button', {name: 'Solicitar IP'}).click();
  await page.getByRole('button', {name: 'Copiar IP 10.20.0.18'}).first().waitFor();
  await page.getByRole('button', {name: 'Mis zonas'}).click();
  await page.setViewportSize({width: 390, height: 844});
  await page.getByRole('button', {name: 'Preparar migración'}).click();
  await dialog.getByText(/Rutas que quedan en la VPN anterior/).waitFor();
  if (capture) await page.screenshot({path: join(capture, 'zone-migration-mobile.png')});
  await dialog.getByRole('button', {name: 'Guardar zona pausada'}).click();
  assert.ok(await dialog.isVisible(), 'Migration requires acknowledgement of access changes');
  await dialog.getByRole('checkbox', {name: 'He revisado los cambios de acceso'}).check();
  await dialog.getByRole('button', {name: 'Guardar zona pausada'}).click();
  await page.getByRole('heading', {name: 'VPN migrada'}).waitFor();
  assert.ok(await page.locator('#vpnZoneDetail').getByText('Pausada', {exact: true}).isVisible());
  assert.deepEqual(errors, []);
  console.log('PASS VPN zones browser: list, detail, pause, invitation, reservation, error recovery and mobile layout');
} finally {
  await closeBrowserFixture(browser, server);
}

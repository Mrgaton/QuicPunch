// Permisos de la vista de prueba: el mismo contrato que PermissionsApiModule con un catálogo leído del código, para que
// los textos y las opciones sean siempre los de la aplicación.
import {readFileSync} from 'node:fs';

const source = readFileSync(new URL('../QuicPunch/Permissions/PermissionCatalog.cs', import.meta.url), 'utf8');
const constants = Object.fromEntries([...source.matchAll(/\b(\w+) = "([^"]+)"/g)].map(([, name, value]) => [name, value]));
const catalog = [...source.matchAll(/new\((\w+), "([^"]+)", (\w+), "([^"]+)",\s*"([^"]+)",\s*PermissionRisk\.(\w+), PermissionEffect\.(\w+), PermissionEffect\.(\w+)([^)]*)\)/g)]
  .map(([, id, name, category, summary, warning, risk, base, administrator, options]) => ({
    id: constants[id], name, category: constants[category], summary, warning, risk: risk.toLowerCase(),
    effects: ['deny', ...(options.includes('CanAsk: false') ? [] : ['ask']), ...(options.includes('NeedsCode: false') ? [] : ['code']), 'allow'],
    base: base.toLowerCase(), administrator: administrator.toLowerCase()
  }));

export function previewPermissions(people, changed, admins) {
  const profiles = [
    {id: 'default', name: 'Contacto', builtIn: true, rules: {}}, {id: 'administrator', name: 'Administrador', builtIn: true, rules: {}}
  ];
  const contacts = new Map();
  let unattended = false;
  const contact = peer => contacts.get(peer.certHash) || contacts.set(peer.certHash, {profile: 'default', rules: {}, temporary: {}, waived: false}).get(peer.certHash);
  const inherited = (id, item) => profiles.find(profile => profile.id === id).rules[item.id] ||
    (id === 'administrator' ? item.administrator : profiles[0].rules[item.id] || item.base);
  const chosen = (own, item) => own.temporary[item.id]?.effect || own.rules[item.id] || inherited(own.profile, item);

  function project() {
    for (const peer of people.filter(entry => entry.isSaved)) {
      const own = contact(peer), control = ['input', 'screen.view', 'audio.listen', 'clipboard.read', 'camera', 'microphone', 'disk.explore'].map(id => catalog.find(item => item.id === id));
      peer.access = {profile: own.profile, profileName: profiles.find(profile => profile.id === own.profile).name,
        exceptions: new Set([...Object.keys(own.rules), ...Object.keys(own.temporary)]).size, codeWaived: own.waived,
        openControl: control.some(item => chosen(own, item) === 'allow' || own.waived && chosen(own, item) === 'code'),
        needsSetup: !own.waived && !peer.verification?.configured && catalog.some(item => chosen(own, item) === 'code')};
    }
  }
  const update = () => { project(); changed(); };
  const state = () => ({success: true, unattended, fault: null, file: 'permissions.json',
    catalog: catalog.map(({base, administrator, ...item}) => item),
    profiles: profiles.map(profile => ({...profile, builtIn: !!profile.builtIn,
      contacts: [...contacts.values()].filter(own => own.profile === profile.id && profile.id !== 'default').length,
      effective: Object.fromEntries(catalog.map(item => [item.id, inherited(profile.id, item)]))}))});
  const view = peer => {
    const own = contact(peer);
    return {success: true, certHash: peer.certHash, profile: own.profile, codeWaived: own.waived, codeConfigured: !!peer.verification?.configured,
      items: catalog.map(item => {
        const effect = chosen(own, item), now = effect === 'code' ? own.waived ? 'allow' : 'ask' : effect;
        return {id: item.id, effect, now: unattended && now === 'ask' ? 'deny' : now, inherited: inherited(own.profile, item),
          source: own.temporary[item.id] ? 'temporary' : own.rules[item.id] ? 'contact' : 'profile', untilUtc: own.temporary[item.id]?.until ?? null};
      })};
  };
  const set = (rules, id, effect) => { if (effect) rules[id] = effect; else delete rules[id]; };

  if (admins) {
    contact(people[0]).profile = contact(people[1]).profile = 'administrator';
    contact(people[0]).waived = true;
    people[1].verification = {configured: true, durationMinutes: 60, recoveryCodesLeft: 8, activeUntilUtc: null, scope: 'address'};
  }
  project();

  return {
    waive(peer, value) { contact(peer).waived = value; update(); },
    handle(path, method, body, json) {
      if (path === '/api/permissions' && method === 'GET') { json(state()); return true; }
      if (path === '/api/permissions') {
        const profile = profiles.find(item => item.id === body.profile);
        if (body.action === 'rule') set(profile.rules, body.capability, body.effect);
        else if (body.action === 'add') profiles.push({id: 'custom-' + profiles.length, name: body.name, rules: body.copyFrom === 'administrator'
          ? Object.fromEntries(catalog.map(item => [item.id, inherited('administrator', item)]))
          : body.copyFrom && body.copyFrom !== 'default' ? {...profiles.find(item => item.id === body.copyFrom).rules} : {}});
        else if (body.action === 'rename') profile.name = body.name;
        else if (body.action === 'reset') profile.rules = {};
        else if (body.action === 'remove') { profiles.splice(profiles.indexOf(profile), 1); for (const own of contacts.values()) if (own.profile === profile.id) own.profile = 'default'; }
        else if (body.action === 'unattended') unattended = body.enabled;
        update(); json(state()); return true;
      }
      if (path !== '/api/permissions/contact') return false;
      const peer = people.find(item => item.certHash === body.certHash);
      if (!peer) { json({success: false, error: 'Guarda este contacto antes de cambiar sus permisos.'}, 404); return true; }
      const own = contact(peer);
      if (body.action) {
        const before = view(peer), next = structuredClone(own);
        if (body.action === 'profile') next.profile = body.profile;
        else if (body.action === 'reset') { next.rules = {}; next.temporary = {}; }
        else {
          delete next.temporary[body.capability];
          if (body.minutes) next.temporary[body.capability] = {effect: body.effect, until: new Date(Date.now() + body.minutes * 60000).toISOString()};
          else set(next.rules, body.capability, body.effect);
        }
        const exposed = before.codeConfigured && !own.waived && before.items.some(item => item.effect === 'code' && chosen(next, catalog.find(entry => entry.id === item.id)) === 'allow');
        if (exposed && (!body.code || body.code === '000000')) {
          json({success: false, codeRequired: true, error: body.code ? 'El código no es correcto.' : 'Escribe un código para dejar de pedirlo.'}, 403);
          return true;
        }
        contacts.set(peer.certHash, next); update();
      }
      json(view(peer)); return true;
    }
  };
}

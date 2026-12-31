// Permisos: los perfiles en Ajustes y la ficha de cada contacto. Las dos vistas son la misma lista de
// capacidades; solo cambia a quién se aplican. Quien decide es siempre este equipo.
(() => {
  const LABELS = {deny: 'Denegar', ask: 'Preguntar', code: 'Con código', allow: 'Permitir'};
  const HINTS = {
    deny: 'Se rechaza sin avisarte.',
    ask: 'Se te pregunta cada vez.',
    code: 'Entra con un código de verificación en dos pasos. Si no lo escribe, se te pregunta.',
    allow: 'Se acepta sin preguntarte.'
  };
  const DURATIONS = [['', 'Siempre'], ['60', '1 hora'], ['480', '8 horas'], ['1440', '24 horas']];
  const DEFAULT = 'default', ADMINISTRATOR = 'administrator';
  const el = (tag, className, text) => QP.el(tag, className, text);
  let state = null, loading = null, chosen = DEFAULT;

  async function post(path, body) {
    const response = await fetch(path, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)});
    let data = {};
    try { data = await response.json(); } catch { }
    if (!response.ok || data.success === false)
      throw Object.assign(new Error(data.error || 'No se pudo guardar el permiso.'), {codeRequired: data.codeRequired === true});
    return data;
  }

  /** Catálogo y perfiles. Se pide una vez y se renueva con cada cambio o al abrir la vista. */
  async function load(fresh = false) {
    if (state && !fresh) return state;
    loading ??= QP.api('/api/permissions').then(data => state = data).finally(() => { loading = null; });
    return loading;
  }
  const capability = id => state?.catalog.find(item => item.id === id);
  const profile = id => state?.profiles.find(item => item.id === id);

  // ---- Lista de capacidades ---------------------------------------------------------------------

  /** Una fila por permiso, agrupadas. `change(item, effect)` recibe null para volver al valor heredado. */
  function matrix(items, change) {
    const root = el('div', 'permission-matrix'), rows = new Map();
    for (const category of [...new Set(items.map(item => item.category))]) {
      const group = el('section', 'permission-group');
      const heading = el('h3', '', category);
      const list = el('div', 'permission-list');
      for (const item of items.filter(entry => entry.category === category)) {
        const row = el('div', 'permission-row');
        const copy = el('div', 'permission-copy');
        const name = el('strong', '', item.name);
        name.id = 'permission-' + (root.dataset.key ??= Math.random().toString(36).slice(2, 8)) + '-' + item.id.replace(/\W/g, '-');
        const origin = el('p', 'permission-origin');
        const note = el('span', '');
        const undo = QP.button('', 'permission-undo', () => void run(item, null));
        origin.append(note, undo);
        const warning = el('p', 'permission-warning', item.warning);
        copy.append(name, el('p', 'permission-summary', item.summary), warning, origin);
        const choice = el('div', 'segmented permission-choice');
        choice.setAttribute('role', 'group');
        choice.setAttribute('aria-labelledby', name.id);
        for (const effect of item.effects) {
          const option = QP.button(LABELS[effect], '', () => { if (option.getAttribute('aria-pressed') !== 'true') void run(item, effect); });
          option.className = '';
          option.dataset.effect = effect;
          option.title = HINTS[effect];
          choice.append(option);
        }
        row.append(copy, choice);
        list.append(row);
        rows.set(item.id, {row, choice, note, undo, origin, warning, item});
      }
      group.append(heading, list);
      root.append(group);
    }
    async function run(item, effect) {
      const {row} = rows.get(item.id);
      if (row.getAttribute('aria-busy') === 'true') return;
      row.setAttribute('aria-busy', 'true');
      try { await change(item, effect); }
      catch (failure) { QP.toast(failure.message, 'error'); }
      finally { row.removeAttribute('aria-busy'); }
    }
    /** `read(item)` → {effect, note, undo}: lo elegido, de dónde sale y el texto para deshacerlo. */
    function paint(read) {
      for (const {row, choice, note, undo, origin, warning, item} of rows.values()) {
        const value = read(item);
        row.dataset.effect = value.effect;
        row.dataset.risk = item.risk;
        for (const option of choice.children) option.setAttribute('aria-pressed', String(option.dataset.effect === value.effect));
        warning.hidden = value.effect !== 'allow' || item.risk === 'low';
        note.textContent = value.note || '';
        undo.hidden = !value.undo;
        undo.textContent = value.undo || '';
        undo.setAttribute('aria-label', `${value.undo || ''}: ${item.name}`);
        origin.hidden = !value.note && !value.undo;
      }
    }
    return {root, paint};
  }

  // ---- Avisos antes de conceder -----------------------------------------------------------------

  /** Explica qué se concede. Se resuelve con {effect, minutes} o null si se abandona. */
  function confirmAllow(item, {who, duration, contact}) {
    return QP.adminGuard.dialog((show, close) => {
      const risk = el('p', 'permission-consequence', item.warning);
      const nodes = [el('h2', '', `Permitir «${item.name}» a ${who}`), el('p', 'admin-lead', 'Se aceptará sin preguntarte.'), risk];
      let minutes = '';
      if (duration) {
        const field = el('fieldset', 'admin-duration'), choices = el('div', 'segmented');
        for (const [value, text] of DURATIONS) {
          const option = QP.button(text, '', () => {
            minutes = value;
            for (const other of choices.children) other.setAttribute('aria-pressed', String(other === option));
          });
          option.className = '';
          option.setAttribute('aria-pressed', String(value === minutes));
          choices.append(option);
        }
        field.append(el('legend', '', 'Durante'), choices);
        nodes.push(field);
      }
      const withCode = item.effects.includes('code') && item.risk === 'high';
      if (withCode) nodes.push(el('p', 'admin-lead', contact
        ? 'Con código, QuicNet comprueba además que es esa persona: si le roban el equipo o la clave, no basta para entrar.'
        : 'Con código, cada contacto tiene que demostrar además que es quien dice ser.'));
      const row = el('div', 'dialog-actions');
      row.append(QP.button('Cancelar', '', () => close(null)),
        QP.button('Permitir', withCode ? '' : 'primary', () => close({effect: 'allow', minutes: minutes ? Number(minutes) : null})));
      if (withCode) row.append(QP.button('Usar código', 'primary', () => close({effect: 'code', minutes: null})));
      row.lastChild.dataset.autofocus = '';
      show(...nodes, row);
    });
  }

  /** Nombre de un perfil y, al crearlo, de cuál parte. Se resuelve con {name, copyFrom} o null. */
  const askProfile = ({title, action, value = '', sources = null}) => QP.adminGuard.dialog((show, close) => {
    const form = el('form', 'admin-form'), field = el('label', 'permission-name'), input = el('input', 'input');
    input.value = value;
    input.maxLength = 40;
    input.required = true;
    input.dataset.autofocus = '';
    field.append(el('span', '', 'Nombre del perfil'), input);
    const cancel = QP.button('Cancelar', '', () => close(null)), save = QP.button(action, 'primary');
    cancel.type = 'button';
    save.type = 'submit';
    const row = el('div', 'dialog-actions');
    row.append(cancel, save);
    form.append(field);
    const source = sources && el('select', 'select');
    if (source) {
      const from = el('label', 'permission-name'), help = el('p', 'permission-source-help');
      for (const item of sources) source.append(new Option(item.name, item.id));
      source.value = DEFAULT;
      help.id = 'permissionSourceHelp';
      source.setAttribute('aria-describedby', help.id);
      const explain = () => {
        const name = profile(source.value).name;
        help.textContent = source.value === ADMINISTRATOR
          ? `Copia lo que permite ahora «${name}». Los cambios que hagas después en «${name}» no le afectan.`
          : (source.value === DEFAULT ? '' : `Copia los cambios propios de «${name}». `) + `Lo que no cambies sigue a «${profile(DEFAULT).name}».`;
      };
      source.addEventListener('change', explain);
      explain();
      from.append(el('span', '', 'Partir de'), source);
      form.append(from, help);
    }
    form.append(row);
    form.addEventListener('submit', event => {
      event.preventDefault();
      if (input.value.trim()) close({name: input.value.trim(), copyFrom: source?.value});
    });
    show(el('h2', '', title), form);
  });

  // ---- Ajustes: perfiles ------------------------------------------------------------------------

  const DESCRIPTIONS = {
    [DEFAULT]: 'Lo que puede hacer cualquier contacto de confianza mientras no le des otro perfil.',
    [ADMINISTRATOR]: 'Para tus propios equipos y quien los gestiona. Lo que da el control pide código.'
  };
  let board = null;

  async function saveProfile(body) {
    state = await post('/api/permissions', body);
    paintProfiles();
    void QP.getStatus?.().catch(() => {});
  }

  function paintProfiles() {
    const root = document.getElementById('permissionProfiles');
    if (!root || !state) return;
    if (!profile(chosen)) chosen = DEFAULT;
    const current = profile(chosen), base = profile(DEFAULT);
    const tabs = document.getElementById('permissionProfileList');
    const focused = tabs.contains(document.activeElement);
    tabs.replaceChildren(...state.profiles.map(item => {
      const tab = el('button', 'permission-profile');
      tab.type = 'button';
      tab.setAttribute('aria-pressed', String(item.id === chosen));
      tab.append(el('strong', '', item.name), el('span', '', item.id === DEFAULT ? 'Para todos los demás'
        : item.contacts === 1 ? '1 contacto' : item.contacts ? item.contacts + ' contactos' : 'Sin usar'));
      tab.addEventListener('click', () => { chosen = item.id; paintProfiles(); });
      return tab;
    }));
    if (focused) tabs.querySelector('[aria-pressed=true]').focus();
    document.getElementById('permissionProfileHelp').textContent = DESCRIPTIONS[chosen] ||
      `Lo que no cambies aquí sigue a «${base.name}». Asígnalo desde la ficha de cada contacto.`;
    document.getElementById('permissionProfileRename').hidden = document.getElementById('permissionProfileRemove').hidden = current.builtIn;
    document.getElementById('permissionProfileReset').hidden = !Object.keys(current.rules).length;
    if (!board) {
      board = matrix(state.catalog, async (item, effect) => {
        if (effect === 'allow' && item.risk !== 'low') {
          const answer = await confirmAllow(item, {who: chosen === DEFAULT ? 'todos tus contactos de confianza' : `«${profile(chosen).name}»`});
          if (!answer) return;
          effect = answer.effect;
        }
        await saveProfile({action: 'rule', profile: chosen, capability: item.id, effect});
      });
      root.replaceChildren(board.root);
    }
    const custom = chosen !== DEFAULT && chosen !== ADMINISTRATOR;
    board.paint(item => {
      const changed = item.id in current.rules;
      return {effect: current.effective[item.id],
        note: changed ? custom ? 'Propio de este perfil.' : 'Cambiado por ti.' : custom ? `Como en «${base.name}».` : '',
        undo: changed ? custom ? `Usar el de «${base.name}»` : 'Volver al valor original' : ''};
    });
    document.getElementById('permissionUnattended').checked = state.unattended;
    const fault = document.getElementById('permissionFault');
    fault.hidden = !state.fault;
    fault.textContent = state.fault || '';
  }

  async function openSettings() {
    try { await load(true); paintProfiles(); }
    catch (failure) { QP.toast(failure.message, 'error'); }
  }

  function bindSettings() {
    const click = (id, action) => document.getElementById(id).addEventListener('click', async () => {
      try { await action(); } catch (failure) { QP.toast(failure.message, 'error'); }
    });
    click('permissionProfileAdd', async () => {
      const answer = await askProfile({title: 'Nuevo perfil', action: 'Crear perfil', sources: state.profiles});
      if (!answer) return;
      const before = new Set(state.profiles.map(item => item.id));
      await saveProfile({action: 'add', ...answer});
      chosen = state.profiles.find(item => !before.has(item.id))?.id || chosen;
      paintProfiles();
    });
    click('permissionProfileRename', async () => {
      const answer = await askProfile({title: 'Cambiar el nombre', action: 'Guardar', value: profile(chosen).name});
      if (answer) await saveProfile({action: 'rename', profile: chosen, name: answer.name});
    });
    click('permissionProfileRemove', async () => {
      const current = profile(chosen);
      if (await QP.confirmAction({title: `Eliminar «${current.name}»`, danger: true, confirmLabel: 'Eliminar perfil',
        message: current.contacts ? `Los contactos que lo usan pasan a «${profile(DEFAULT).name}» y conservan sus excepciones.` : 'Ningún contacto lo está usando.'}))
        await saveProfile({action: 'remove', profile: chosen});
    });
    click('permissionProfileReset', async () => {
      if (await QP.confirmAction({title: `Restablecer «${profile(chosen).name}»`, confirmLabel: 'Restablecer',
        message: 'Se quitan los cambios que has hecho en este perfil. Las excepciones de cada contacto no cambian.'}))
        await saveProfile({action: 'reset', profile: chosen});
    });
    const unattended = document.getElementById('permissionUnattended');
    unattended.addEventListener('change', async () => {
      const enabled = unattended.checked;
      try { await saveProfile({action: 'unattended', enabled}); }
      catch (failure) { unattended.checked = !enabled; QP.toast(failure.message, 'error'); }
    });
    QP.on('settings_section_changed', ({section}) => { if (section === 'permissions') void openSettings(); });
    if (!document.getElementById('settings-permissions').hidden) void openSettings();
  }

  // ---- Ficha de un contacto ---------------------------------------------------------------------

  const findContact = certHash => QP.state.status?.savedPeers?.find(item => item.certHash === certHash);
  const nameOf = item => item?.savedName || item?.name || 'este contacto';
  const until = value => new Date(value).toLocaleString('es', {weekday: 'short', hour: '2-digit', minute: '2-digit'});
  const summaryText = access => !access ? '' : access.profileName +
    (access.exceptions ? ` · ${access.exceptions} ${access.exceptions === 1 ? 'excepción' : 'excepciones'}` : '');

  /** Cambia algo de un contacto. Si con ello entraría sin código teniendo dos pasos, el código se pide aquí primero. */
  async function changeContact(item, body) {
    const request = {certHash: item.certHash, ...body};
    try { return await post('/api/permissions/contact', request); }
    catch (failure) {
      if (!failure.codeRequired) throw failure;
      return await QP.adminGuard.askCode(item, {title: 'Confirma con un código', confirmLabel: 'Aplicar el cambio',
        message: `${nameOf(item)} tiene verificación en dos pasos y con este cambio entraría sin código. Escribe uno válido para confirmarlo.`,
        submit: code => post('/api/permissions/contact', {...request, code})});
    }
  }

  async function open(certHash) {
    const contact = findContact(certHash);
    if (!contact) { QP.toast('El contacto ya no está guardado.', 'error'); return; }
    let data;
    try { [, data] = await Promise.all([load(true), post('/api/permissions/contact', {certHash})]); }
    catch (failure) { QP.toast(failure.message, 'error'); return; }
    const name = nameOf(contact);
    let stop = () => {};
    await QP.adminGuard.dialog((show, close) => {
      const current = () => findContact(certHash) || contact;
      const guard = el('div', 'permission-guard');
      const field = el('div', 'permission-assign');
      const select = el('select', 'select');
      select.id = 'permissionContactProfile';
      select.dataset.autofocus = '';
      const label = el('label', '', 'Perfil');
      label.htmlFor = select.id;
      const help = el('p', '');
      field.append(label, select, help);
      const known = [...state.catalog, ...data.items.filter(item => !capability(item.id)).map(item => ({
        id: item.id, name: 'Aplicación externa', category: 'Otras aplicaciones', summary: item.id, risk: 'high',
        warning: 'La aplicación empieza sin que lo confirmes. Permítelo solo si sabes qué hace.', effects: ['deny', 'ask', 'code', 'allow']}))];

      async function apply(body) {
        const next = await changeContact(current(), body);
        if (next) data = next;
        paint();
        void QP.getStatus?.().catch(() => {});
        return !!next;
      }
      const list = matrix(known, async (item, effect) => {
        let minutes = null;
        if (effect === 'allow' && item.risk !== 'low') {
          const answer = await confirmAllow(item, {who: name, duration: true, contact: true});
          if (!answer) return;
          ({effect, minutes} = answer);
        }
        if (!await apply({action: 'rule', capability: item.id, effect, minutes})) return;
        if (effect === 'code' && !data.codeConfigured && await QP.adminGuard.setup(current())) await reload();
      });
      const reset = QP.button('Quitar las excepciones', '', () => void apply({action: 'reset'}).catch(failure => QP.toast(failure.message, 'error')));

      function paint() {
        select.replaceChildren(...state.profiles.map(item => {
          const option = el('option', '', item.name);
          option.value = item.id;
          return option;
        }));
        select.value = data.profile;
        help.textContent = DESCRIPTIONS[data.profile] || 'Las excepciones de abajo se aplican solo a este contacto.';
        guard.replaceChildren(QP.adminGuard.summary(current()));
        guard.hidden = guard.firstChild.hidden;
        const items = new Map(data.items.map(item => [item.id, item])), base = profile(data.profile)?.name || 'el perfil';
        list.paint(item => {
          const value = items.get(item.id), own = value.source === 'contact' || value.source === 'temporary';
          return {effect: value.effect,
            note: value.source === 'temporary' ? `Solo hasta ${until(value.untilUtc)}. Después, «${LABELS[value.inherited]}».`
              : own ? 'Solo para este contacto.'
              : value.effect === 'code' && data.codeWaived ? 'Este contacto entra sin código.'
              : value.effect === 'code' && !data.codeConfigured ? 'Sin código configurado, se te pregunta.'
              : value.effect === 'ask' && value.now === 'deny' ? 'Se rechaza: este equipo no admite preguntas.' : '',
            undo: own ? `Usar el de «${base}»` : ''};
        });
        reset.hidden = !data.items.some(item => item.source === 'contact' || item.source === 'temporary');
      }
      async function reload() {
        try { data = await post('/api/permissions/contact', {certHash}); paint(); } catch { }
      }
      select.addEventListener('change', async () => {
        const next = select.value;
        select.value = data.profile;
        select.disabled = true;
        try {
          if (next === ADMINISTRATOR && !data.codeConfigured) { await QP.adminGuard.grant(current()); await reload(); }
          else await apply({action: 'profile', profile: next});
        } catch (failure) { QP.toast(failure.message, 'error'); paint(); }
        finally { select.disabled = false; }
      });
      let signature = JSON.stringify([current().access, current().verification]);
      stop = QP.on('status_updated', () => {
        if (!findContact(certHash)) { close(false); return; }
        const next = JSON.stringify([current().access, current().verification]);
        if (next !== signature) { signature = next; void reload(); }
      }) || (() => {});
      const actions = el('div', 'dialog-actions');
      actions.append(reset, QP.button('Cerrar', 'primary', () => close(true)));
      paint();
      show(el('h2', '', `Permisos de ${name}`),
        el('p', 'admin-lead', 'Qué puede pedir o hacer en este equipo. Lo que empieces tú no depende de esto.'), field, guard, list.root, actions);
    }, {className: 'contact-permissions'});
    stop();
  }

  document.addEventListener('click', event => {
    const button = event.target.closest('[data-permissions]');
    if (button && !button.disabled) void open(button.dataset.permissions);
  });
  document.addEventListener('DOMContentLoaded', bindSettings);

  QP.permissions = {open, load, capability, summaryText, changeContact, post, LABELS};
})();

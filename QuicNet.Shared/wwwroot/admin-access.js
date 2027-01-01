// Verificación en dos pasos: configurarla y vigilarla en el equipo protegido, y
// escribir el código desde el equipo que quiere entrar. El equipo protegido es quien decide siempre.
(() => {
  const SNOOZE_KEY = 'quicnet.adminGuardSnooze';
  const SNOOZE_DAYS = 7;
  const DURATIONS = [[15, '15 minutos'], [60, '1 hora'], [480, '8 horas']];
  const SCOPES = [
    ['address', 'Misma dirección', 'Si se corta, puede volver sin código solo desde la misma dirección IP. Desde otra red hay que escribirlo de nuevo. Por Tor, solo vale esa conexión.'],
    ['session', 'Solo esa conexión', 'Al cortarse la conexión hay que escribirlo de nuevo. Es lo más estricto.'],
    ['any', 'Cualquier lugar', 'Mientras dure, vale también desde otra red. Quien robe su clave podría aprovechar un acceso abierto.']
  ];
  const remote = new Map(); // peerId -> {level, activeUntil, durationMinutes, checked, pending}
  let nextId = 0;

  const el = (tag, className, text) => QP.el(tag, className, text);
  const nameOf = item => item?.savedName || item?.name || 'Este contacto';
  const clock = date => date.toLocaleTimeString('es', {hour: '2-digit', minute: '2-digit'});
  const durationText = minutes => DURATIONS.find(entry => entry[0] === minutes)?.[1] || minutes + ' minutos';
  const openUntil = verification => {
    const until = verification?.activeUntilUtc ? new Date(verification.activeUntilUtc) : null;
    return until && until > new Date() ? until : null;
  };
  const find = certHash => {
    const status = QP.state.status;
    return status?.savedPeers?.find(item => item.certHash === certHash) || status?.peers?.find(item => item.certHash === certHash);
  };

  // Sin pasar por QP.api: un contacto antiguo o sin conexión no es un error que haya que registrar.
  async function post(path, body) {
    const response = await fetch(path, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)});
    let data = {};
    try { data = await response.json(); } catch { }
    if (!response.ok || data.success === false) throw new Error(data.error || 'No se pudo completar la solicitud.');
    return data;
  }

  // Un diálogo cuyos pasos se van sustituyendo. Se resuelve con lo que indique close().
  function openDialog(render, {dismissible = () => true, className = ''} = {}) {
    return new Promise(resolve => {
      const opener = document.activeElement;
      const dialog = el('dialog', `admin-guard-dialog ${className}`.trim());
      const id = 'adminGuardTitle' + ++nextId;
      dialog.setAttribute('aria-labelledby', id);
      let result = null;
      const close = value => { result = value; dialog.close(); };
      const focus = () => (dialog.querySelector('[data-autofocus]') || dialog.querySelector('button'))?.focus();
      const show = (...nodes) => {
        dialog.replaceChildren(...nodes);
        const heading = dialog.querySelector('h2');
        if (heading) heading.id = id;
        focus();
      };
      dialog.addEventListener('cancel', event => { if (!dismissible()) event.preventDefault(); });
      dialog.addEventListener('close', () => {
        dialog.remove();
        if (opener?.isConnected) opener.focus({preventScroll: true});
        resolve(result);
      }, {once: true});
      document.body.append(dialog);
      render(show, close);
      dialog.showModal();
      // showModal elige por su cuenta el primer control; el paso ya dijo cuál quiere.
      focus();
    });
  }

  function actions(...buttons) {
    const row = el('div', 'dialog-actions');
    row.append(...buttons);
    return row;
  }

  function codeField(label) {
    const field = el('label', 'admin-code-field');
    const input = el('input', 'input');
    input.inputMode = 'numeric';
    input.autocomplete = 'one-time-code';
    input.maxLength = 7;
    input.placeholder = '000000';
    input.spellcheck = false;
    input.dataset.autofocus = '';
    field.append(el('span', '', label), input);
    return {field, input};
  }

  function errorLine() {
    const line = el('p', 'admin-error');
    line.setAttribute('role', 'alert');
    return line;
  }

  // ---- Equipo protegido: configurar ------------------------------------------------------------

  function choiceStep(item, show, close, proceed) {
    const name = nameOf(item);
    const recommended = el('div', 'admin-recommended');
    recommended.append(el('strong', '', 'Con verificación en dos pasos'), el('span', 'badge yellow', 'Recomendado'),
      el('p', '', 'Para ver o controlar este equipo tendrá que escribir un código de tu app de autenticación. Si alguien le roba el equipo o su identidad, sin el código no puede hacer nada de esto.'));

    const risky = el('div', 'admin-unprotected');
    risky.hidden = true;
    const accept = el('label', 'admin-accept');
    const box = el('input');
    box.type = 'checkbox';
    accept.append(box, el('span', '', 'Entiendo que quien tenga ese equipo, o su clave, podrá controlar este sin que se me pregunte.'));
    const grant = QP.button('Conceder sin verificación', 'danger', async () => {
      grant.disabled = true;
      try {
        await post('/api/permissions/contact', {certHash: item.certHash, action: 'profile', profile: 'administrator'});
        await post('/api/admin-2fa/disable', {certHash: item.certHash, waive: true});
        close(true);
        QP.toast('Acceso de administrador concedido sin verificación');
      } catch (failure) { error.textContent = failure.message; grant.disabled = false; }
    });
    grant.disabled = true;
    box.addEventListener('change', () => { grant.disabled = !box.checked; });
    risky.append(accept, grant);
    const reveal = QP.button('Prefiero no usar verificación', 'ghost admin-reveal', () => {
      risky.hidden = false;
      reveal.hidden = true;
      box.focus();
    });
    const error = errorLine();
    const primary = QP.button('Configurar y conceder', 'primary', proceed);
    primary.dataset.autofocus = '';
    show(el('h2', '', `Hacer administrador a ${name}`),
      el('p', 'admin-lead', 'Podrá manejar el ratón y el teclado, ver tu pantalla, usar la cámara y el micrófono y abrir cualquier archivo al que llegue tu usuario. Con el teclado también puede ejecutar comandos o apagar el equipo.'),
      recommended, reveal, risky, error,
      actions(QP.button('Cancelar', '', () => close(false)), primary));
  }

  // El QR y la misma clave en texto. Se puede cambiar por una propia mientras no se active.
  function keyBlock(item, setup, done) {
    const qr = el('div', 'admin-qr');
    const secret = el('code', 'admin-secret');
    const draw = () => {
      qr.replaceChildren(QuicNetQr.svg(setup.uri, 'Código QR para la app de autenticación'));
      secret.replaceChildren(...setup.secret.match(/.{1,4}/g).map(group => el('span', '', group)));
    };
    draw();

    const shown = el('div', 'admin-key-view');
    const buttons = el('div', 'admin-key-actions');
    const edit = QP.button('Usar otra clave', '', () => {
      own.value = '';
      error.textContent = '';
      shown.hidden = qr.hidden = true;
      editor.hidden = false;
      own.focus();
    });
    buttons.append(QP.button('Copiar', '', () => void QP.copy(setup.secret)), edit);
    shown.append(el('span', 'admin-key-title', 'O escribe esta clave'), secret, buttons);

    const editor = el('div', 'admin-key-edit');
    editor.hidden = true;
    const label = el('label', 'admin-key-title', 'Tu clave');
    const own = el('input', 'input');
    own.id = 'adminOwnKey';
    label.htmlFor = own.id;
    own.autocomplete = 'off';
    own.spellcheck = false;
    own.setAttribute('autocapitalize', 'characters');
    own.placeholder = 'JBSW Y3DP …';
    const help = el('p', '', 'Entre 16 y 64 caracteres: letras de la A a la Z y cifras del 2 al 7. Los espacios no cuentan. Déjala vacía para generar otra.');
    help.id = 'adminOwnKeyHelp';
    own.setAttribute('aria-describedby', help.id);
    const error = errorLine();
    const back = () => { editor.hidden = true; shown.hidden = qr.hidden = false; };
    const use = QP.button('Usar esta clave', 'primary', async () => {
      use.disabled = true;
      error.textContent = '';
      try {
        Object.assign(setup, await post('/api/admin-2fa/setup', {certHash: item.certHash, secret: own.value.trim(), replaces: setup.secret}));
        draw();
        back();
        done();
      } catch (failure) { error.textContent = failure.message; own.focus(); }
      finally { use.disabled = false; }
    });
    // Está dentro del formulario del código: Intro o Escape no deben activar ni cerrar todo.
    own.addEventListener('keydown', event => {
      if (event.key === 'Enter') { event.preventDefault(); if (!use.disabled) use.click(); }
      else if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); back(); edit.focus(); }
    });
    const editButtons = el('div', 'admin-key-actions');
    editButtons.append(QP.button('Volver', '', () => { back(); edit.focus(); }), use);
    editor.append(label, own, help, error, editButtons);
    for (const button of [...buttons.children, ...editButtons.children]) button.type = 'button';

    const key = el('div', 'admin-key');
    key.append(shown, editor);
    const block = document.createDocumentFragment();
    block.append(qr, key);
    return block;
  }

  // Cuánto dura cada código y dónde sigue valiendo. Devuelve los nodos y lo elegido.
  function passOptions(verification) {
    const value = {minutes: verification?.durationMinutes || 60, scope: verification?.scope || 'address'};
    const group = (legend, entries, key, after) => {
      const field = el('fieldset', 'admin-duration'), choices = el('div', 'segmented');
      for (const [id, text] of entries) {
        const option = el('button', 'filter-chip', text);
        option.type = 'button';
        option.setAttribute('aria-pressed', String(id === value[key]));
        option.addEventListener('click', () => {
          value[key] = id;
          for (const other of choices.children) other.setAttribute('aria-pressed', String(other === option));
          after?.();
        });
        choices.append(option);
      }
      field.append(el('legend', '', legend), choices);
      return field;
    };
    const help = el('p', 'admin-scope-help');
    const explain = () => { help.textContent = SCOPES.find(entry => entry[0] === value.scope)[2]; };
    const scope = group('Si se corta la conexión, el código sigue valiendo en', SCOPES, 'scope', explain);
    scope.append(help);
    explain();
    return {value, nodes: [group('Cada código abre el acceso durante', DURATIONS, 'minutes'), scope]};
  }

  async function scanStep(item, show, close, lock, currentCode, grants) {
    show(el('h2', '', 'Verificación en dos pasos'), el('p', 'admin-lead', 'Preparando el código…'),
      actions(QP.button('Cancelar', '', () => close(false))));
    let setup;
    try { setup = await post('/api/admin-2fa/setup', {certHash: item.certHash, currentCode}); }
    catch (failure) {
      const error = errorLine();
      error.textContent = failure.message;
      show(el('h2', '', 'Verificación en dos pasos'), error, actions(QP.button('Cerrar', '', () => close(false))));
      return;
    }

    const lead = el('p', 'admin-lead', `Añádela a una app de autenticación, como Google Authenticator o Aegis, en el móvil de quien vaya a entrar. Aparecerá como «QuicNet (${setup.device})».`);
    const {field, input} = codeField('Código de 6 cifras que muestra la app');
    const scan = el('div', 'admin-scan');
    // En el móvil el teclado taparía el QR: se abre al tocar el campo.
    const touch = matchMedia('(pointer: coarse)').matches;
    const heading = el('h2', '', `Protege el acceso de ${nameOf(item)}`);
    if (touch) { delete input.dataset.autofocus; heading.tabIndex = -1; heading.dataset.autofocus = ''; }
    scan.append(keyBlock(item, setup, () => (touch ? heading : input).focus()));

    const options = passOptions(item.verification);

    const error = errorLine();
    const confirm = QP.button('Activar', 'primary');
    confirm.type = 'submit';
    const form = el('form', 'admin-form');
    form.noValidate = true;
    form.append(lead, scan, field, ...options.nodes, error, actions(QP.button('Cancelar', '', event => { event.preventDefault(); close(false); }), confirm));
    form.addEventListener('submit', async event => {
      event.preventDefault();
      if (scan.querySelector('.admin-key-edit:not([hidden])')) { error.textContent = 'Pulsa «Usar esta clave» o «Volver» antes de activar.'; return; }
      if (input.value.replace(/\D/g, '').length !== 6) { error.textContent = 'Escribe las 6 cifras del código.'; input.focus(); return; }
      confirm.disabled = true;
      error.textContent = '';
      try {
        const result = await post('/api/admin-2fa/confirm', {certHash: item.certHash, code: input.value, ...options.value});
        lock();
        if (grants) await post('/api/permissions/contact', {certHash: item.certHash, action: 'profile', profile: 'administrator'}).catch(failure => QP.toast(failure.message, 'error'));
        recoveryStep(item, result.recoveryCodes, show, close);
      } catch (failure) {
        error.textContent = failure.message;
        confirm.disabled = false;
        input.select();
      }
    });
    for (const button of form.querySelectorAll('.dialog-actions button:first-child')) button.type = 'button';
    show(heading, form);
  }

  function recoveryStep(item, codes, show, close) {
    const list = el('ul', 'admin-recovery');
    list.append(...codes.map(code => el('li', '', code)));
    const saved = el('label', 'admin-accept');
    const box = el('input');
    box.type = 'checkbox';
    saved.append(box, el('span', '', 'Los he guardado en un lugar seguro.'));
    const done = QP.button('Terminar', 'primary', () => close(true));
    done.disabled = true;
    box.addEventListener('change', () => { done.disabled = !box.checked; });
    const copy = QP.button('Copiar códigos', '', () => void QP.copy(codes.join('\n')));
    copy.dataset.autofocus = '';
    show(el('h2', '', 'Guarda los códigos de recuperación'),
      el('p', 'admin-lead', 'Sirven para entrar si pierdes el móvil. Cada uno vale una sola vez y no se volverán a mostrar. Guárdalos fuera de los equipos que pueden entrar.'),
      list, saved, actions(copy, done));
  }

  // Alta o cambio. Con `choose`, primero se ofrece conceder el perfil con o sin verificación.
  async function configure(item, {choose = false, currentCode = ''} = {}) {
    let locked = false;
    const changed = await openDialog((show, close) => {
      const scan = () => void scanStep(item, show, close, () => { locked = true; }, currentCode, choose);
      if (choose) choiceStep(item, show, close, scan);
      else scan();
    }, {dismissible: () => !locked});
    if (changed) await QP.getStatus?.().catch(() => {});
    return !!changed;
  }

  // Pide un código de este equipo para cambiar o quitar la protección.
  function askCurrent(item, {title, message, confirmLabel, danger = false, extra = null, submit}) {
    return openDialog((show, close) => {
      const {field, input} = codeField('Código de la app o de recuperación');
      input.inputMode = 'text';
      input.maxLength = 16;
      const error = errorLine();
      const confirm = QP.button(confirmLabel, danger ? 'danger' : 'primary');
      confirm.type = 'submit';
      const cancel = QP.button('Cancelar', '', () => close(false));
      cancel.type = 'button';
      const form = el('form', 'admin-form');
      form.append(...(extra ? [extra] : []), field, error, actions(cancel, confirm));
      form.addEventListener('submit', async event => {
        event.preventDefault();
        confirm.disabled = true;
        try { close(await submit(input.value)); }
        catch (failure) { error.textContent = failure.message; confirm.disabled = false; input.select(); }
      });
      show(el('h2', '', title), el('p', 'admin-lead', message), form);
    });
  }

  // Cambiar el plazo o el alcance no obliga a volver a escanear; cambiar de móvil, sí.
  async function change(item) {
    const options = passOptions(item.verification);
    const extra = el('div', '');
    const renew = QP.button('Cambiar de móvil o de clave', 'ghost admin-reveal');
    renew.type = 'button';
    extra.append(...options.nodes, renew);
    let replacing = false;
    const pending = askCurrent(item, {title: `Verificación de ${nameOf(item)}`, confirmLabel: 'Guardar', extra,
      message: 'Para cambiarla, escribe un código válido de ahora.',
      submit: async code => {
        if (!code.trim()) throw new Error('Escribe un código.');
        if (replacing) return code;
        await post('/api/admin-2fa/configure', {certHash: item.certHash, code, ...options.value});
        return true;
      }});
    renew.addEventListener('click', () => {
      replacing = true;
      for (const node of extra.children) node.hidden = true;
      const dialog = extra.closest('dialog');
      dialog.querySelector('[type=submit]').textContent = 'Continuar';
      dialog.querySelector('.admin-lead').textContent = 'Escribe un código del móvil actual o uno de recuperación. Después podrás escanear el nuevo.';
      dialog.querySelector('.admin-code-field input').focus();
    });
    const code = await pending;
    // El código se comprueba al pedir el nuevo QR; si no vale, el propio paso lo explica.
    if (typeof code === 'string') return configure(item, {currentCode: code});
    if (code) await QP.getStatus?.().catch(() => {});
    return !!code;
  }

  function remove(item) {
    const keep = el('label', 'admin-accept');
    const box = el('input');
    box.type = 'checkbox';
    keep.append(box, el('span', '', 'Dejar que entre sin código y sin preguntarme. Quien tenga su equipo o su clave tendrá ese mismo acceso.'));
    return askCurrent(item, {title: 'Quitar la verificación', confirmLabel: 'Quitar', danger: true, extra: keep,
      message: `Lo que ${nameOf(item)} abría con un código volverá a preguntarse cada vez.`,
      submit: async code => { await post('/api/admin-2fa/disable', {certHash: item.certHash, code, waive: box.checked}); return true; }});
  }

  async function close(certHash) {
    try {
      await post('/api/admin-2fa/close', {certHash});
      QP.toast('Acceso cerrado');
    } catch (failure) { QP.toast(failure.message, 'error'); }
  }

  // Estado de la verificación de un contacto. Su estructura no cambia, para que las filas
  // guardadas puedan actualizarse sin recrear los botones.
  function summary(item, idKey) {
    const row = el('div', 'admin-guard');
    const verification = item.verification, until = openUntil(verification), access = item.access;
    row.hidden = item.isTrusted === false || !verification?.configured && !access?.needsSetup && !access?.codeWaived;
    const state = !verification?.configured ? 'off' : until ? 'open' : 'on';
    row.dataset.state = state;
    const copy = el('div', 'admin-guard-copy');
    copy.append(el('strong', '', 'Verificación en dos pasos'), el('span', '',
      state === 'off' ? access?.codeWaived ? 'Desactivada. Entra sin código y sin preguntarte.' : 'Sin configurar. Hasta entonces se te pregunta cada vez.'
        : state === 'open' ? `Acceso abierto hasta las ${clock(until)}.`
        : `Activada. Cada código abre ${durationText(verification.durationMinutes)}.` +
          (verification.recoveryCodesLeft <= 2 ? ` Quedan ${verification.recoveryCodesLeft} códigos de recuperación.` : '')));
    const buttons = el('div', 'admin-guard-actions');
    const make = (label, action, style) => {
      const button = el('button', `btn sm ${style}`.trim(), label);
      button.type = 'button';
      button.dataset.adminAction = action;
      button.dataset.cert = item.certHash || '';
      if (idKey) button.dataset.actionKey = idKey + ':guard-' + action;
      button.setAttribute('aria-label', `${label}: verificación de ${nameOf(item)}`);
      return button;
    };
    if (state === 'off') {
      const protect = make('Configurar', 'protect', 'primary');
      const hidden = make('', 'remove', 'ghost');
      hidden.hidden = true;
      buttons.append(protect, hidden);
    } else buttons.append(state === 'open' ? make('Cerrar acceso', 'close', '') : make('Cambiar', 'change', ''), make('Quitar', 'remove', 'ghost'));
    row.append(copy, buttons);
    return row;
  }

  // ---- Equipo protegido: avisos en Inicio -------------------------------------------------------

  function snoozed(hashes) {
    try {
      const value = JSON.parse(localStorage.getItem(SNOOZE_KEY) || 'null');
      return !!value && value.until > Date.now() && hashes.every(hash => value.hashes.includes(hash));
    } catch { return false; }
  }

  const unprotected = status => (status?.savedPeers || []).filter(item =>
    item.access?.openControl && item.isTrusted !== false);

  let announced = '';
  function renderAlerts(status) {
    const warning = document.getElementById('adminGuardAlert'), pass = document.getElementById('adminPassAlert');
    if (!warning || !pass) return;
    const list = unprotected(status), hashes = list.map(item => item.certHash).sort();
    warning.classList.toggle('hidden', !list.length || snoozed(hashes));
    if (list.length) {
      warning.querySelector('strong').textContent = list.length === 1
        ? `${nameOf(list[0])} puede ver o controlar este equipo sin código ni pregunta`
        : `${list.length} contactos pueden ver o controlar este equipo sin código ni pregunta`;
      const primary = warning.querySelector('.admin-alert-protect');
      // Con el código desactivado basta con configurarlo; un permiso concedido a mano se cambia en su ficha.
      const single = list.length === 1 && list[0].access.codeWaived && !list[0].verification?.configured;
      primary.dataset.adminAction = single ? 'protect' : list.length === 1 ? 'permissions' : 'review';
      primary.dataset.cert = list.length === 1 ? list[0].certHash : '';
      primary.textContent = single ? 'Proteger' : 'Revisar';
      // Una sola entrada en el historial de avisos por cada conjunto de contactos sin proteger.
      const key = hashes.join('|');
      if (announced !== key) {
        announced = key;
        QP.emit('notice_history', {type: 'warning', id: 'admin-guard:' + key,
          message: 'Hay contactos que pueden ver o controlar este equipo sin código. Revisa sus permisos en Ajustes, Contactos guardados.'});
      }
    }
    const open = (status?.savedPeers || []).filter(item => openUntil(item.verification));
    pass.classList.toggle('hidden', !open.length);
    if (open.length) {
      const until = new Date(Math.max(...open.map(item => openUntil(item.verification).getTime())));
      pass.querySelector('strong').textContent = open.length === 1
        ? `${nameOf(open[0])} ha entrado con su código hasta las ${clock(until)}`
        : `${open.length} contactos han entrado con su código`;
      pass.querySelector('button').dataset.cert = open.map(item => item.certHash).join(' ');
    }
  }

  // ---- Equipo que quiere entrar ------------------------------------------------------------------

  /** Solo pregunta por un permiso: no cambia lo que ya se sabe del conjunto. */
  async function requires(peerId, capability) {
    const reply = await post('/api/admin-access', {peerId, action: 'require', capability});
    return reply.supported && reply.level === 'protected' && !(reply.activeSeconds > 0);
  }

  async function query(peerId, action = 'status', code = '') {
    const reply = await post('/api/admin-access', {peerId, action, code});
    const entry = {level: reply.supported ? reply.level : 'none', durationMinutes: reply.durationMinutes,
      activeUntil: reply.activeSeconds > 0 ? Date.now() + reply.activeSeconds * 1000 : 0, checked: Date.now()};
    remote.set(peerId, entry);
    paintRemote(peerId);
    return {...reply, ...entry};
  }

  function codeDialog(peerId, name, {optional}) {
    return openDialog((show, close) => {
      let recovery = false;
      const {field, input} = codeField('Código de 6 cifras');
      const error = errorLine();
      const toggle = QP.button('Usar un código de recuperación', 'ghost admin-reveal', () => {
        recovery = !recovery;
        input.value = '';
        input.inputMode = recovery ? 'text' : 'numeric';
        input.maxLength = recovery ? 16 : 7;
        input.placeholder = recovery ? 'XXXXX-XXXXX' : '000000';
        field.querySelector('span').textContent = recovery ? 'Código de recuperación' : 'Código de 6 cifras';
        toggle.textContent = recovery ? 'Usar la app de autenticación' : 'Usar un código de recuperación';
        input.focus();
      });
      toggle.type = 'button';
      const later = QP.button(optional ? 'Seguir sin código' : 'Cancelar', '', () => close(optional ? 'skip' : null));
      later.type = 'button';
      const unlock = QP.button('Desbloquear', 'primary');
      unlock.type = 'submit';
      const form = el('form', 'admin-form');
      form.noValidate = true;
      form.append(field, toggle, error, actions(later, unlock));
      form.addEventListener('submit', async event => {
        event.preventDefault();
        if (!input.value.trim()) { input.focus(); return; }
        unlock.disabled = true;
        error.textContent = '';
        try {
          const reply = await query(peerId, 'unlock', input.value);
          if (reply.result === 'Unlocked') { close('unlocked'); return; }
          error.textContent = reply.result === 'Locked'
            ? `Demasiados intentos. Vuelve a probar en ${Math.max(1, Math.ceil(reply.retrySeconds / 60))} min.`
            : reply.result === 'CodeAlreadyUsed' ? 'Ese código ya se ha usado. Espera a que cambie en la app.'
            : reply.result === 'WrongCode' ? `El código no es correcto. Quedan ${reply.attemptsLeft} intentos.`
            : 'Ese equipo ya no pide código.';
        } catch (failure) { error.textContent = failure.message; }
        unlock.disabled = false;
        input.select();
      });
      show(el('h2', '', `Código para ${name}`),
        el('p', 'admin-lead', `Ese equipo pide verificación en dos pasos. Escribe el código de su cuenta «QuicNet» en tu app de autenticación.`
          + (optional ? ' Sin código, tendrá que aceptar allí cada petición.' : '')), form);
    });
  }

  const peerName = peerId => QP.state.status?.peers?.find(peer => peer.id === peerId)?.name || 'este contacto';

  /** Antes de pedir algo que ese equipo abre con un código. Devuelve false si se abandona la acción. */
  async function ensure(peerId, ...capabilities) {
    try {
      const needed = await Promise.all(capabilities.map(capability => requires(peerId, capability)));
      if (!needed.some(Boolean)) return true;
    } catch { return true; }
    return await codeDialog(peerId, peerName(peerId), {optional: true}) !== null;
  }

  /** Ese equipo pide un código y ahora mismo no hay un acceso abierto. */
  const locked = peerId => { const entry = remote.get(peerId); return entry?.level === 'protected' && !(entry.activeUntil > Date.now()); };

  function fillRemote(block, peerId) {
    const entry = remote.get(peerId);
    block.hidden = entry?.level !== 'protected';
    if (block.hidden) return;
    const open = entry.activeUntil > Date.now();
    block.dataset.state = open ? 'open' : 'on';
    block.querySelector('span').textContent = open
      ? `Abierto hasta las ${clock(new Date(entry.activeUntil))}.` : 'Bloqueado. Pide un código de tu app de autenticación.';
    const button = block.querySelector('button');
    button.dataset.adminAction = open ? 'lock' : 'unlock';
    button.textContent = open ? 'Cerrar' : 'Introducir código';
    button.classList.toggle('primary', !open);
  }

  function paintRemote(peerId) {
    for (const block of document.querySelectorAll('[data-admin-remote]'))
      if (block.dataset.adminRemote === peerId) fillRemote(block, peerId);
  }

  function refreshRemote(peerId) {
    const entry = remote.get(peerId);
    if (entry && (entry.pending || Date.now() - entry.checked < 15000)) return;
    remote.set(peerId, {...entry, pending: true, checked: Date.now()});
    query(peerId).catch(() => remote.set(peerId, {level: 'none', checked: Date.now()}));
  }

  /** Bloque «tu acceso con código» del contacto; solo aparece si ese equipo pide código. */
  function remoteBlock(peer, idKey) {
    const block = el('div', 'admin-guard admin-guard-remote');
    block.dataset.adminRemote = peer.id;
    const copy = el('div', 'admin-guard-copy');
    copy.append(el('strong', '', 'Tu acceso con código'), el('span', ''));
    const button = el('button', 'btn sm');
    button.type = 'button';
    button.dataset.peer = peer.id;
    if (idKey) button.dataset.actionKey = idKey + ':guard-remote';
    const actionRow = el('div', 'admin-guard-actions');
    actionRow.append(button);
    block.append(copy, actionRow);
    fillRemote(block, peer.id);
    refreshRemote(peer.id);
    return block;
  }

  document.addEventListener('click', async event => {
    const button = event.target.closest('[data-admin-action]');
    if (!button || button.disabled) return;
    const action = button.dataset.adminAction;
    if (action === 'snooze') {
      const hashes = unprotected(QP.state.status).map(item => item.certHash);
      try { localStorage.setItem(SNOOZE_KEY, JSON.stringify({until: Date.now() + SNOOZE_DAYS * 864e5, hashes})); } catch { }
      renderAlerts(QP.state.status);
      return;
    }
    if (action === 'review') { QP.navigate('settings', '/settings.html?section=contacts'); return; }
    if (action === 'unlock') {
      if (await codeDialog(button.dataset.peer, peerName(button.dataset.peer), {optional: false}) === 'unlocked')
        QP.toast('Acceso abierto');
      return;
    }
    if (action === 'lock') {
      try { await query(button.dataset.peer, 'lock'); } catch (failure) { QP.toast(failure.message, 'error'); }
      return;
    }
    if (action === 'close') { for (const cert of button.dataset.cert.split(' ')) await close(cert); return; }
    const item = find(button.dataset.cert);
    if (!item) return;
    if (action === 'permissions') void QP.permissions.open(item.certHash);
    else if (action === 'protect') { if (await configure(item)) QP.toast('Verificación en dos pasos activada'); }
    else if (action === 'change') { if (await change(item)) QP.toast('Verificación actualizada'); }
    else if (action === 'remove') { if (await remove(item)) QP.toast('Verificación desactivada'); }
  });

  // Los pases caducan solos: refresca lo visible sin esperar a otro cambio de estado.
  setInterval(() => {
    if (document.hidden) return;
    renderAlerts(QP.state.status);
    for (const block of document.querySelectorAll('[data-admin-remote]')) {
      refreshRemote(block.dataset.adminRemote);
      fillRemote(block, block.dataset.adminRemote);
    }
  }, 30000);

  QP.on('status_updated', renderAlerts);
  QP.adminGuard = {grant: item => configure(item, {choose: true}), setup: item => configure(item), askCode: askCurrent, dialog: openDialog,
    unlock: async peerId => await codeDialog(peerId, peerName(peerId), {optional: false}) === 'unlocked', summary, remoteBlock, ensure, locked, renderAlerts};
})();

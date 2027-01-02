globalThis.QuicNetRemoteInput = (() => {
  const endpoint = '/api/voice/remote-input';
  const keys = new Set(['Backspace', 'Tab', 'Enter', 'Escape', 'PageUp', 'PageDown', 'End', 'Home',
    'ArrowLeft', 'ArrowUp', 'ArrowRight', 'ArrowDown', 'Insert', 'Delete']);
  const physicalKeys = new Set([...keys, 'Minus', 'Equal', 'BracketLeft', 'BracketRight', 'Semicolon', 'Quote', 'Backquote',
    'Backslash', 'Comma', 'Period', 'Slash', 'Space', 'IntlBackslash', 'CapsLock', 'NumLock', 'ScrollLock', 'PrintScreen',
    'ContextMenu', 'NumpadEnter', 'NumpadMultiply', 'NumpadSubtract', 'NumpadAdd', 'NumpadDecimal', 'NumpadDivide']);
  const isPhysical = code => physicalKeys.has(code) || /^(Key[A-Z]|Digit[0-9]|Numpad[0-9]|F(?:[1-9]|1[0-9]|2[0-4])|(?:Control|Shift|Alt|Meta)(?:Left|Right))$/.test(code);
  let session = null, revision = -1, driving = null, busy = false, capturePending = false;
  let banner, status, primary, stop, dialog, permission, detail;
  const android = /Android/i.test(navigator.userAgent);
  let clipboardPermission, clipboardConsent, clipboardToggle, clipboardSend, clipboardReceive;
  let lastClipboard = null, pendingClipboard = null, watchClipboard = false, nativeClipboard = false;
  let queue = [], sending = false, flushTimer = 0, lastFlush = -Infinity;
  // The other computer accepts a limited number of events per second, and a fast mouse or touch screen reports many more.
  // The ones that say what their mouse can do also accept it four times as often.
  const flushInterval = () => session?.mouse ? 4 : 16;
  // What the browser calls its buttons, and the bit of each one in `buttons`.
  const buttonBits = [1, 4, 2, 8, 16];
  const maxStep = 4096;
  const viewers = new Set();
  let pendingDrive = null;
  let scaleTimer = 0;
  let scalePreference = null, restoreScale = false;

  function post(action, data = {}) {
    return QP.api(endpoint, { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ action, ...data }) });
  }

  function update(data) {
    if (!Number.isInteger(data.revision) || data.revision <= revision) return;
    revision = data.revision;
    nativeClipboard = !!data.nativeClipboard;
    if (data.message) QP.toast(data.message, 'warning');
    const oldId = session?.id, wasClipboardActive = clipboardActive();
    session = data.session;
    if (pendingDrive !== session?.id) pendingDrive = null;
    clearTimeout(scaleTimer); scaleTimer = 0;
    if (oldId !== session?.id) {
      scalePreference = null;
      restoreScale = false;
      clearTimeout(flushTimer); flushTimer = 0; queue = []; driving?.pause(false);
    }
    if (oldId !== session?.id || !clipboardActive()) {
      lastClipboard = null; pendingClipboard = null; watchClipboard = false;
    }
    if (dialog.open && (session?.active || !session?.incoming || dialog.dataset.requestId !== session.id)) dialog.close();
    banner.hidden = !session || !!document.fullscreenElement && !session.incoming;
    banner.classList.toggle('is-incoming', !!session?.incoming);
    if (session) {
      status.textContent = session.incoming
        ? session.active ? `${session.peerName} controla tu equipo${android || session.stopKeys === false ? '' : ' · Mantén Ctrl + Alt + F12 para detener'}`
          : `${session.peerName} solicita controlar tu ratón y teclado`
        : session.active ? `Control autorizado por ${session.peerName}` : `Esperando la confirmación de ${session.peerName}`;
      primary.hidden = !session.incoming || session.active;
      stop.textContent = session.active ? 'Detener control' : session.incoming ? 'Rechazar' : 'Cancelar solicitud';
    }
    renderClipboard();
    applySwitchScale();
    if ((!wasClipboardActive || oldId !== session?.id) && clipboardActive() && !nativeClipboard)
      void readClipboard(false);
  }

  const controls = peerId => session?.active && !session.incoming && session.peerId === peerId;
  // Keep the original choice across encoder restarts. Rounding at every hop would drift on the way back.
  function scaleForSwitch(peerId, previous, next) {
    if (!controls(peerId)) return null;
    const scaling = session.scaling, virtual = next?.Id?.startsWith('virtual:');
    // A computer thinks of a monitor on a desk: on a phone its text would be tiny. This choice stays in that screen.
    if (!scalePreference && virtual && matchMedia('(pointer: coarse)').matches) scalePreference = { level: 2, target: null, automatic: true };
    if (scalePreference?.automatic) return virtual ? scalePreference : null;
    if (!scalePreference && !scaling?.level) return null;
    const span = display => display?.Width > 0 && display.Height > 0
      ? Math.max(display.Width / innerWidth, display.Height / innerHeight) : null;
    const basis = scalePreference ?? { level: scaling.level, percent: scaling.percents?.[scaling.level], source: previous };
    const from = span(basis.source), to = span(next);
    return { ...basis, target: basis.percent && from && to ? basis.percent * to / from : null };
  }

  function applySwitchScale() {
    if (!restoreScale || !session?.active || !session.scaling || document.hidden) return;
    restoreScale = false;
    const { levels, percents, level } = session.scaling, target = scalePreference.target;
    const nearest = target && percents ? percents.reduce((best, value, index) =>
      Math.abs(value - target) < Math.abs(percents[best] - target) ? index : best, 0)
      : Math.min(levels - 1, scalePreference.level);
    if (nearest !== level) void setScale(nearest, true);
  }

  // The other computer answers with the size it has ended up with, which arrives as a new state.
  async function setScale(level, restoring = false) {
    if (!session?.active || !session.scaling || scaleTimer) return;
    if (!restoring) scalePreference = null;
    const id = session.id;
    const failed = message => {
      if (session?.id !== id) return;
      clearTimeout(scaleTimer); scaleTimer = 0;
      for (const viewer of viewers) viewer.render();
      QP.toast(message, 'error');
    };
    scaleTimer = setTimeout(failed, 6000, 'El otro equipo no ha respondido al cambio de tamaño.');
    for (const viewer of viewers) viewer.render();
    try { await post('scale', { id, level }); }
    catch (error) { failed(error.message); }
  }

  const clipboardActive = () => !!session?.active && !!session.clipboardAllowed && !!session.clipboardEnabled;
  const clipboardCanToggle = () => !!session?.active && session.fullKeyboard && (session.incoming || session.clipboardAllowed);
  // Each computer switches its own side; text only travels once both have.
  const clipboardOwn = () => !!(session?.incoming ? session.clipboardAllowed : session?.clipboardEnabled);
  function renderClipboard() {
    clipboardToggle.hidden = !clipboardCanToggle();
    clipboardToggle.setAttribute('aria-pressed', String(clipboardOwn()));
    clipboardToggle.textContent = !clipboardOwn() ? 'Compartir portapapeles'
      : clipboardActive() ? 'Portapapeles compartido' : 'Portapapeles permitido';
    clipboardToggle.title = 'Copiar texto en un equipo y pegarlo en el otro durante este control';
    clipboardSend.hidden = !clipboardActive();
    clipboardReceive.hidden = !clipboardActive() || pendingClipboard == null;
    for (const viewer of viewers) viewer.render();
  }
  async function setClipboard() {
    if (!clipboardCanToggle()) return;
    const id = session.id, enabled = !clipboardOwn();
    await act('clipboard-toggle', { id, enabled });
    if (session?.id !== id || clipboardOwn() !== enabled) return;
    QP.toast(!enabled ? 'Portapapeles sin compartir.'
      : clipboardActive() ? 'Portapapeles compartido: lo que copies en un equipo se puede pegar en el otro.'
        : `Permitido. ${session.peerName} tiene que activar «Portapapeles» en su visor; hasta entonces no se comparte nada.`, 'info');
  }
  async function sendClipboard(text, force = false) {
    if (!clipboardActive() || !text || text.length > 8192 || !force && text === lastClipboard) return;
    const id = session.id;
    const previous = lastClipboard;
    lastClipboard = text;
    try { await post('clipboard', { id, text }); }
    catch (error) {
      if (session?.id === id && lastClipboard === text) lastClipboard = previous;
      QP.toast(error.message, 'error');
    }
  }
  async function readClipboard(send, force = false) {
    if (!clipboardActive()) return;
    const id = session.id;
    try {
      const text = await navigator.clipboard.readText();
      if (session?.id !== id || !clipboardActive()) return;
      watchClipboard = true;
      if (send) await sendClipboard(text, force);
      else lastClipboard = text;
    } catch {
      watchClipboard = false;
      if (send) QP.toast('Pega el texto en el visor para compartirlo con el contacto.', 'warning');
    }
  }
  function sendCurrentClipboard() {
    if (!clipboardActive()) return;
    if (nativeClipboard) void act('clipboard-send-local', { id: session.id });
    else void readClipboard(true, true);
  }
  async function receiveClipboard() {
    const text = pendingClipboard, id = session?.id;
    if (!clipboardActive() || text == null) return;
    try {
      await navigator.clipboard.writeText(text);
      if (session?.id !== id || pendingClipboard !== text) return;
      pendingClipboard = null;
      renderClipboard();
    } catch { renderClipboard(); }
  }

  async function act(action, data) {
    if (busy) return;
    busy = true;
    try { update(await post(action, data)); }
    catch (error) { QP.toast(error.message, 'error'); }
    finally { busy = false; }
  }

  // Only an explicit local request may enter control when approval and video
  // arrive. A status refresh or a restored session must never start driving.
  function requested(data, scale = null) {
    update(data);
    if (!data.session || session?.id !== data.session.id || session.incoming || document.hidden) return;
    pendingDrive = session.id;
    if (scale) {
      scalePreference = scale;
      restoreScale = true;
      applySwitchScale();
    }
    for (const viewer of viewers) viewer.videoReady();
  }

  function endOutgoing() {
    pendingDrive = null;
    if (session && !session.incoming) {
      const id = session.id;
      clearTimeout(flushTimer); flushTimer = 0; queue = [];
      driving?.pause(false);
      void post('stop', { id }).then(update).catch(error => QP.toast(error.message, 'error'));
    }
  }

  function enqueue(input) {
    if (!session?.active || session.incoming) return;
    const previous = queue.at(-1);
    const delta = input.kind === 'scroll' && previous?.kind === 'scroll' && !input.horizontal === !previous.horizontal
      ? previous.delta + input.delta : 0;
    if (input.kind === 'move' && previous?.kind === 'move' && !input.relative === !previous.relative) {
      // A position replaces the previous one; a step is added to it.
      const dx = input.relative ? previous.dx + input.dx : 0, dy = input.relative ? previous.dy + input.dy : 0;
      if (Math.max(Math.abs(dx), Math.abs(dy)) > maxStep) queue.push(input);
      else if (input.relative && !dx && !dy) queue.pop();
      else queue[queue.length - 1] = input.relative ? { ...input, dx, dy } : input;
    }
    else if (delta && Math.abs(delta) <= 480) queue[queue.length - 1] = { ...input, delta };
    else queue.push(input);
    if (queue.length > 64) { endOutgoing(); return; }
    scheduleFlush();
  }
  function scheduleFlush() {
    if (!flushTimer && !sending) flushTimer = setTimeout(flush, Math.max(0, flushInterval() - (performance.now() - lastFlush)));
  }

  async function flush() {
    flushTimer = 0;
    if (!session?.active || session.incoming || !queue.length) return;
    const id = session.id;
    sending = true;
    try {
      lastFlush = performance.now();
      const data = { id, inputs: queue.splice(0, 16) };
      // The open connection answers at once. A request for each movement leaves a phone with pauses that are noticed.
      await (QP.isWsConnected ? QP.wsRequest('remote-input', data) : post('input', data));
    } catch (error) {
      // It is not known what arrived, so nothing may stay pressed. The next events travel as requests until it is back.
      if (error.disconnected && session?.id === id) queue.unshift({ kind: 'release' });
      else if (session?.id === id) {
        QP.toast(error.message, 'error');
        endOutgoing();
      }
    } finally {
      sending = false;
      if (queue.length) scheduleFlush();
    }
  }

  function attach(entry, body, actions, openFullscreen, frameGeometry, icon) {
    const mobile = android || matchMedia("(pointer:coarse)").matches;
    if (entry.isLocal) return null;
    const control = QP.el('button', 'btn ghost sm screen-input-btn');
    const stopControl = QP.el('button', 'btn danger sm screen-input-btn');
    const keyboard = QP.el('button', 'btn ghost sm screen-input-btn');
    const fullKeyboard = QP.el('button', 'btn ghost sm screen-input-btn', 'Teclado completo');
    fullKeyboard.title = 'Enviar atajos · Ctrl + Alt + Mayús + Escape para salir del modo';
    const captureMouse = QP.el('button', 'btn ghost sm screen-input-btn', 'Capturar ratón');
    captureMouse.title = 'Para juegos y programas 3D: el ratón y el teclado quedan en el equipo remoto · Ctrl + Alt + Mayús + Escape para salir';
    const quality = QP.el('button', 'btn ghost sm screen-input-btn');
    const authorized = QP.el('span', 'remote-authorized');
    const monitors = QP.el('select', 'screen-input-monitors');
    monitors.setAttribute('aria-label', 'Pantalla remota');
    const clipToggle = QP.el('button', 'btn ghost sm screen-input-btn', 'Portapapeles');
    const clipSend = QP.el('button', 'btn ghost sm screen-input-btn', 'Enviar texto copiado');
    const clipReceive = QP.el('button', 'btn ghost sm screen-input-btn', 'Copiar texto recibido');
    const field = QP.el('input', 'screen-input-field');
    field.type = 'text'; field.autocomplete = 'off'; field.autocapitalize = 'off'; field.spellcheck = false;
    field.setAttribute('aria-label', 'Escribir en el equipo remoto');
    field.setAttribute('autocorrect', 'off');
    field.inputMode = 'text';
    field.placeholder = 'Escribir en el equipo remoto';
    for (const button of [control, quality, stopControl, keyboard, fullKeyboard, captureMouse, clipToggle, clipSend, clipReceive]) button.type = 'button';
    actions.append(control, quality, keyboard, fullKeyboard, captureMouse, monitors, clipToggle, clipSend, clipReceive, stopControl, field);
    // Buttons with an icon say what they do in their title.
    const describe = (button, label, glyph, title = label) => {
      button.title = title;
      button.setAttribute('aria-label', label);
      if (!button.firstChild) button.append(icon(glyph));
    };
    describe(quality, 'Pantalla, resolución y códec', 'settings', 'Pantalla, resolución y códec que te envía');
    describe(keyboard, 'Teclado', 'keyboard', 'Escribir en el equipo remoto');
    let gestures, tools, announced;
    let showKeyboard = false, captureKeys = false, ownKeyboard = false, monitor = null, monitorList = null, monitorSignature = '';
    const heldKeys = new Set();

    if (mobile) {
      entry.cardEl.classList.add('has-touch-input');
      entry.headerEl.querySelector('.screen-tile-meta').append(authorized);
    } else control.before(authorized);
    const viewer = {
      mobile,
      // Why the sender could not be controlled now. `check` asks it again, since it may have changed.
      issue: '', check: null,
      // Why its picture could not be changed from here; unknown until it answers. `configure` opens the dialog.
      manageIssue: null, screens: null, configure() {}, installScreen() {}, deviceScreen() {},
      get manageable() { return entry.kind !== 'camera' && (viewer.manageIssue === '' || viewer.manageIssue != null && !!QP.adminGuard?.locked(entry.peerId)); },
      setIssue(text, manageIssue = null, screens = null) {
        if (viewer.issue === text && viewer.manageIssue === manageIssue && JSON.stringify(viewer.screens) === JSON.stringify(screens)) return;
        viewer.screens = screens;
        viewer.issue = text; viewer.manageIssue = manageIssue; viewer.render();
      },
      request() { control.click(); },
      get approved() { return session?.active && !session.incoming && session.peerId === entry.peerId; },
      videoReady() {
        if (!mobile || !viewer.approved || pendingDrive !== session.id || entry.kind === 'camera' ||
            document.hidden || !entry.cardEl.isConnected || !entry.loadingEl.classList.contains('hidden')) return;
        pendingDrive = null;
        void startDriving();
      },
      bindMenu(menu) { tools?.bindMenu(menu); },
      back() { return viewer.driving && tools?.back(); },
      refreshCursor() { gestures?.project(false, false); },
      zoomPoint() { return viewer.driving ? gestures?.place : null; },
      pointerAt(position) { gestures?.report(position); },
      refreshStats() { if (viewer.driving) tools?.stats(); },
      get driving() { return driving === viewer; },
      get monitor() { return monitor; },
      capturesKeyboard(event) {
        if (!viewer.driving || !captureKeys || event.target !== body) return false;
        if (event.key === 'Escape' && event.ctrlKey && event.altKey && event.shiftKey) {
          event.preventDefault(); event.stopImmediatePropagation();
          stopKeyboard();
          mouse.stop();
        }
        return true;
      },
      render() {
        const ours = session?.peerId === entry.peerId && !session.incoming;
        const approved = ours && session.active;
        control.hidden = entry.kind === 'camera' || !!session && !ours;
        control.disabled = ours && !session.active;
        control.classList.toggle('is-request', !ours);
        control.setAttribute('aria-disabled', String(!ours && !!viewer.issue));
        const label = viewer.driving ? 'Solo ver' : approved ? 'Controlar' : ours ? 'Esperando permiso…' : 'Solicitar control';
        describe(control, label, 'pointer', !ours && viewer.issue || label);
        control.setAttribute('aria-pressed', String(mobile ? !!approved : viewer.driving));
        quality.hidden = !viewer.manageable;
        keyboard.hidden = !viewer.driving || session?.keyboardAvailable === false;
        fullKeyboard.hidden = keyboard.hidden || !session?.fullKeyboard;
        fullKeyboard.setAttribute('aria-pressed', String(captureKeys));
        captureMouse.hidden = mobile || !viewer.driving || session?.mouse !== 2 || !body.requestPointerLock;
        captureMouse.setAttribute('aria-pressed', String(mouse.captured));
        authorized.textContent = approved ? 'Control autorizado' : 'Esperando permiso…';
        authorized.hidden = mobile ? !approved : !ours || viewer.driving;
        // The answer may arrive while the bar is hidden.
        const state = ours ? approved ? 'approved' : 'asked' : '';
        if (state && announced !== state) entry.viewer.edgeBar.announce();
        announced = state;
        entry.cardEl.classList.toggle('has-remote-permission', !!approved && mobile);
        if (mobile && ours && entry.cardEl.isConnected && entry.kind !== 'camera' && !entry.cardEl.closest('[hidden]')) banner.hidden = true;
        stopControl.hidden = !ours;
        describe(stopControl, approved ? 'Detener control' : 'Cancelar solicitud', 'stop');
        if (keyboard.hidden) showKeyboard = false;
        field.hidden = !viewer.driving || !showKeyboard;
        const nextMonitors = approved ? session.monitors ?? null : null;
        const signature = JSON.stringify(nextMonitors);
        if (monitorSignature !== signature) {
          monitorSignature = signature;
          monitorList = nextMonitors;
          const wasCropped = monitor != null;
          monitor = null;
          monitors.replaceChildren(new Option('Todas las pantallas', ''), ...(monitorList || []).map((item, index) => new Option(item.name, String(index))));
          if (wasCropped) {
            entry.viewer.reset();
            if (approved && viewer.driving) {
              viewer.pause();
              QP.toast('Han cambiado las pantallas. Vuelve a pulsar Controlar.', 'warning');
            }
          }
          gestures?.reset();
        }
        monitors.hidden = !monitorList || monitorList.length < 2;
        clipToggle.hidden = !approved || !clipboardCanToggle();
        clipToggle.setAttribute('aria-pressed', String(!!session?.clipboardEnabled));
        clipSend.hidden = !approved || !clipboardActive();
        clipReceive.hidden = !approved || !clipboardActive() || pendingClipboard == null;
        entry.cardEl.classList.toggle('is-driving-screen', viewer.driving);
        tools?.render(!!session?.fullKeyboard, approved ? session.scaling : null, !!scaleTimer);
        viewer.videoReady();
      },
      pause(release = true) {
        if (session?.peerId === entry.peerId) pendingDrive = null;
        if (!viewer.driving) return false;
        driving = null;
        gestures?.cancel(false);
        if (release) enqueue({ kind: 'release' });
        mouse.stop();
        stopKeyboard(false);
        entry.cardEl.classList.remove('has-hidden-stream-header');
        entry.cardEl.closest('#view-voice')?.classList.remove('is-media-idle');
        mouse.cancel();
        showKeyboard = false; field.value = '';
        viewer.render();
        return true;
      },
      destroy() {
        viewer.pause();
        tools?.destroy();
        mouse.destroy();
        window.removeEventListener('blur', deactivate);
        window.removeEventListener('orientationchange', deactivate);
        if (mobile && session?.peerId === entry.peerId && !session.incoming) banner.hidden = false;
        viewers.delete(viewer);
      }
    };

    function releaseInput() {
      if (!viewer.driving) return;
      gestures?.cancel();
      if (mouse.cancel() || captureKeys) enqueue({ kind: 'release' });
      stopKeyboard(false);
      tools?.clearModifiers();
    }
    function closeKeyboard() {
      showKeyboard = false;
      field.value = '';
      viewer.render();
      body.focus({ preventScroll: true });
    }
    function deactivate() {
      if (!viewer.driving) return;
      releaseInput();
      if (showKeyboard) closeKeyboard();
    }
    if (mobile) {
      gestures = createRemoteGestures({
        body, entry, geometry: frameGeometry, point, trackpadPoint, send: enqueue,
        active: () => viewer.driving && !tools?.open,
        feedback: text => tools.feedback(text)
      });
      tools = createRemoteToolbar({ entry, viewer, body, gestures, keyboard, fullKeyboard, field, monitors,
        clipToggle, clipSend, clipReceive, stop: endOutgoing, send: enqueue, setScale, closeKeyboard, release: releaseInput, icon });
      window.addEventListener('blur', deactivate);
      window.addEventListener('orientationchange', deactivate);
    }
    control.addEventListener('click', async () => {
      if (viewer.pause()) return;
      if (!session) {
        if (viewer.issue) await viewer.check?.();
        return viewer.issue ? QP.toast(viewer.issue, 'warning') : requestCurrent(entry.peerId);
      }
      await startDriving();
    });
    async function startDriving() {
      if (!session || viewer.driving || !entry.cardEl.isConnected) return;
      if (session.peerId !== entry.peerId || !session.active || session.incoming) return;
      if (!entry.loadingEl.classList.contains('hidden')) {
        QP.toast('Espera a que se vea la pantalla para empezar a controlarla.', 'warning');
        return;
      }
      const id = session.id;
      if (!entry.cardEl.classList.contains('is-tile-fullscreen')) await openFullscreen();
      if (session?.id !== id || document.hidden || !entry.cardEl.isConnected) return;
      if (!session?.active || session.incoming || session.peerId !== entry.peerId ||
          !entry.cardEl.classList.contains('is-tile-fullscreen')) return;
      driving = viewer;
      viewer.render();
      body.focus({ preventScroll: true });
      // Opening control may have opened the access with code that changing the picture needs.
      if (!viewer.manageable) void viewer.check?.();
    }
    quality.addEventListener('click', () => viewer.configure());
    stopControl.addEventListener('click', endOutgoing);
    keyboard.addEventListener('click', () => {
      if (!viewer.driving) return;
      releaseInput();
      showKeyboard = !showKeyboard;
      field.value = '';
      viewer.render();
      (showKeyboard ? field : body).focus({ preventScroll: true });
    });
    fullKeyboard.addEventListener('click', () => captureKeys ? stopKeyboard() : startKeyboard());
    captureMouse.addEventListener('click', () => mouse.captured ? mouse.stop() : mouse.capture());
    async function startKeyboard() {
      showKeyboard = false;
      captureKeys = true;
      viewer.render();
      body.focus({ preventScroll: true });
      try {
        await navigator.keyboard?.lock?.();
        if (!captureKeys) navigator.keyboard?.unlock?.();
      } catch { /* Forward the keys delivered to the focused viewer. */ }
    }
    monitors.addEventListener('change', () => {
      releaseInput();
      monitor = monitors.value === '' ? null : monitorList?.[Number(monitors.value)] ?? null;
      entry.viewer.reset();
      gestures?.reset();
    });
    clipToggle.addEventListener('click', setClipboard);
    clipSend.addEventListener('click', sendCurrentClipboard);
    clipReceive.addEventListener('click', receiveClipboard);

    // Keep coordinates just inside the selected display at shared pixel edges.
    function monitorAxis(value, start, size) {
      const inset = Math.min(1e-9, size / 2);
      return Math.min(1, Math.max(start + inset, Math.min(start + size - inset, value)));
    }
    function insideMonitor(x, y, display) {
      return { x: monitorAxis(x, display.x, display.width), y: monitorAxis(y, display.y, display.height) };
    }

    function trackpadPoint(x, y, rect) {
      if (monitor) return insideMonitor(x, y, monitor);
      if (!monitorList?.length) return { x: Math.max(0, Math.min(1, x)), y: Math.max(0, Math.min(1, y)) };
      // The black gaps in a desktop with unequal monitors cannot receive input.
      // Measure distances in the rendered image, not the normalized unit square.
      let closest, best = Infinity;
      for (const display of monitorList) {
        const p = insideMonitor(x, y, display);
        const distance = ((p.x - x) * rect.width) ** 2 + ((p.y - y) * rect.height) ** 2;
        if (distance < best) { closest = p; best = distance; }
        if (distance === 0) break;
      }
      return closest;
    }

    function point(event, clamp) {
      const { rect, clip } = frameGeometry();
      if (rect.width <= 0 || rect.height <= 0) return null;
      const left = Math.max(clip.left, rect.left), right = Math.min(clip.right, rect.right);
      const top = Math.max(clip.top, rect.top), bottom = Math.min(clip.bottom, rect.bottom);
      if (!clamp && (event.clientX < left || event.clientX > right || event.clientY < top || event.clientY > bottom)) return null;
      const x = (Math.max(left, Math.min(right, event.clientX)) - rect.left) / rect.width;
      const y = (Math.max(top, Math.min(bottom, event.clientY)) - rect.top) / rect.height;
      if (monitor) return insideMonitor(x, y, monitor);
      return { x: Math.max(0, Math.min(1, x)), y: Math.max(0, Math.min(1, y)) };
    }
    function stopKeyboard(release = true) {
      if (!captureKeys) return;
      captureKeys = false;
      if (release) for (const key of heldKeys) enqueue({ kind: 'keyup', key });
      heldKeys.clear();
      navigator.keyboard?.unlock?.();
      viewer.render();
    }
    body.addEventListener('blur', event => { if (event.relatedTarget !== fullKeyboard && event.relatedTarget !== captureMouse) stopKeyboard(); });

    const mouse = createRemoteMouse({
      body, point, buttonBits, maxStep, send: enqueue,
      active: event => viewer.driving && !tools?.open && !(mobile && event?.pointerType === 'touch'),
      level: () => session?.mouse ?? 0,
      // Whoever captures the mouse wants the keys held down as well.
      captured(on) {
        if (on && !captureKeys && session?.fullKeyboard && session.keyboardAvailable !== false) { ownKeyboard = true; void startKeyboard(); }
        else if (!on && ownKeyboard) { ownKeyboard = false; stopKeyboard(); }
        viewer.render();
      }
    });
    body.addEventListener('keydown', event => {
      if (!viewer.driving || tools?.open || session?.keyboardAvailable === false || event.isComposing) return;
      if (captureKeys) {
        if (isPhysical(event.code)) { heldKeys.add(event.code); enqueue({ kind: 'keydown', key: event.code }); }
        event.preventDefault();
        return;
      }
      if (event.ctrlKey || event.altKey || event.metaKey || ['Tab', 'Escape'].includes(event.key)) return;
      if (keys.has(event.key)) enqueue({ kind: 'key', key: event.key });
      else if ([...event.key].length === 1) enqueue({ kind: 'text', text: event.key });
      else return;
      event.preventDefault();
    });
    body.addEventListener('keyup', event => {
      if (!captureKeys || !heldKeys.delete(event.code)) return;
      event.preventDefault();
      enqueue({ kind: 'keyup', key: event.code });
    });
    const canType = () => viewer.driving && showKeyboard && !field.hidden && session?.keyboardAvailable !== false && document.activeElement === field;
    field.addEventListener('blur', () => {
      field.value = '';
      tools?.clearModifiers();
    });
    function commitText(value) {
      if (!canType()) { field.value = ''; return; }
      if (tools?.shortcut(value)) { field.value = ''; return; }
      let text = '';
      for (const character of value) {
        if (character === '\n') { if (text) enqueue({ kind: 'text', text }); text = ''; enqueue({ kind: 'key', key: 'Enter' }); }
        else if (!/[\x00-\x1f\x7f-\x9f]/.test(character)) {
          if (text.length + character.length > 64) { enqueue({ kind: 'text', text }); text = ''; }
          text += character;
        }
      }
      if (text) enqueue({ kind: 'text', text });
      field.value = '';
    }
    // Some IMEs finish with both compositionend and input. Consume the final
    // editor contents once, after the current event sequence has completed.
    let compositionTimer;
    field.addEventListener('input', event => {
      if (event.isComposing) return;
      clearTimeout(compositionTimer);
      commitText(field.value);
    });
    field.addEventListener('compositionend', () => {
      clearTimeout(compositionTimer);
      compositionTimer = setTimeout(() => { if (field.value) commitText(field.value); }, 0);
    });
    field.addEventListener('blur', () => clearTimeout(compositionTimer));
    field.addEventListener('beforeinput', event => {
      if (!canType() || event.isComposing) return;
      if (event.inputType === 'insertLineBreak' || event.inputType === 'insertParagraph') {
        sendEditorKey('Enter'); event.preventDefault();
      } else if (event.inputType === 'deleteContentBackward') {
        sendEditorKey('Backspace'); event.preventDefault();
      }
    });
    function sendEditorKey(key) {
      if (tools) tools.stroke(key);
      else enqueue({ kind: 'key', key });
    }
    field.addEventListener('keydown', event => {
      if (canType() && event.key === 'Enter' && !event.isComposing) { sendEditorKey('Enter'); event.preventDefault(); }
    });
    viewers.add(viewer);
    viewer.render();
    return viewer;
  }

  document.addEventListener('DOMContentLoaded', () => {
    banner = document.getElementById('remoteInputBanner');
    status = document.getElementById('remoteInputStatus');
    primary = document.getElementById('remoteInputReview');
    stop = document.getElementById('remoteInputStop');
    dialog = document.getElementById('remoteInputConsent');
    permission = document.getElementById('remoteInputPermission');
    detail = document.getElementById('remoteInputDetail');
    clipboardPermission = document.getElementById('remoteInputClipboardPermission');
    clipboardConsent = document.getElementById('remoteInputClipboardConsent');
    clipboardToggle = document.getElementById('remoteInputClipboard');
    clipboardSend = document.getElementById('remoteInputSendClipboard');
    clipboardReceive = document.getElementById('remoteInputReceiveClipboard');
    const accept = document.getElementById('remoteInputAccept');
    primary.addEventListener('click', () => {
      if (!session?.incoming || session.active) return;
      dialog.dataset.requestId = session.id;
      detail.textContent = `${session.peerName} podrá usar el ratón y escribir en la pantalla compartida.`;
      permission.checked = false;
      clipboardPermission.checked = false;
      clipboardConsent.hidden = !session.fullKeyboard;
      accept.disabled = true;
      dialog.showModal();
    });
    permission.addEventListener('change', () => { accept.disabled = !permission.checked; });
    accept.addEventListener('click', () => {
      const approval = { id: dialog.dataset.requestId, confirmed: permission.checked };
      if (clipboardPermission.checked) approval.clipboard = true;
      void act('accept', approval);
    });
    document.getElementById('remoteInputClose').addEventListener('click', () => dialog.close());
    stop.addEventListener('click', () => {
      if (!session) return;
      if (!session.incoming) endOutgoing();
      else void act(session.active ? 'stop' : 'decline', { id: session.id });
    });
    QP.on('remote_input_state', update);
    QP.on('remote_input_cursor', item => {
      if (!session?.active || session.incoming || item.id !== session.id) return;
      for (const viewer of viewers) if (viewer.approved) viewer.pointerAt({ x: item.x, y: item.y });
    });
    QP.on('remote_input_clipboard', item => {
      if (!clipboardActive() || item.id !== session.id) return;
      pendingClipboard = lastClipboard = item.text;
      renderClipboard();
      void receiveClipboard();
    });
    clipboardToggle.addEventListener('click', setClipboard);
    clipboardSend.addEventListener('click', sendCurrentClipboard);
    clipboardReceive.addEventListener('click', receiveClipboard);
    document.addEventListener('paste', event => {
      if (!clipboardActive() || nativeClipboard || !(event.target?.closest('.screen-tile-body,.screen-input-field') || event.target === document.body)) return;
      const text = event.clipboardData?.getData('text/plain');
      if (text) void sendClipboard(text);
    });
    const refresh = () => QP.api(endpoint).then(update).catch(() => {});
    QP.on('ws_status', data => { if (data.connected) void refresh(); });
    QP.on('view_changed', data => { if (data?.page !== 'voice') endOutgoing(); });
    document.addEventListener('visibilitychange', () => { if (document.hidden) endOutgoing(); });
    document.addEventListener('fullscreenchange', () => {
      banner.hidden = !session || !session.incoming && (!!document.fullscreenElement || !!document.querySelector('.has-remote-permission'));
    });
    void refresh();
    setInterval(() => {
      if (session?.active && !session.incoming)
        void post('renew', { id: session.id }).catch(() => endOutgoing());
    }, 8000);
    setInterval(() => {
      if (watchClipboard && navigator.clipboard && document.hasFocus() && !document.hidden) void readClipboard(true);
    }, 1500);
  });

  // A second press while the first is on its way must not look like a dead button.
  const stillWaiting = () => QP.toast('Sigo esperando a que el otro equipo responda a la primera solicitud.', 'info');

  async function requestCurrent(peerId, scale = null) {
    if (capturePending) return stillWaiting();
    if (busy) return;
    if (!await QP.adminGuard.ensure(peerId, 'input')) return;
    if (QP.returnToLive && !await QP.returnToLive(peerId)) return QP.toast('Vuelve al directo antes de solicitar control.', 'error');
    if (busy || capturePending || document.hidden) return;
    busy = true;
    try {
      // Reconfiguring the encoder invalidates the old input lease. Ask for
      // permission again on the current stream, without starting a new capture.
      if (session) update(await QP.api(endpoint));
      if (session) return QP.toast('Ya hay una solicitud o sesión de control remoto.', 'warning');
      requested(await post('request', { peerId }), scale);
    } catch (error) { QP.toast(error.message, 'error'); }
    finally { busy = false; }
  }

  async function requestWithCapture(peerId) {
    if (QP.returnToLive && !await QP.returnToLive(peerId)) return QP.toast('Vuelve al directo antes de solicitar control.', 'error');
    if (capturePending) return stillWaiting();
    if (busy) return;
    if (session) {
      QP.toast('Ya hay una solicitud o sesión de control remoto.', 'warning');
      return;
    }
    if (!await QP.adminGuard.ensure(peerId, 'screen.view', 'input') || capturePending) return;
    QP.toast('Solicitando control remoto. El contacto puede tener que autorizar la captura en su dispositivo.');
    capturePending = true;
    try { requested(await post('request-with-capture', { peerId })); }
    catch (error) { QP.toast(error.message, 'error'); }
    finally { capturePending = false; }
  }

  return { attach, requestCurrent, requestWithCapture, controls, scaleForSwitch, get isHosting() { return !!session?.incoming; } };
})();

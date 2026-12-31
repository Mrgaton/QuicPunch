globalThis.createRemoteToolbar = function ({ entry, viewer, body, gestures, keyboard, fullKeyboard, field,
    monitors, clipToggle, clipSend, clipReceive, stop, send, setScale, closeKeyboard, release, icon }) {
  const card = entry.cardEl;
  const layer = QP.el('div', 'remote-tools');
  layer.hidden = true;
  const bar = QP.el('div', 'remote-bar');
  bar.setAttribute('role', 'group');
  bar.setAttribute('aria-label', 'Control remoto');
  const caption = QP.el('div', 'remote-caption');
  const shade = QP.el('div', 'remote-shade');
  const panel = QP.el('details', 'remote-panel');
  const summary = QP.el('summary', '', 'Puntero y teclado');
  summary.prepend(icon('pointer'));
  summary.append(icon('chevron'));
  panel.append(summary);
  let menu, scaleSignature = '';
  const scale = document.createElement('select');
  const scaleRow = QP.el('label', 'remote-scale', 'Tamaño del texto y las ventanas');
  scaleRow.hidden = true;
  scaleRow.append(scale);
  scale.addEventListener('change', () => setScale(Number(scale.value)));
  const row = QP.el('div', 'remote-keys');
  row.hidden = shade.hidden = panel.hidden = true;
  shade.append(panel);
  layer.append(caption, shade, row, bar, field);
  card.append(layer);
  const modifiers = new Set(), positions = new Map(), seen = new Set();
  let idle, hintTimer, hint = '', drag, dragged = false, expanded = true, pinned = false;
  const schedule = QuicNetNativeVideo.schedule;
  const orientation = () => innerWidth > innerHeight ? 'wide' : 'tall';
  function button(label, action, glyph) {
    const b = QP.el('button', '');
    b.type = 'button';
    labelButton(b, label, glyph);
    b.addEventListener('click', action);
    return b;
  }
  function labelButton(b, label, glyph) {
    b.title = label;
    b.setAttribute('aria-label', label);
    b.replaceChildren(glyph ? icon(glyph) : label);
  }
  function feedback(text) {
    hint = text;
    clearTimeout(hintTimer);
    hintTimer = setTimeout(() => { hint = ''; stats(); }, 2300);
    stats();
  }
  function stats() {
    caption.hidden = !shade.hidden || !expanded && !hint;
    const text = hint || entry.codecBadge.textContent;
    if (caption.textContent !== text) caption.textContent = text;
    schedule();
  }
  function arm() {
    clearTimeout(idle);
    if (!expanded || pinned || !shade.hidden || layer.hidden) return;
    idle = setTimeout(() => {
      if (drag || display === document.activeElement || bar.querySelector(':focus-visible') || bar.matches(':focus-within') && matchMedia('(hover:hover)').matches) return;
      expand(false);
    }, 4000);
  }
  function expand(value) {
    expanded = value;
    bar.classList.toggle('folded', !expanded);
    handle.setAttribute('aria-expanded', String(expanded));
    labelButton(handle, expanded ? 'Plegar controles' : 'Mostrar controles', expanded ? 'chevron' : gestures.trackpad ? 'pointer' : 'touch');
    if (!expanded) hint = '';
    stats();
    arm();
  }
  function position() {
    const pos = positions.get(orientation()) || {};
    layer.classList.toggle('at-left', !!pos.left);
    layer.classList.toggle('at-bottom', !!pos.bottom && field.hidden && shade.hidden);
    schedule();
  }
  function onMenuToggle() {
    if (!menu.open && !shade.hidden) settings(false);
  }
  function bindMenu(next) {
    if (menu === next) return;
    menu?.removeEventListener('toggle', onMenuToggle);
    menu = next;
    menu.addEventListener('toggle', onMenuToggle);
    menu.querySelector('.video-info').after(scaleRow, panel);
  }
  function settings(open) {
    if (open) {
      release();
      closeKeyboard();
    }
    shade.hidden = !open;
    if (menu) menu.open = open;
    else panel.open = open;
    gear.setAttribute('aria-expanded', String(open));
    body.inert = open;
    if (open) {
      const container = menu?.querySelector('.voice-person-popover') ?? panel;
      container.scrollTop = 0;
      panel.querySelector('summary').focus({ preventScroll: true });
    }
    position();
    expand(true);
    if (!open && !card.querySelector('.modal-backdrop:not(.hidden)') && field.hidden) body.focus({ preventScroll: true });
  }
  const handle = button('Plegar controles', e => {
    if (dragged && e.detail) return;
    if (!shade.hidden) settings(false);
    else expand(!expanded);
  }, 'chevron');
  handle.className = 'remote-handle';
  handle.addEventListener('pointerdown', e => {
    dragged = false;
    drag = { x: e.clientX, y: e.clientY };
    handle.setPointerCapture(e.pointerId);
  });
  handle.addEventListener('pointermove', e => {
    if (!drag || Math.hypot(e.clientX - drag.x, e.clientY - drag.y) < 10) return;
    dragged = true;
    positions.set(orientation(), { left: e.clientX < innerWidth / 2, bottom: e.clientY > innerHeight / 2 });
    position();
  });
  handle.addEventListener('lostpointercapture', () => { drag = null; arm(); });
  const mode = button('Usar trackpad', () => {
    release();
    gestures.toggle();
    updateMode();
    showHint();
  });
  function updateMode() {
    labelButton(mode, gestures.trackpad ? 'Usar toque directo' : 'Usar trackpad', gestures.trackpad ? 'pointer' : 'touch');
    mode.setAttribute('aria-pressed', String(gestures.trackpad));
  }
  function showHint() {
    const pad = gestures.trackpad;
    if (seen.has(pad)) return;
    seen.add(pad);
    feedback(pad ? 'Trackpad · Toca para clic, con dos dedos para clic derecho' : 'Directo · Mantén para clic derecho, pellizca para ampliar');
  }
  const quality = button('Pantalla, resolución y códec', () => { release(); closeKeyboard(); viewer.configure(); }, 'settings');
  const switcher = QP.el('div', 'remote-display');
  const display = document.createElement('select');
  display.setAttribute('aria-label', 'Cambiar de pantalla');
  switcher.append(icon('displays'), display);
  let shownScreens, switching = false, installing = 0;
  const isVirtual = id => !!id?.startsWith('virtual:');
  function renderDisplays() {
    const screens = viewer.screens;
    // A shared desktop can also be cropped here without asking to change the sender's capture.
    const local = !screens && !monitors.hidden;
    if (local && monitors.parentNode !== switcher) switcher.append(monitors);
    if (!local && monitors.parentNode !== crop) crop.append(monitors);
    crop.hidden = local || monitors.hidden;
    display.hidden = local;
    switcher.hidden = !local && (!viewer.manageable || !screens);
    switcher.title = local ? 'Recortar a una pantalla' : 'Cambiar de pantalla';
    monitors.setAttribute('aria-label', 'Recortar a una pantalla');
    if (!screens || screens === shownScreens) return;
    shownScreens = screens;
    display.replaceChildren(...screens.displays.map(item => new Option(
      item.Width && item.Height && !isVirtual(item.Id) ? `${item.Name} · ${item.Width}×${item.Height}` : item.Name, item.Id)));
    display.value = screens.current;
  }
  // The question is on the shared screen, so it can be answered from here like anything else there.
  async function install() {
    const attempt = ++installing;
    display.value = viewer.screens.current;
    try { await viewer.installScreen(); }
    catch (error) { QP.toast(error.message, 'error'); return; }
    QP.toast('Acepta la instalación en la ventana que se ha abierto en el equipo.');
    // The question closes by itself after three minutes, and Windows takes its time to install.
    for (const limit = Date.now() + 300_000; Date.now() < limit;) {
      await new Promise(done => setTimeout(done, 2000));
      if (attempt !== installing || !card.isConnected) return;
      await viewer.check?.();
      const state = viewer.screens?.virtual;
      if (state === 'missing') { QP.toast('No se ha instalado la pantalla adaptada en ese equipo.', 'warning'); return; }
      if (state !== 'ready') continue;
      if (viewer.driving) await show(viewer.deviceScreen());
      else QP.toast('Ya puedes elegir la pantalla adaptada a este dispositivo.', 'success');
      return;
    }
  }
  display.addEventListener('change', () => {
    if (isVirtual(display.value) && viewer.screens?.virtual !== 'ready') void install();
    else void show(isVirtual(display.value) ? viewer.deviceScreen() : display.value);
  });
  async function show(id) {
    if (switching || !viewer.driving || id === viewer.screens?.current) return;
    switching = display.disabled = true;
    release();
    closeKeyboard();
    feedback('Cambiando de pantalla…');
    try { await viewer.configure(id); }
    catch (error) { QP.toast(error.message, 'error'); }
    finally {
      switching = display.disabled = false;
      if (viewer.driving) {
        display.value = viewer.screens?.current || '';
        void viewer.check?.();
        arm();
      }
    }
  }
  // Turning the phone turns the adapted screen too, once the page has taken its new size.
  let turned = 0;
  function onTurn() {
    clearTimeout(turned);
    if (!viewer.driving || !isVirtual(viewer.screens?.current)) return;
    turned = setTimeout(() => {
      const [width, height] = viewer.screens?.current.split(':')[1]?.split('x').map(Number) ?? [];
      if (viewer.driving && isVirtual(viewer.screens?.current) && width > height !== screen.width > screen.height) {
        closeKeyboard();
        void show(viewer.deviceScreen());
      }
    }, 700);
  }
  screen.orientation?.addEventListener('change', onTurn);
  const gear = button('Opciones de la pantalla', () => settings(shade.hidden), 'more');
  gear.className = 'remote-menu-toggle';
  const special = button('Teclas', () => {
    row.hidden = !row.hidden;
    row.scrollLeft = 0;
    special.setAttribute('aria-expanded', String(!row.hidden));
    schedule();
  });
  labelButton(keyboard, 'Teclado', 'keyboard');
  const halt = button('Detener control', stop, 'stop');
  halt.className = 'remote-halt';
  bar.append(handle, switcher, keyboard, special, mode, quality, gear, halt);
  bar.addEventListener('click', arm);
  bar.addEventListener('focusout', arm);
  shade.addEventListener('click', e => { if (e.target === shade) settings(false); });
  const speed = document.createElement('input');
  speed.type = 'range'; speed.min = '0.25'; speed.max = '2'; speed.step = '0.05'; speed.value = String(gestures.sensitivity);
  speed.addEventListener('input', () => gestures.setSensitivity(speed.valueAsNumber));
  const speedLabel = QP.el('label', '', 'Velocidad del puntero');
  speedLabel.append(speed);
  const pin = button('Fijar barra', () => {
    pinned = !pinned;
    pin.setAttribute('aria-pressed', String(pinned));
  });
  const opaque = button('Fondo sólido', () => opaque.setAttribute('aria-pressed', String(layer.classList.toggle('solid'))));
  pin.setAttribute('aria-pressed', 'false');
  opaque.setAttribute('aria-pressed', 'false');
  const help = QP.el('details', '');
  help.append(QP.el('summary', '', 'Gestos y atajos'), QP.el('p', '',
    'Con trackpad, desliza despacio para apuntar con precisión y rápido para cruzar la pantalla; toca con dos dedos para clic derecho, o toca dos veces y desliza en el segundo toque para arrastrar. En directo, mantén un dedo para clic derecho y desliza para arrastrar. Desliza dos dedos arriba o abajo para usar la rueda. Pellizca para ampliar y, sin levantar los dedos, mueve la imagen. Arrastra la flecha para mover la barra.'));
  const scroll = QP.el('div', 'remote-volume');
  scroll.append(button('Rueda ↑', () => gestures.scroll(-120)), button('Rueda ↓', () => gestures.scroll(120)));
  const crop = QP.el('label', 'remote-crop', 'Recorte local del vídeo');
  crop.append(monitors);
  const watch = button('Solo ver', () => viewer.pause());
  watch.prepend(icon('eye'));
  const back = button('Volver a la llamada', () => card.querySelector('.screen-fullscreen-btn').click());
  back.prepend(icon('phone'));
  fullKeyboard.prepend(icon('keyboard'));
  panel.append(watch, back,
    crop,
    speedLabel, scroll, fullKeyboard, clipToggle, clipSend, clipReceive, pin, opaque, help);
  fullKeyboard.addEventListener('click', () => settings(false));

  function clearModifiers() {
    modifiers.clear();
    row.querySelectorAll('[aria-pressed]').forEach(b => b.setAttribute('aria-pressed', 'false'));
  }
  function stroke(code, physical) {
    if (field.hidden || !viewer.driving) return;
    if (physical || modifiers.size) {
      const codes = [...modifiers, code];
      for (const key of codes) send({ kind: 'keydown', key });
      for (const key of codes.reverse()) send({ kind: 'keyup', key });
    } else send({ kind: 'key', key: code });
    clearModifiers();
  }
  function buildKeys(extended) {
    clearModifiers();
    row.replaceChildren();
    if (extended) {
      for (const [label, code] of [['Win','MetaLeft'],['Alt','AltLeft'],['Ctrl','ControlLeft'],['Mayús','ShiftLeft']]) {
        const b = button(label, () => {
          if (modifiers.delete(code)) {
            if (code === 'MetaLeft' && !modifiers.size) stroke(code, true);
          } else {
            modifiers.add(code);
            if (code === 'MetaLeft') feedback('Pulsa Win otra vez para abrir Inicio o combínala con otra tecla.');
          }
          b.setAttribute('aria-pressed', String(modifiers.has(code)));
        });
        b.setAttribute('aria-pressed', 'false');
        row.append(b);
      }
    }
    for (const [label, code] of Object.entries({ Tab:'Tab', Esc:'Escape', '←':'ArrowLeft', '↑':'ArrowUp', '↓':'ArrowDown', '→':'ArrowRight',
      Supr:'Delete', Inicio:'Home', Fin:'End', RePág:'PageUp', AvPág:'PageDown' }))
      row.append(button(label, () => stroke(code)));
    if (extended) for (let i = 1; i <= 12; i++) row.append(button('F' + i, () => stroke('F' + i, true)));
  }
  for (const control of [row, special, mode, handle]) control.addEventListener('mousedown', e => e.preventDefault());
  // Changes the desktop of the other computer, unlike the zoom, which enlarges the picture received here.
  function renderScale(scaling, busy) {
    scaleRow.hidden = !viewer.driving || !scaling;
    if (!scaling) return;
    const signature = JSON.stringify([scaling.levels, scaling.percents]);
    if (scaleSignature !== signature) {
      scaleSignature = signature;
      scale.replaceChildren(...['Normal', 'Grande', 'Máximo'].slice(0, scaling.levels).map((name, level) =>
        new Option(scaling.percents ? `${name} · ${scaling.percents[level]} %` : name, String(level))));
    }
    scale.disabled = busy;
    if (!busy) scale.value = String(scaling.level);
  }
  let extendedKeys;
  function render(extended, scaling, scaleBusy) {
    renderScale(scaling, scaleBusy);
    renderDisplays();
    display.disabled = switching || scaleBusy;
    quality.hidden = !viewer.manageable;
    if (layer.hidden === viewer.driving) {
      layer.hidden = !viewer.driving;
      panel.hidden = !viewer.driving;
      if (viewer.driving) {
        updateMode();
        expand(true);
        showHint();
      } else {
        body.inert = false;
        if (menu) menu.open = false;
        panel.open = false;
        clearTimeout(idle);
        clearTimeout(hintTimer);
        hint = '';
        shade.hidden = true;
      }
    }
    if (viewer.driving && extendedKeys !== extended) {
      extendedKeys = extended;
      buildKeys(extended);
    }
    if (field.hidden) {
      card.style.removeProperty('--remote-inset');
      clearModifiers();
      row.hidden = true;
      special.setAttribute('aria-expanded', 'false');
    }
    keyboard.setAttribute('aria-pressed', String(!field.hidden));
    special.hidden = field.hidden;
    position();
    gestures.project();
  }
  const observer = new ResizeObserver(schedule);
  for (const el of [panel, bar, row, caption]) observer.observe(el);
  function resize() {
    if (layer.hidden) return;
    const vv = globalThis.visualViewport;
    const inset = vv ? Math.max(0, innerHeight - vv.height - vv.offsetTop) : 0;
    card.style.setProperty('--remote-inset', inset + 'px');
    position();
    gestures.project();
  }
  globalThis.visualViewport?.addEventListener('resize', resize);
  window.addEventListener('resize', resize);
  return {
    render, feedback, stats, clearModifiers, bindMenu, stroke,
    shortcut(value) {
      if (!modifiers.size || !/^[a-z0-9 ]$/i.test(value)) return false;
      stroke(value === ' ' ? 'Space' : /\d/.test(value) ? 'Digit' + value : 'Key' + value.toUpperCase(), true);
      return true;
    },
    get open() { return !shade.hidden; },
    back() {
      if (!shade.hidden) settings(false);
      else if (!field.hidden) closeKeyboard();
      else return false;
      return true;
    },
    destroy() {
      menu?.removeEventListener('toggle', onMenuToggle);
      installing++;
      clearTimeout(turned);
      screen.orientation?.removeEventListener('change', onTurn);
      panel.remove();
      scaleRow.remove();
      observer.disconnect();
      globalThis.visualViewport?.removeEventListener('resize', resize);
      window.removeEventListener('resize', resize);
      clearTimeout(idle);
      clearTimeout(hintTimer);
    }
  };
};

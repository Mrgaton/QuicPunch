globalThis.createRemoteToolbar = function ({ entry, viewer, body, gestures, keyboard, fullKeyboard, field,
    monitors, clipToggle, clipSend, clipReceive, stop, send, closeKeyboard, release, icon }) {
  const card = entry.cardEl;
  const layer = QP.el('div', 'remote-tools');
  layer.hidden = true;
  const bar = QP.el('div', 'remote-bar');
  bar.setAttribute('role', 'group');
  bar.setAttribute('aria-label', 'Control remoto');
  const caption = QP.el('div', 'remote-caption');
  const shade = QP.el('div', 'remote-shade');
  const panel = QP.el('details', 'remote-panel');
  panel.append(QP.el('summary', '', 'Opciones del puntero y el teclado'));
  let menu;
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
      if (drag || bar.querySelector(':focus-visible') || bar.matches(':focus-within') && matchMedia('(hover:hover)').matches) return;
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
    menu.querySelector('.video-info').after(panel);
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
    feedback(pad ? 'Trackpad · Desliza para mover, toca para hacer clic' : 'Directo · Mantén para clic derecho, pellizca para ampliar');
  }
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
  bar.append(handle, keyboard, special, mode, gear, halt);
  bar.addEventListener('click', arm);
  bar.addEventListener('focusout', arm);
  shade.addEventListener('click', e => { if (e.target === shade) settings(false); });
  const speed = document.createElement('input');
  speed.type = 'range'; speed.min = '0.25'; speed.max = '2'; speed.step = '0.05'; speed.value = '1';
  speed.addEventListener('input', () => gestures.setSensitivity(speed.valueAsNumber));
  const speedLabel = QP.el('label', '', 'Velocidad del puntero');
  speedLabel.append(speed);
  const pin = button('Fijar barra', () => {
    pinned = !pinned;
    pin.setAttribute('aria-pressed', String(pinned));
  });
  const opaque = button('Fondo sólido', () => opaque.setAttribute('aria-pressed', String(layer.classList.toggle('solid'))));
  const help = QP.el('details', '');
  help.append(QP.el('summary', '', 'Gestos y atajos'), QP.el('p', '',
    'Mantén un dedo para clic derecho. Arrastra en directo o toca dos veces y desliza en el segundo toque con trackpad. Desliza dos dedos arriba o abajo para usar la rueda. Pellizca para ampliar y, sin levantar los dedos, mueve la imagen. Arrastra la flecha para mover la barra.'));
  const scroll = QP.el('div', 'remote-volume');
  scroll.append(button('Rueda ↑', () => gestures.scroll(-120)), button('Rueda ↓', () => gestures.scroll(120)));
  const crop = QP.el('label', 'remote-crop', 'Recorte local del vídeo');
  crop.append(monitors);
  panel.append(button('Solo ver', () => viewer.pause()), button('Volver a la llamada', () => card.querySelector('.screen-fullscreen-btn').click()),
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
  let extendedKeys;
  function render(extended) {
    crop.hidden = monitors.hidden;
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
      panel.remove();
      observer.disconnect();
      globalThis.visualViewport?.removeEventListener('resize', resize);
      window.removeEventListener('resize', resize);
      clearTimeout(idle);
      clearTimeout(hintTimer);
    }
  };
};

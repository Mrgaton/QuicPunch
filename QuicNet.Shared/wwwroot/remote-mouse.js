// Mouse of the viewer while it controls another computer: pointer, buttons, wheel and the captured mode.
// `level` is what that computer understands (RemoteMouse): 0 three buttons and whole vertical wheel steps,
// 1 also the side buttons and the horizontal wheel, 2 also steps without a position.
globalThis.createRemoteMouse = function ({ body, point, buttonBits, maxStep, send, active, level, captured }) {
  const controller = new AbortController(), on = (target, type, run, options = {}) =>
    target.addEventListener(type, run, { ...options, signal: controller.signal });
  let pointer = null, held = 0, rest = { x: 0, y: 0 }, raw = null, notches = { x: 0, y: 0 };
  const locked = () => document.pointerLockElement === body;
  // A pointer moves at most once per drawn frame. This other event arrives as soon as the mouse reports it.
  const immediate = 'onpointerrawupdate' in window;

  function forget() {
    const pressed = held !== 0;
    if (pointer != null && body.hasPointerCapture(pointer)) body.releasePointerCapture(pointer);
    pointer = null; held = 0;
    return pressed;
  }

  // The browser only tells `pointerdown` for the first button and `pointerup` for the last one.
  function press(buttons, position) {
    for (let button = 0; button < buttonBits.length; button++) {
      const bit = buttonBits[button];
      if (!((held ^ buttons) & bit) || button > 2 && !level()) continue;
      held ^= bit;
      send({ kind: held & bit ? 'down' : 'up', button, ...position });
    }
  }

  function step(event) {
    rest.x += event.movementX; rest.y += event.movementY;
    const dx = Math.trunc(rest.x), dy = Math.trunc(rest.y);
    if (!dx && !dy) return;
    rest.x -= dx; rest.y -= dy;
    const limit = value => Math.max(-maxStep, Math.min(maxStep, value));
    send({ kind: 'move', relative: true, dx: limit(dx), dy: limit(dy) });
  }

  function move(event) {
    if (!active(event)) return;
    if (locked()) { step(event); return; }
    if (held ? pointer !== event.pointerId : event.pointerType === 'touch') return;
    const position = point(event, held !== 0);
    if (position) send({ kind: 'move', ...position });
  }

  if (immediate) on(body, 'pointerrawupdate', event => { raw = event.pointerId; move(event); });
  on(body, 'pointermove', event => {
    if (raw !== event.pointerId) move(event);
    if (!held || !active(event)) return;
    if (locked()) press(event.buttons, { relative: true });
    else if (pointer === event.pointerId && event.buttons) {
      const position = point(event, true);
      if (position) press(event.buttons, position);
    }
  });
  on(body, 'pointerdown', event => {
    if (!active(event) || held || event.button < 0 || event.button >= buttonBits.length) return;
    const position = locked() ? { relative: true } : point(event, false);
    if (!position) return;
    pointer = event.pointerId;
    body.focus({ preventScroll: true });
    if (!locked()) body.setPointerCapture(pointer);
    press(event.buttons || buttonBits[event.button], position);
  });
  on(body, 'pointerup', event => {
    if (!held || pointer !== event.pointerId) return;
    const position = locked() ? { relative: true } : point(event, true);
    if (position) press(0, position);
    else send({ kind: 'release' });
    forget();
  });
  for (const name of ['lostpointercapture', 'pointercancel']) on(body, name, event => {
    if (pointer === event.pointerId && !locked() && forget()) send({ kind: 'release' });
  });
  on(body, 'contextmenu', event => { if (active()) event.preventDefault(); });
  // The side buttons would leave this page.
  for (const name of ['mousedown', 'mouseup', 'auxclick']) on(body, name, event => {
    if (event.button > 2 && active()) event.preventDefault();
  });

  on(body, 'wheel', event => {
    if (!active() || !event.deltaX && !event.deltaY) return;
    const position = locked() ? { relative: true } : point(event, false);
    if (!position) return;
    event.preventDefault();
    if (!level()) {
      if (!event.deltaY) return;
      const delta = Math.sign(event.deltaY) * Math.max(1, Math.min(4, Math.ceil(Math.abs(event.deltaY) / 120))) * 120;
      send({ kind: 'scroll', delta, ...position });
      return;
    }
    // In parts of 120 per wheel notch, as the systems count them. A touchpad sends many small ones.
    for (const [axis, pixels, units] of [['y', event.deltaY, event.wheelDeltaY], ['x', event.deltaX, event.wheelDeltaX]]) {
      if (!pixels) continue;
      notches[axis] += units ? Math.sign(pixels) * Math.abs(units) : pixels * (event.deltaMode === 1 ? 40 : 1.2);
      const delta = Math.max(-480, Math.min(480, Math.trunc(notches[axis])));
      notches[axis] -= Math.trunc(notches[axis]);
      if (delta) send({ kind: 'scroll', delta, ...(axis === 'x' && { horizontal: true }), ...position });
    }
  }, { passive: false });

  async function capture() {
    if (level() < 2 || !active()) return;
    body.focus({ preventScroll: true });
    try {
      // The other computer applies its own speed, as if the mouse were connected to it.
      try { await body.requestPointerLock({ unadjustedMovement: true }); }
      catch (error) { if (error.name !== 'NotSupportedError') throw error; await body.requestPointerLock(); }
    } catch { QP.toast('El sistema no ha permitido capturar el ratón.', 'warning'); }
  }
  let wasLocked = false;
  on(document, 'pointerlockchange', () => {
    if (locked() === wasLocked) return;
    wasLocked = locked();
    rest = { x: 0, y: 0 };
    if (forget()) send({ kind: 'release' });
    captured(wasLocked);
  });

  return {
    capture,
    get captured() { return locked(); },
    stop() { if (locked()) document.exitPointerLock(); },
    /** Forgets what is pressed. True if there was something, which the other computer still has to release. */
    cancel: forget,
    destroy() { if (locked()) document.exitPointerLock(); controller.abort(); }
  };
};

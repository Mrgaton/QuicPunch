// A touch sequence belongs to the viewer OR the remote desktop, never both.
globalThis.createRemoteGestures = function ({ body, entry, geometry, point, trackpadPoint, send, active, feedback }) {
  const contacts = new Map();
  let phase = 'idle', origin, timer, lastTap, anchor, pairFrame, wheel = 0;
  let trackpad = false, sensitivity = 1, cursor = null;
  const marker = QP.el('span', 'remote-cursor');
  marker.hidden = true;
  marker.setAttribute('aria-hidden', 'true');
  body.append(marker);
  const clamp = (x, min, max) => Math.min(max, Math.max(min, x));
  const distance = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
  const coords = e => ({ x: e.clientX, y: e.clientY });
  const midpoint = (a, b) => ({ x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 });
  const pair = () => {
    const [a, b] = contacts.values();
    return { a, b, center: midpoint(a, b), size: Math.max(1, distance(a, b)) };
  };
  function project(follow = false, notify = true) {
    marker.hidden = !active() || !trackpad;
    if (marker.hidden) return;
    const { rect, clip } = geometry(), box = body.getBoundingClientRect();
    if (!rect.width || !rect.height) return;
    cursor ??= point({ clientX: box.left + box.width / 2, clientY: box.top + box.height / 2 }, true);
    if (!cursor) return;
    cursor = trackpadPoint(cursor.x, cursor.y, rect);
    const x = rect.left + rect.width * cursor.x, y = rect.top + rect.height * cursor.y;
    const left = Math.max(box.left, clip.left), top = Math.max(box.top, clip.top);
    const right = Math.min(box.right, clip.right), bottom = Math.min(box.bottom, clip.bottom);
    const outside = x < left - 1 || x > right + 1 || y < top - 1 || y > bottom + 1;
    marker.classList.toggle('outside', outside);
    marker.style.left = (clamp(x, left, right) - box.left) + 'px';
    marker.style.top = (clamp(y, top, bottom) - box.top) + 'px';
    if (follow && entry.viewer.zoom > 1) {
      const target = { x: clamp(x, box.left + 20, box.right - 20), y: clamp(y, box.top + 20, box.bottom - 20) };
      if (target.x !== x || target.y !== y) entry.viewer.adjust({ x, y }, target, 1);
    }
    if (notify) QuicNetNativeVideo.schedule();
  }
  function target() {
    if (!trackpad) return origin.position;
    if (!marker.classList.contains('outside')) return cursor;
    project(true);
    feedback('Cursor centrado. Vuelve a tocar para hacer clic.');
    return null;
  }
  function click(button) {
    const p = target();
    if (!p) return;
    send({ kind: 'down', button, ...p });
    send({ kind: 'up', button, ...p });
  }
  function cancel(release = true) {
    clearTimeout(timer);
    if (pairFrame != null) cancelAnimationFrame(pairFrame);
    pairFrame = null;
    if (release && phase === 'drag') send({ kind: 'release' });
    phase = 'idle';
    lastTap = null;
    const ids = [...contacts.keys()];
    contacts.clear();
    for (const id of ids) if (body.hasPointerCapture(id)) body.releasePointerCapture(id);
  }
  function begin(e) {
    if (e.pointerType !== 'touch' || !active()) return;
    e.preventDefault();
    if (document.activeElement !== entry.cardEl.querySelector('.screen-input-field')) body.focus({ preventScroll: true });
    const p = coords(e);
    contacts.set(e.pointerId, p);
    body.setPointerCapture(e.pointerId);
    clearTimeout(timer);
    if (contacts.size === 1) {
      const position = point(e, false);
      const time = performance.now();
      origin = { ...p, position, time, second: lastTap && time - lastTap.time < 320 && distance(lastTap, p) < 24 };
      lastTap = null;
      phase = position || trackpad ? 'pending' : 'margin';
      timer = setTimeout(() => {
        if (phase !== 'pending' || !active()) return;
        phase = 'done';
        click(2);
      }, 500);
      return;
    }
    if (phase === 'drag') send({ kind: 'release' });
    if (contacts.size !== 2 || !['pending', 'margin', 'moving'].includes(phase)) {
      phase = 'done';
      return;
    }
    phase = 'pair';
    anchor = pair();
    origin.wheelPoint = point({ clientX: anchor.center.x, clientY: anchor.center.y }, false);
    wheel = 0;
  }
  function movePair() {
    pairFrame = null;
    if (!active() || contacts.size !== 2 || phase === 'done') return;
    const next = pair();
    const dy = next.center.y - anchor.center.y;
    const spread = Math.abs(next.size - anchor.size);
    if (phase === 'pair') {
      const dx = next.center.x - anchor.center.x;
      const travel = Math.hypot(dx, dy);
      const vertical = Math.sign(dy);
      const together = (next.a.y - anchor.a.y) * vertical >= 3 && (next.b.y - anchor.b.y) * vertical >= 3;
      if (spread >= 8 && spread > travel * (together ? 1.5 : 1)) phase = 'pinch';
      else if (together && Math.abs(dy) >= 6 && Math.abs(dy) >= Math.abs(dx)) phase = 'wheel';
      else if (Math.abs(dx) >= 8 && entry.viewer.zoom > 1) phase = 'pan';
      else return;
    }
    if (phase === 'wheel') {
      wheel -= dy;
      const steps = clamp(Math.trunc(wheel / 20), -4, 4);
      const pos = trackpad ? cursor : origin.wheelPoint;
      if (steps && pos) send({ kind: 'scroll', delta: steps * 120, ...pos });
      wheel -= steps * 20;
    } else {
      // After a pinch the same fingers can pan without turning into wheel input.
      if (phase === 'pan' && spread >= 8) phase = 'pinch';
      const scale = phase === 'pinch' && spread >= 2 ? next.size / anchor.size : 1;
      entry.viewer.adjust(anchor.center, next.center, scale);
      if (scale === 1) next.size = anchor.size;
    }
    anchor = next;
  }
  function move(e) {
    const previous = contacts.get(e.pointerId);
    if (!previous || !active() || phase === 'done') return;
    const current = coords(e);
    contacts.set(e.pointerId, current);
    if (contacts.size === 2) {
      // Pointer events arrive separately. Compare both contacts from the same frame.
      pairFrame ??= requestAnimationFrame(movePair);
      return;
    }
    if (phase === 'margin') return;
    let from = previous;
    if (phase === 'pending') {
      if (distance(origin, current) < 8) return;
      clearTimeout(timer);
      const wait = 90 - (performance.now() - origin.time);
      if (wait > 0 && e.type !== 'pointerup') {
        timer = setTimeout(() => move(e), Math.ceil(wait));
        return;
      }
      from = origin;
      if (trackpad && !origin.second) phase = 'moving';
      else {
        const pos = target();
        if (!pos) { phase = 'done'; return; }
        phase = 'drag';
        send({ kind: 'down', button: 0, ...pos });
      }
    }
    if (trackpad) {
      const { rect } = geometry();
      if (!cursor || !rect.width || !rect.height) return;
      cursor = {
        x: cursor.x + sensitivity * (current.x - from.x) / rect.width,
        y: cursor.y + sensitivity * (current.y - from.y) / rect.height
      };
      project(true);
    } else cursor = point(e, true);
    if (cursor) send({ kind: 'move', ...cursor });
  }
  function finish(e) {
    if (!contacts.has(e.pointerId)) return;
    clearTimeout(timer);
    if (pairFrame != null) {
      cancelAnimationFrame(pairFrame);
      pairFrame = null;
      if (e.type === 'pointerup') movePair();
    }
    if (e.type !== 'pointerup' || !active()) {
      if (phase === 'drag') send({ kind: 'release' });
    } else {
      if (phase === 'pending' && distance(origin, coords(e)) >= 8) move(e);
      if (phase === 'pending') {
        click(0);
        lastTap = { ...origin, time: performance.now() };
      } else if (phase === 'drag') {
        const pos = trackpad ? cursor : point(e, true);
        send(pos ? { kind: 'up', button: 0, ...pos } : { kind: 'release' });
      }
    }
    contacts.delete(e.pointerId);
    phase = contacts.size ? 'done' : 'idle';
  }
  body.addEventListener('pointerdown', begin);
  body.addEventListener('pointermove', move);
  for (const name of ['pointerup', 'pointercancel', 'lostpointercapture']) body.addEventListener(name, finish);
  return {
    cancel, project,
    get trackpad() { return trackpad; },
    toggle() { cancel(); trackpad = !trackpad; project(); },
    reset() { cancel(); cursor = null; project(); },
    setSensitivity(value) { sensitivity = value; },
    scroll(delta) {
      const box = body.getBoundingClientRect();
      const p = trackpad ? target() : point({clientX: box.left + box.width / 2, clientY: box.top + box.height / 2}, true);
      if (p) send({ kind: 'scroll', delta, ...p });
    }
  };
};

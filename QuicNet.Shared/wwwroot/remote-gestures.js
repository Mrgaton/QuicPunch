// A touch sequence belongs to the viewer OR the remote desktop, never both.
globalThis.createRemoteGestures = function ({ body, entry, geometry, point, send, active, feedback }) {
  const contacts = new Map();
  let phase = 'idle', origin, timer, lastTap, anchor, wheel = 0;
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
    return { center: midpoint(a, b), size: Math.max(1, distance(a, b)) };
  };
  function project(follow = false, notify = true) {
    marker.hidden = !active() || !trackpad;
    if (marker.hidden) return;
    const { rect, clip } = geometry(), box = body.getBoundingClientRect();
    if (!rect.width || !rect.height) return;
    cursor ??= point({ clientX: box.left + box.width / 2, clientY: box.top + box.height / 2 }, true);
    if (!cursor) return;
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
    timer = setTimeout(() => {
      if (phase !== 'pair' || !active()) return;
      phase = 'wheel';
      feedback('Rueda');
    }, 350);
  }
  function move(e) {
    const previous = contacts.get(e.pointerId);
    if (!previous || !active() || phase === 'done') return;
    const current = coords(e);
    contacts.set(e.pointerId, current);
    if (contacts.size === 2) {
      const next = pair();
      if (phase === 'pair') {
        if (distance(next.center, anchor.center) < 5 && Math.abs(next.size - anchor.size) < 6) return;
        clearTimeout(timer);
        phase = 'navigate';
      }
      if (phase === 'wheel') {
        wheel += next.center.y - anchor.center.y;
        const steps = clamp(Math.trunc(wheel / 20), -4, 4);
        const pos = trackpad ? cursor : origin.wheelPoint;
        if (steps && pos) send({ kind: 'scroll', delta: steps * 120, ...pos });
        wheel -= steps * 20;
      } else entry.viewer.adjust(anchor.center, next.center, next.size / anchor.size);
      anchor = next;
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
      const m = entry.remoteInput.monitor || { x: 0, y: 0, width: 1, height: 1 };
      cursor = {
        x: clamp(cursor.x + sensitivity * (current.x - from.x) / rect.width, m.x, m.x + m.width),
        y: clamp(cursor.y + sensitivity * (current.y - from.y) / rect.height, m.y, m.y + m.height)
      };
      project(true);
    } else cursor = point(e, true);
    if (cursor) send({ kind: 'move', ...cursor });
  }
  function finish(e) {
    if (!contacts.has(e.pointerId)) return;
    clearTimeout(timer);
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

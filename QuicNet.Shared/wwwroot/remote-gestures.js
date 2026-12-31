// A touch sequence belongs to the viewer OR the remote desktop, never both.
globalThis.createRemoteGestures = function ({ body, entry, geometry, point, trackpadPoint, send, active, feedback }) {
  const settingsKey = 'qp_remote_pointer', svg = 'http://www.w3.org/2000/svg';
  // A finger wobbles more when it lands than once it rests, so a slow, precise slide needs less travel to count as one.
  const slop = 8, restingSlop = 3, settleTime = 120, tapTime = 400;
  const contacts = new Map();
  let phase = 'idle', origin, timer, lastTap, anchor, pairFrame, wheel = 0, quickPair = false;
  let trackpad = false, sensitivity = 1, cursor = null, last = null, speed = 0;
  // Where the other computer says its pointer is. It wins over our own guess once our last event has had time to arrive.
  let reported = null, reportTimer = 0, lastSent = -Infinity;
  try {
    const saved = JSON.parse(localStorage.getItem(settingsKey)) || {};
    trackpad = saved.trackpad === true;
    if (saved.sensitivity >= 0.25 && saved.sensitivity <= 2) sensitivity = saved.sensitivity;
  } catch { }
  function remember() {
    try { localStorage.setItem(settingsKey, JSON.stringify({ trackpad, sensitivity })); } catch { }
  }
  const marker = QP.el('span', 'remote-cursor');
  marker.hidden = true;
  marker.setAttribute('aria-hidden', 'true');
  // Same arrow and hotspot (the tip) as the pointer inside the video, which it covers when both agree.
  const arrow = document.createElementNS(svg, 'svg'), outline = document.createElementNS(svg, 'path');
  arrow.setAttribute('viewBox', '0 0 16 24');
  outline.setAttribute('d', 'M.7.7v18.6l4.4-4.1 2.9 6.8 3.3-1.4-2.9-6.7h6z');
  arrow.append(outline);
  marker.append(arrow);
  body.append(marker);
  const clamp = (x, min, max) => Math.min(max, Math.max(min, x));
  const distance = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
  const coords = e => ({ x: e.clientX, y: e.clientY });
  const midpoint = (a, b) => ({ x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 });
  const pair = () => {
    const [a, b] = contacts.values();
    return { a, b, center: midpoint(a, b), size: Math.max(1, distance(a, b)) };
  };
  function emit(input) {
    lastSent = performance.now();
    send(input);
  }
  // The part of the picture on screen, in client pixels.
  function visibleArea(clip, box) {
    return { left: Math.max(box.left, clip.left), top: Math.max(box.top, clip.top),
      right: Math.min(box.right, clip.right), bottom: Math.min(box.bottom, clip.bottom) };
  }
  function project(follow = false, notify = true) {
    marker.hidden = !active() || !trackpad;
    if (marker.hidden) return;
    const { rect, clip } = geometry(), box = body.getBoundingClientRect();
    if (!rect.width || !rect.height) return;
    cursor ??= reported ?? point({ clientX: box.left + box.width / 2, clientY: box.top + box.height / 2 }, true);
    if (!cursor) return;
    cursor = trackpadPoint(cursor.x, cursor.y, rect);
    const x = rect.left + rect.width * cursor.x, y = rect.top + rect.height * cursor.y;
    const area = visibleArea(clip, box);
    const outside = x < area.left - 1 || x > area.right + 1 || y < area.top - 1 || y > area.bottom + 1;
    marker.classList.toggle('outside', outside);
    // Outside the view it only points to the side, so it has to fit whole.
    marker.style.left = (clamp(x, area.left, area.right - (outside ? 16 : 0)) - box.left) + 'px';
    marker.style.top = (clamp(y, area.top, area.bottom - (outside ? 24 : 0)) - box.top) + 'px';
    if (follow && entry.viewer.zoom > 1) {
      const target = { x: clamp(x, box.left + 20, box.right - 20), y: clamp(y, box.top + 20, box.bottom - 20) };
      if (target.x !== x || target.y !== y) entry.viewer.adjust({ x, y }, target, 1);
    }
    if (notify) QuicNetNativeVideo.schedule();
  }
  // After moving the picture the pointer comes along, instead of staying somewhere that cannot be seen.
  function keepInView() {
    if (!trackpad) return;
    project();
    if (!cursor || !marker.classList.contains('outside')) return;
    const { rect, clip } = geometry(), area = visibleArea(clip, body.getBoundingClientRect());
    const x = clamp(rect.left + rect.width * cursor.x, area.left + 20, area.right - 20);
    const y = clamp(rect.top + rect.height * cursor.y, area.top + 20, area.bottom - 20);
    cursor = trackpadPoint((x - rect.left) / rect.width, (y - rect.top) / rect.height, rect);
    project();
    emit({ kind: 'move', ...cursor });
  }
  function adopt() {
    clearTimeout(reportTimer);
    if (!reported || contacts.size) return;
    const wait = 300 - (performance.now() - lastSent);
    if (wait > 0) { reportTimer = setTimeout(adopt, wait); return; }
    cursor = reported;
    reported = null;
    project();
  }
  function target() {
    if (!trackpad) return cursor = origin.position;
    if (!marker.classList.contains('outside')) return cursor;
    project(true);
    feedback('Cursor centrado. Vuelve a tocar para hacer clic.');
    return null;
  }
  function click(button) {
    const p = target();
    if (!p) return;
    emit({ kind: 'down', button, ...p });
    emit({ kind: 'up', button, ...p });
  }
  function cancel(release = true) {
    clearTimeout(timer);
    if (pairFrame != null) cancelAnimationFrame(pairFrame);
    pairFrame = null;
    if (release && phase === 'drag') emit({ kind: 'release' });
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
      const position = point(e, false), time = e.timeStamp;
      const second = lastTap && time - lastTap.time < (trackpad ? 250 : 320) && distance(lastTap, p) < 24;
      origin = { ...p, position, time, second };
      last = { ...p, time };
      speed = 0;
      lastTap = null;
      phase = position || trackpad ? 'pending' : 'margin';
      // A finger resting on a trackpad does nothing. There the right button is a tap with two fingers.
      if (!trackpad) timer = setTimeout(() => {
        if (phase !== 'pending' || !active()) return;
        phase = 'done';
        click(2);
      }, 500);
      return;
    }
    if (phase === 'drag') emit({ kind: 'release' });
    if (contacts.size !== 2 || !['pending', 'margin', 'moving', 'resting'].includes(phase)) {
      phase = 'done';
      return;
    }
    quickPair = trackpad && phase === 'pending';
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
      if (steps && pos) emit({ kind: 'scroll', delta: steps * 120, ...pos });
      wheel -= steps * 20;
    } else {
      // After a pinch the same fingers can pan without turning into wheel input.
      if (phase === 'pan' && spread >= 8) phase = 'pinch';
      const scale = phase === 'pinch' && spread >= 2 ? next.size / anchor.size : 1;
      entry.viewer.adjust(anchor.center, next.center, scale);
      if (scale === 1) next.size = anchor.size;
      project();
    }
    anchor = next;
  }
  // Slow slides place the pointer precisely; fast ones cross several monitors without lifting the finger.
  function gain(current, time) {
    const now = distance(last, current) / Math.max(4, time - last.time);
    speed = speed ? (speed + now) / 2 : now;
    return sensitivity * clamp(0.45 + speed, 0.45, 1.9);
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
    if (phase === 'pending' || phase === 'resting') {
      const travel = distance(origin, current);
      const needed = phase === 'pending' && trackpad && e.timeStamp - origin.time > settleTime ? restingSlop : slop;
      if (travel < needed) return;
      clearTimeout(timer);
      if (!trackpad) {
        // Leaves a second finger time to land before the remote button goes down.
        const wait = 90 - (e.timeStamp - origin.time);
        if (wait > 0 && e.type !== 'pointerup') {
          clearTimeout(timer);
          timer = setTimeout(() => { if (phase === 'pending') drag(origin, contacts.get(e.pointerId)); }, Math.ceil(wait));
          return;
        }
        return drag(origin, current);
      }
      // The travel that told a slide from a tap is not applied: the pointer starts from where it was.
      from = { x: origin.x + (current.x - origin.x) * needed / travel, y: origin.y + (current.y - origin.y) * needed / travel };
      if (phase === 'pending' && origin.second) {
        const pos = target();
        if (!pos) { phase = 'done'; return; }
        phase = 'drag';
        emit({ kind: 'down', button: 0, ...pos });
      } else phase = 'moving';
    }
    if (trackpad) {
      const { rect } = geometry();
      if (!cursor || !rect.width || !rect.height) return;
      const factor = gain(current, e.timeStamp);
      last = { ...current, time: e.timeStamp };
      cursor = {
        x: cursor.x + factor * (current.x - from.x) / rect.width,
        y: cursor.y + factor * (current.y - from.y) / rect.height
      };
      project(true);
    } else cursor = point(e, true);
    if (cursor) emit({ kind: 'move', ...cursor });
  }
  // Direct touch: the button goes down where the finger landed and follows it.
  function drag(start, current) {
    const pos = target();
    if (!pos || !current || !active()) { phase = 'done'; return; }
    phase = 'drag';
    emit({ kind: 'down', button: 0, ...pos });
    cursor = point({ clientX: current.x, clientY: current.y }, true);
    if (cursor) emit({ kind: 'move', ...cursor });
  }
  function finish(e) {
    if (!contacts.has(e.pointerId)) return;
    clearTimeout(timer);
    if (pairFrame != null) {
      cancelAnimationFrame(pairFrame);
      pairFrame = null;
      if (e.type === 'pointerup') movePair();
    }
    const lifted = e.type === 'pointerup' && active();
    if (!lifted) {
      if (phase === 'drag') emit({ kind: 'release' });
    } else {
      if (phase === 'pending' && contacts.size === 1) move(e);
      const quick = e.timeStamp - origin.time < tapTime;
      if (phase === 'pending' && (quick || !trackpad)) {
        click(0);
        lastTap = { ...origin, time: e.timeStamp };
      } else if (phase === 'pair' && quickPair && quick) click(2);
      else if (phase === 'pinch' || phase === 'pan') keepInView();
      else if (phase === 'drag') {
        const pos = trackpad ? cursor : point(e, true);
        emit(pos ? { kind: 'up', button: 0, ...pos } : { kind: 'release' });
      }
    }
    contacts.delete(e.pointerId);
    // On a trackpad the finger that stays down can go on moving the pointer.
    const [rest] = contacts.values();
    if (rest && contacts.size === 1 && trackpad && lifted && phase !== 'drag') {
      phase = 'resting';
      origin = { ...rest, position: null, time: e.timeStamp, second: false };
      last = { ...rest, time: e.timeStamp };
      speed = 0;
    } else phase = contacts.size ? 'done' : 'idle';
    adopt();
  }
  body.addEventListener('pointerdown', begin);
  body.addEventListener('pointermove', move);
  for (const name of ['pointerup', 'pointercancel', 'lostpointercapture']) body.addEventListener(name, finish);
  return {
    cancel, project,
    get trackpad() { return trackpad; },
    get sensitivity() { return sensitivity; },
    toggle() { cancel(); trackpad = !trackpad; remember(); adopt(); project(); },
    reset() { cancel(); cursor = reported = null; project(); },
    setSensitivity(value) { sensitivity = value; remember(); },
    report(position) { reported = position; adopt(); },
    /** Where the pointer is drawn, or null when the finger is the pointer. */
    get place() {
      if (!trackpad || !cursor || marker.hidden || marker.classList.contains('outside')) return null;
      const { rect } = geometry();
      return { x: rect.left + rect.width * cursor.x, y: rect.top + rect.height * cursor.y };
    },
    scroll(delta) {
      const box = body.getBoundingClientRect();
      const p = trackpad ? target() : point({clientX: box.left + box.width / 2, clientY: box.top + box.height / 2}, true);
      if (p) emit({ kind: 'scroll', delta, ...p });
    }
  };
};

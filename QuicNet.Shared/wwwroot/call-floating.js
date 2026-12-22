// Draggable card that shows who is speaking outside the call view.
// roomState fields: localSpeaking, voiceStatus.
(globalThis.QuicNetMedia ??= {}).createFloatingCall = function({
  roomState, talkingPeers
}) {
  let floatingSpeakerId = '';

  function renderFloatingCallSpeaker(calls) {
    if (!calls.length) {
      floatingSpeakerId = '';
      return;
    }
    const isSpeaking = id => id === 'local' ? roomState.localSpeaking : talkingPeers.has(id);
    const previousId = floatingSpeakerId === 'local' || calls.some(call => call.peerId === floatingSpeakerId) ? floatingSpeakerId : '';
    if (!isSpeaking(previousId)) {
      const speakingPeer = calls.find(call => isSpeaking(call.peerId));
      const fallback = roomState.localSpeaking ? 'local' : previousId || calls[0].peerId;
      floatingSpeakerId = speakingPeer?.peerId || fallback;
    }
    const open = document.getElementById('floatingCallOpen');
    if (!open || open.parentElement.hidden) return;
    const snapshot = roomState.voiceStatus || QP.state?.status;
    const isLocal = floatingSpeakerId === 'local';
    const call = calls.find(item => item.peerId === floatingSpeakerId);
    const peer = isLocal ? snapshot?.node :
      QP.findPeer(snapshot, floatingSpeakerId) || snapshot?.savedPeers?.find(item => item.id === floatingSpeakerId);
    const name = isLocal ? 'Tú' : peer?.name || call?.peerName || 'Contacto';
    const avatar = document.getElementById('floatingCallAvatar');
    const speaking = isSpeaking(floatingSpeakerId);
    QP.paintAvatar(avatar, peer || {id: floatingSpeakerId, name}, snapshot, 'floating-call');
    avatar.classList.toggle('is-speaking', speaking);
    const label = speaking ? (isLocal ? 'Estás hablando' : `${name} está hablando`) : name;
    open.title = `${label} · Abrir llamada`;
    open.setAttribute('aria-label', `Abrir llamada · ${label}`);
  }

  function initFloatingCall() {
    const card = document.getElementById('floatingCall');
    const open = document.getElementById('floatingCallOpen');
    if (!card || !open) return;
    const area = card.parentElement;
    let drag = null;
    let moved = false;

    function place(x, y, snap = false) {
      const maxX = Math.max(0, area.clientWidth - card.offsetWidth);
      const maxY = Math.max(0, area.clientHeight - card.offsetHeight);
      let left = Math.max(0, Math.min(x, maxX));
      const top = Math.max(0, Math.min(y, maxY));
      if (snap && Math.min(left, maxX - left) < 24) left = left < maxX / 2 ? 0 : maxX;
      card.style.setProperty('--call-x', maxX ? left / maxX : 0);
      card.style.setProperty('--call-top', `calc((100% - var(--call-height)) * ${maxY ? top / maxY : 0})`);
    }

    open.addEventListener('pointerdown', event => {
      if (drag || !event.isPrimary || event.button !== 0) return;
      const bounds = card.getBoundingClientRect(), frame = area.getBoundingClientRect();
      drag = {id: event.pointerId, x: event.clientX, y: event.clientY,
        left: bounds.left - frame.left, top: bounds.top - frame.top};
      moved = false;
      open.setPointerCapture(event.pointerId);
    });
    open.addEventListener('pointermove', event => {
      if (event.pointerId !== drag?.id) return;
      const dx = event.clientX - drag.x, dy = event.clientY - drag.y;
      if (!moved && Math.hypot(dx, dy) < 7) return;
      moved = true;
      card.classList.add('is-dragging');
      place(drag.left + dx, drag.top + dy);
    });
    open.addEventListener('pointerup', event => {
      if (event.pointerId !== drag?.id) return;
      if (!moved) {
        if (event.pointerType === 'touch') QP.navigate('voice');
        return;
      }
      card.classList.remove('is-dragging');
      place(drag.left + event.clientX - drag.x, drag.top + event.clientY - drag.y, true);
    });
    // Activate touch taps on release and suppress compatibility mouse events on the drag surface.
    open.addEventListener('touchstart', event => event.preventDefault(), {passive: false});
    open.addEventListener('lostpointercapture', event => {
      if (event.pointerId !== drag?.id) return;
      drag = null;
      card.classList.remove('is-dragging');
    });
    open.addEventListener('click', event => {
      if (!card.hidden && (!moved || event.detail === 0)) QP.navigate('voice');
      moved = false;
    });
    open.addEventListener('keydown', event => {
      const direction = {ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1]}[event.key];
      if (!direction || event.altKey || event.ctrlKey || event.metaKey || drag) return;
      event.preventDefault();
      place(card.offsetLeft + direction[0] * 24, card.offsetTop + direction[1] * 24);
    });
  }

  return { initFloatingCall, renderFloatingCallSpeaker };
};

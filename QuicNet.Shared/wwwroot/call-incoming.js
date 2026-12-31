// Incoming call card and its answer.
// roomState fields: currentIncomingCall (written), voiceStatus.
(globalThis.QuicNetMedia ??= {}).createIncomingCall = function({
  roomState, ensureMicrophonePermission, refreshVoice
}) {
  const answeredIncomingCalls = new Set();
  // It moves around the page, so it is looked up once.
  let banner = null, focused = null;
  const ringing = () => !!banner && !banner.classList.contains('hidden');

  // Outside a full screen video or an open modal dialog nothing can be pressed, so the card goes inside while it rings.
  function placeCard() {
    if (!ringing()) return;
    const host = [...document.querySelectorAll('dialog:modal')].at(-1) || document.fullscreenElement || document.body;
    if (document.activeElement && banner.contains(document.activeElement)) focused = document.activeElement;
    if (banner.parentElement !== host) host.append(banner);
    if (banner.showPopover && !banner.matches(':popover-open')) banner.showPopover();
    // Moving the card drops the keyboard focus that was on it.
    if (document.activeElement === document.body && focused?.isConnected) focused.focus({preventScroll: true});
    QuicNetNativeVideo.schedule();
  }
  document.addEventListener('fullscreenchange', placeCard);
  for (const type of ['toggle', 'close']) document.addEventListener(type, event => { if (event.target !== banner) placeCard(); }, true);

  function showIncomingCall(petition, waiting = 0) {
    roomState.currentIncomingCall = petition;
    if (!banner) {
      banner = document.getElementById('incomingCallBanner');
      if (!banner) return;
      banner.addEventListener('focusin', event => { focused = event.target; });
    }
    const snapshot = roomState.voiceStatus || QP.state?.status;
    const peer = QP.identity.findPeer(petition.peerId, snapshot) || {id: petition.peerId, name: petition.peerName || 'Contacto'};
    QP.identity.mount(banner.querySelector('#incomingCallIdentity'), peer,
      {snapshot, slot: 'incoming-call', size: 'large', nameId: 'incomingCallPeerName', avatarId: 'incomingCallAvatar'});
    banner.querySelector('#incomingCallText').textContent = 'Llamada entrante' + (waiting ? ` · ${waiting} más en espera` : '');
    banner.classList.remove('hidden');
    placeCard();
  }

  function hideIncomingCall() {
    roomState.currentIncomingCall = null;
    if (!ringing()) return;
    banner.classList.add('hidden');
    focused = null;
    document.body.append(banner);
    QuicNetNativeVideo.schedule();
  }

  function isIncomingVoiceCall(petition) {
    return petition?.requestId && petition.notify !== false &&
      /voice|call/i.test(petition.protocolName || '') && !answeredIncomingCalls.has(petition.requestId);
  }

  function syncIncomingCall(status) {
    const petitions = status?.pendingPetitions;
    if (!Array.isArray(petitions)) return;
    for (const id of answeredIncomingCalls) {
      if (!petitions.some(petition => petition.requestId === id)) answeredIncomingCalls.delete(id);
    }
    const calls = petitions.filter(isIncomingVoiceCall);
    const next = calls.find(petition => petition.requestId === roomState.currentIncomingCall?.requestId) || calls[0];
    if (next) showIncomingCall(next, calls.length - 1);
    else hideIncomingCall();
  }

  async function respondToIncomingCall(accept) {
    if (!roomState.currentIncomingCall) return;
    const petition = roomState.currentIncomingCall;
    answeredIncomingCalls.add(petition.requestId);
    hideIncomingCall();
    try {
      if (accept) await ensureMicrophonePermission();
      await QP.api('/api/respond-petition', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ requestId: petition.requestId, accept })
      });
      if (accept) {
        QP.navigate('voice');
        void refreshVoice();
      }
    } catch (error) {
      answeredIncomingCalls.delete(petition.requestId);
      syncIncomingCall(roomState.voiceStatus);
      QP.toast(error.message, 'error');
    }
  }

  return { respondToIncomingCall, isIncomingVoiceCall, showIncomingCall, syncIncomingCall, hideIncomingCall };
};

// Incoming call banner and its answer.
// roomState fields: currentIncomingCall (written), voiceStatus.
(globalThis.QuicNetMedia ??= {}).createIncomingCall = function({
  roomState, ensureMicrophonePermission, refreshVoice
}) {
  const answeredIncomingCalls = new Set();

  function showIncomingCall(petition) {
    roomState.currentIncomingCall = petition;
    const banner = document.getElementById('incomingCallBanner');
    if (!banner) return;
    const snapshot = roomState.voiceStatus || QP.state?.status;
    const peer = QP.identity.findPeer(petition.peerId, snapshot) || {id: petition.peerId, name: petition.peerName || 'Contacto'};
    QP.identity.mount(document.getElementById('incomingCallIdentity'), peer,
      {snapshot, slot: 'incoming-call', size: 'large', nameId: 'incomingCallPeerName', avatarId: 'incomingCallAvatar'});
    banner.classList.remove('hidden');
  }

  function hideIncomingCall() {
    roomState.currentIncomingCall = null;
    const banner = document.getElementById('incomingCallBanner');
    if (banner) banner.classList.add('hidden');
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
    const current = petitions.find(petition => petition.requestId === roomState.currentIncomingCall?.requestId && isIncomingVoiceCall(petition));
    const next = current || petitions.find(isIncomingVoiceCall);
    if (next) showIncomingCall(next);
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

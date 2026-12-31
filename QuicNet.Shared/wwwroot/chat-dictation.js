/* Activa el dictado en el chat y espera a las últimas palabras antes de enviar. */
globalThis.ChatDictation = (() => {
  const $ = id => document.getElementById(id);
  const input = $('messageInput');
  const target = () => QP.currentPage === 'chat' ? selectedPeerId : null;
  const dictation = createSpeechDictation({
    input, button:$('dictateBtn'), area:$('dictationBar'), status:$('dictationStatus'),
    meter:$('dictationLevel'), done:$('dictationDone'), cancel:$('dictationCancel'),
    target, beforeCapture:() => globalThis.VoiceNote?.stop(true)
  });

  function send(event) {
    if (!dictation.active) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    const peer = target();
    void dictation.finish().then(ok => { if (ok && peer && peer === target()) $('sendBtn').click(); });
  }
  document.addEventListener('click', event => { if (event.target.closest?.('#sendBtn')) send(event); }, true);
  document.addEventListener('keydown', event => {
    if (event.target === input && event.key === 'Enter' && !event.shiftKey && !event.isComposing) send(event);
  }, true);
  return dictation;
})();

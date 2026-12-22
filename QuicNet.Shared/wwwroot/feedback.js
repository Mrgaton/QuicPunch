document.addEventListener('DOMContentLoaded', () => {
  const form = document.getElementById('feedbackForm');
  const message = document.getElementById('feedbackMessage');
  const send = document.getElementById('sendFeedback');
  const status = document.getElementById('feedbackStatus');
  const draftKey = 'quicnet.feedbackDraft';

  try { message.value = sessionStorage.getItem(draftKey) ?? message.value; } catch { }
  function updateCount() {
    document.getElementById('feedbackCount').textContent = message.value.length + ' / ' + message.maxLength;
  }
  updateCount();
  function saveDraft() {
    updateCount();
    try {
      if (message.value) sessionStorage.setItem(draftKey, message.value);
      else sessionStorage.removeItem(draftKey);
    } catch { }
  }
  message.addEventListener('input', saveDraft);

  form.addEventListener('submit', async event => {
    event.preventDefault();
    if (send.disabled) return;
    const text = message.value.trim();
    if (!text) {
      status.textContent = 'Escribe un comentario antes de enviarlo.';
      message.focus();
      return;
    }

    send.disabled = true;
    message.readOnly = true;
    status.textContent = 'Enviando…';
    try {
      await QP.api('/api/app/feedback', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ message: text })
      });
      form.reset();
      saveDraft();
      status.textContent = 'Comentario recibido. Gracias por compartirlo.';
    } catch (error) {
      status.textContent = error.message || 'No se pudo enviar el comentario.';
    } finally {
      message.readOnly = false;
      send.disabled = false;
    }
  });
});

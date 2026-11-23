document.addEventListener('DOMContentLoaded', () => {
  const form = document.getElementById('feedbackForm');
  const message = document.getElementById('feedbackMessage');
  const send = document.getElementById('sendFeedback');
  const status = document.getElementById('feedbackStatus');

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
      status.textContent = 'Comentario recibido. Gracias por compartirlo.';
    } catch (error) {
      status.textContent = error.message || 'No se pudo enviar el comentario.';
    } finally {
      message.readOnly = false;
      send.disabled = false;
    }
  });
});

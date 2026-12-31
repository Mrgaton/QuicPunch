document.addEventListener('DOMContentLoaded', () => {
  const $ = id => document.getElementById(id);
  const form = $('feedbackForm'), panel = $('settings-feedback');
  const message = $('feedbackMessage'), send = $('sendFeedback'), status = $('feedbackStatus');
  const dictate = $('feedbackDictate'), options = $('feedbackSpeechOptions');
  const draftKey = 'quicnet.feedbackDraft';
  const visible = () => QP.currentPage === 'settings' && !panel.hidden;
  const dictation = createSpeechDictation({
    input:message, button:dictate, area:$('feedbackDictation'), status:$('feedbackDictationStatus'),
    meter:$('feedbackDictationLevel'), done:$('feedbackDictationDone'), cancel:$('feedbackDictationCancel'),
    target:() => visible() && !send.disabled, beforeCapture:() => globalThis.ChatDictation?.finish()
  });
  const attach = $('feedbackAttachErrors'), errorList = $('feedbackErrorList'), errorsHelp = $('feedbackErrorsHelp');
  const sources = { app: 'Aplicación', web: 'Interfaz', crash: 'Cierre inesperado' };
  let errors = [], errorLimit = 5, errorLoad = 0;
  const chosen = new Set();

  // The server sends the same text that an attachment carries, so the user reviews exactly what leaves the device.
  async function loadErrors() {
    const load = ++errorLoad;
    try {
      const recent = await QP.api('/api/app/feedback');
      if (load !== errorLoad) return;
      errors = Array.isArray(recent.errors) ? recent.errors : [];
      errorLimit = recent.limit || errorLimit;
      showErrors();
    } catch {
      if (load !== errorLoad) return;
      errors = [];
      showErrors('No se pudieron leer los errores recientes.');
    }
  }
  function errorRow(error) {
    const row = QP.el('li'), label = QP.el('label'), check = QP.el('input'), copy = QP.el('span', '', error.title);
    const when = new Date(error.at).toLocaleString('es', { dateStyle: 'short', timeStyle: 'short' });
    copy.append(QP.el('small', '', [sources[error.source] || sources.app, when, error.count > 1 ? error.count + ' veces' : ''].filter(Boolean).join(' · ')));
    check.type = 'checkbox';
    check.value = error.id;
    check.addEventListener('change', () => {
      if (check.checked) chosen.add(error.id); else chosen.delete(error.id);
      updateErrors();
    });
    label.append(check, copy);
    const details = QP.el('details'), trace = QP.el('pre', '', error.text);
    trace.tabIndex = 0;
    trace.setAttribute('aria-label', 'Traza del error');
    details.append(QP.el('summary', '', 'Ver traza'), trace);
    row.append(label, details);
    return row;
  }
  function showErrors(problem = '') {
    for (const id of chosen) if (!errors.some(error => error.id === id)) chosen.delete(id);
    if (!errors.length) attach.checked = false;
    errorList.replaceChildren(...errors.map(errorRow));
    updateErrors(problem);
  }
  function updateErrors(problem = '') {
    attach.disabled = !errors.length;
    errorList.hidden = !attach.checked;
    for (const check of errorList.querySelectorAll('input')) {
      check.checked = chosen.has(check.value);
      check.disabled = !check.checked && chosen.size >= errorLimit;
    }
    errorsHelp.textContent = problem || (!errors.length ? 'No hay errores recientes que adjuntar.'
      : !attach.checked ? 'Ayudan a encontrar el fallo. Puedes revisarlos antes de enviarlos.'
      : `Se enviarán ${chosen.size} de ${errors.length}` + (errors.length > errorLimit ? `, con un máximo de ${errorLimit}.` : '.') +
        ' Los datos sensibles reconocibles ya están ocultos. Revisa las trazas y quita lo que no quieras compartir.');
  }
  attach.addEventListener('change', () => {
    if (attach.checked && !chosen.size) for (const error of errors.slice(0, 3)) chosen.add(error.id);
    updateErrors();
  });

  QP.on('view_changed', ({page}) => { if (page !== 'settings') dictation.stop(); else if (!panel.hidden) loadErrors(); });
  QP.on('settings_section_changed', ({section}) => { if (section !== 'feedback') dictation.stop(); else loadErrors(); });
  if (visible()) loadErrors();
  options.addEventListener('click', async () => {
    if (dictation.active) await dictation.finish();
    else dictation.stop();
    if (visible() && !send.disabled) SpeechOptions.open();
  });

  try { message.value = sessionStorage.getItem(draftKey) ?? message.value; } catch { }
  function updateCount() {
    $('feedbackCount').textContent = message.value.length + ' / ' + message.maxLength;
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
    send.disabled = dictate.disabled = options.disabled = true;
    try {
      if (dictation.active) {
        if (!await dictation.finish() || !visible()) return;
      } else dictation.stop();
      const text = message.value.trim();
      if (!text) {
        status.textContent = 'Escribe un comentario antes de enviarlo.';
        message.focus();
        return;
      }
      const attached = attach.checked ? [...chosen] : [];
      message.readOnly = true;
      status.textContent = 'Enviando…';
      await QP.api('/api/app/feedback', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(attached.length ? { message: text, errors: attached } : { message: text })
      });
      form.reset();
      chosen.clear();
      saveDraft();
      loadErrors();
      status.textContent = 'Comentario recibido. Gracias por compartirlo.';
    } catch (error) {
      status.textContent = error.message || 'No se pudo enviar el comentario.';
      if (error.status === 409) loadErrors();
    } finally {
      message.readOnly = false;
      send.disabled = dictate.disabled = options.disabled = false;
    }
  });
});

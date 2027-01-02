// Las piezas de la pantalla de redes privadas: campos, interruptores, diálogos, velocidades y la gráfica de tráfico.
window.QuicNetVpnKit = (() => {
  const el = (...args) => QP.el(...args);
  let sequence = 0;
  const nextId = prefix => `${prefix}${++sequence}`;

  function button(label, kind, onClick, className = '') {
    const element = QP.button(label, kind, onClick);
    element.type = 'button';
    if (className) element.classList.add(className);
    return element;
  }

  function actions(...children) {
    const group = el('div', 'vpn-zone-actions');
    group.append(...children);
    return group;
  }

  const icon = name => {
    const wrapper = el('span', 'vpn-icon');
    wrapper.setAttribute('aria-hidden', 'true');
    wrapper.innerHTML = `<svg class="icon ui-icon" viewBox="0 0 24 24"><use href="#${name}"/></svg>`;
    return wrapper;
  };

  function copyButton(value, label = `Copiar IP ${value}`, text = value) {
    const copy = button(text, '', () => copyText(value), 'mono');
    copy.setAttribute('aria-label', label);
    return copy;
  }

  async function copyText(value) {
    try { await navigator.clipboard.writeText(value); QP.toast('Copiado al portapapeles'); return true; }
    catch { QP.toast('No se pudo copiar al portapapeles.', 'error'); return false; }
  }

  function download(name, text) {
    const link = el('a');
    link.href = URL.createObjectURL(new Blob([text], {type: 'text/plain;charset=utf-8'}));
    link.download = name;
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 10000);
  }

  function input(label, type, options = {}, hint = '') {
    const field = el('label', 'field');
    const control = el(type, 'input');
    Object.assign(control, options);
    field.append(el('span', '', label), control);
    if (hint) {
      const note = el('small', 'vpn-hint', hint);
      note.id = nextId('vpnHint');
      control.setAttribute('aria-describedby', note.id);
      field.append(note);
    }
    return {field, control};
  }

  function select(label, entries, value, hint) {
    const result = input(label, 'select', {}, hint);
    for (const [key, text] of entries) {
      const option = el('option', '', text);
      option.value = key;
      result.control.append(option);
    }
    result.control.value = value;
    return result;
  }

  /** Un interruptor con nombre. onChange puede ser asíncrono: si falla, vuelve a su sitio. */
  function toggle(label, checked, onChange, visible = '') {
    const wrapper = el('label', 'vpn-switch set-scope');
    const control = el('input');
    Object.assign(control, {type: 'checkbox', checked});
    control.setAttribute('role', 'switch');
    control.setAttribute('aria-label', label);
    if (visible) wrapper.append(el('span', '', visible));
    wrapper.append(control);
    if (onChange) control.addEventListener('change', async () => {
      control.disabled = true;
      try { await onChange(control.checked); }
      catch (error) { control.checked = !control.checked; QP.toast(error.message, 'error'); }
      finally { control.disabled = false; }
      // La pantalla se ha vuelto a dibujar: el foco sigue en el mismo interruptor.
      const current = control.isConnected ? control : [...document.querySelectorAll('input[role=switch]')].find(other => other.getAttribute('aria-label') === label);
      if (document.activeElement === document.body) current?.focus({preventScroll: true});
    });
    return {field: wrapper, control};
  }

  function switchRow(title, hint, checked) {
    const row = el('div', 'vpn-switch-row');
    const copy = el('div');
    copy.append(el('strong', '', title), el('small', '', hint));
    const control = toggle(title, checked);
    row.append(copy, control.field);
    return {field: row, control: control.control};
  }

  function section(title, children, open = false) {
    const details = el('details', 'disclosure vpn-dialog-section');
    details.open = open;
    const body = el('div', 'vpn-dialog-fields');
    body.append(...children);
    details.append(el('summary', '', title), body);
    return details;
  }

  function modal(title, label, fields, submit, {wide = false, danger = false, extra = []} = {}) {
    const opener = document.activeElement;
    const dialog = el('dialog', 'confirmation-dialog vpn-zone-dialog' + (wide ? ' is-wide' : ''));
    const heading = el('h2', '', title);
    heading.id = nextId('vpnZoneDialogTitle');
    dialog.setAttribute('aria-labelledby', heading.id);
    const form = el('form');
    const error = el('p', 'vpn-zone-form-error');
    error.setAttribute('role', 'alert');
    const buttons = el('div', 'dialog-actions');
    const cancel = button(submit ? 'Cancelar' : 'Cerrar', '', () => dialog.close());
    buttons.append(...extra, cancel);
    const save = el('button', 'btn ' + (danger ? 'danger' : 'primary'), label);
    save.type = 'submit';
    if (submit) buttons.append(save);
    form.append(heading, ...fields, error, buttons);
    let afterClose;
    form.addEventListener('submit', async event => {
      event.preventDefault();
      if (save.disabled || !submit) return;
      save.disabled = cancel.disabled = true;
      error.textContent = '';
      try {
        afterClose = await submit();
        dialog.close();
      } catch (failure) {
        error.textContent = failure.message;
        save.disabled = cancel.disabled = false;
        error.scrollIntoView?.({block: 'nearest'});
      }
    });
    // Un campo mal escrito dentro de un apartado cerrado no se podría enseñar.
    form.addEventListener('invalid', event => { const closed = event.target.closest('details:not([open])'); if (closed) closed.open = true; }, true);
    dialog.addEventListener('close', () => {
      dialog.remove();
      if (opener?.isConnected && document.activeElement === document.body) opener.focus({preventScroll: true});
      afterClose?.();
    }, {once: true});
    dialog.addEventListener('cancel', event => { if (save.disabled) event.preventDefault(); });
    dialog.append(form);
    document.body.append(dialog);
    dialog.showModal();
    return dialog;
  }

  // ---- Valores ----
  const bits = value => !value ? 'Sin límite' : value >= 1e9 ? `${+(value / 1e9).toFixed(2)} Gbit/s` : value >= 1e6 ? `${+(value / 1e6).toFixed(2)} Mbit/s` : `${+(value / 1e3).toFixed(0)} kbit/s`;
  const speed = value => `${QP.fmtBytes(Math.round(value || 0))}/s`;
  const networks = value => value.split(/[\s,;]+/).filter(Boolean);
  const accessName = rules => rules === 'all' ? 'Todo' : rules === 'none' ? 'Nada' : rules === 'icmp' ? 'Solo ping' : rules;

  function ago(date) {
    const seconds = Math.max(0, (Date.now() - new Date(date)) / 1000);
    return seconds < 90 ? 'hace un momento' : seconds < 5400 ? `hace ${Math.round(seconds / 60)} min` : seconds < 129600 ? `hace ${Math.round(seconds / 3600)} h` : `hace ${Math.round(seconds / 86400)} días`;
  }

  function limitInput(label, value, hint) {
    const result = input(label, 'input', {type: 'number', min: '0.064', max: '100000', step: 'any', inputMode: 'decimal', placeholder: 'Sin límite', value: value ? String(value / 1e6) : ''}, hint);
    return {...result, read: () => result.control.value === '' ? 0 : Math.round(Number(result.control.value) * 1e6)};
  }

  /** Qué se puede abrir en este equipo. inherited es lo que vale si no se elige nada propio. */
  function accessInput(value, inherited) {
    const preset = value == null ? 'inherit' : ['all', 'icmp', 'none'].includes(value) ? value : 'ports';
    const choice = select('Qué puede abrir en este equipo', [
      ...inherited === undefined ? [] : [['inherit', `Lo mismo que los demás (${accessName(inherited)})`]],
      ['all', 'Todo'], ['ports', 'Solo los puertos que elija'], ['icmp', 'Solo ping'], ['none', 'Nada']], preset,
      'Las respuestas a lo que abras tú siempre vuelven.');
    const ports = input('Puertos permitidos', 'input', {value: preset === 'ports' ? value : '', spellcheck: false, placeholder: 'icmp, tcp/443, udp/27000-27050', maxLength: 1000},
      'Separados por comas: tcp/22, udp/27000-27050 o icmp para ping.');
    const update = () => { const shown = choice.control.value === 'ports'; ports.field.classList.toggle('hidden', !shown); ports.control.required = shown; };
    choice.control.addEventListener('change', update);
    update();
    return {fields: [choice.field, ports.field], control: choice.control, read: () => choice.control.value === 'inherit' ? null : choice.control.value === 'ports' ? ports.control.value.trim() : choice.control.value};
  }

  // ---- Gráfica ----
  const Samples = 90, Width = 600, Height = 96;
  const ceiling = value => { const unit = 1024 ** Math.max(0, Math.floor(Math.log(Math.max(value, 1)) / Math.log(1024))); const scaled = value / unit; return unit * ([1, 2, 5, 10, 20, 50, 100, 200, 500, 1024].find(step => step >= scaled) || 1024); };

  /** Recibido y enviado por segundo del último minuto y medio. update recibe las dos series. */
  function trafficChart() {
    const figure = el('figure', 'vpn-chart');
    const legend = el('figcaption', 'vpn-chart-legend');
    for (const [name, label] of [['received', 'Recibido'], ['sent', 'Enviado']]) {
      const entry = el('span', `vpn-chart-key ${name}`, label);
      legend.append(entry);
    }
    const plot = el('div', 'vpn-chart-plot');
    plot.tabIndex = 0;
    plot.setAttribute('role', 'img');
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('viewBox', `0 0 ${Width} ${Height}`);
    svg.setAttribute('preserveAspectRatio', 'none');
    svg.setAttribute('aria-hidden', 'true');
    const paths = ['received', 'sent'].map(name => {
      const path = document.createElementNS(svg.namespaceURI, 'path');
      path.setAttribute('class', name);
      svg.append(path);
      return path;
    });
    const top = el('span', 'vpn-chart-max');
    const line = el('span', 'vpn-chart-line hidden'), tip = el('div', 'vpn-chart-tip hidden');
    plot.append(svg, top, line, tip);
    const axis = el('div', 'vpn-chart-axis');
    axis.append(el('span', '', 'Hace 90 s'), el('span', '', 'Ahora'));
    figure.append(legend, plot, axis);
    let series = [[], []], hovered = null;

    const point = (values, index) => values[values.length - Samples + index];
    function show(index) {
      hovered = index;
      const known = index != null && point(series[0], index) !== undefined;
      line.classList.toggle('hidden', !known);
      tip.classList.toggle('hidden', !known);
      if (!known) return;
      const at = index / (Samples - 1) * 100, seconds = Samples - 1 - index;
      line.style.left = `${at}%`;
      tip.style.left = `${at}%`;
      tip.style.translate = at > 60 ? 'calc(-100% - 8px)' : '8px';
      tip.replaceChildren(...['received', 'sent'].map((name, order) => {
        const row = el('div', `vpn-chart-key ${name}`);
        row.append(el('strong', '', speed(point(series[order], index))), ` ${order ? 'enviado' : 'recibido'}`);
        return row;
      }), el('small', '', seconds ? `Hace ${seconds} s` : 'Ahora'));
    }
    plot.addEventListener('pointermove', event => { const box = plot.getBoundingClientRect(); show(Math.max(0, Math.min(Samples - 1, Math.round((event.clientX - box.left) / box.width * (Samples - 1))))); });
    plot.addEventListener('pointerleave', () => show(null));
    plot.addEventListener('blur', () => show(null));
    plot.addEventListener('keydown', event => {
      const step = {ArrowLeft: -1, ArrowRight: 1}[event.key];
      if (!step) return;
      event.preventDefault();
      show(Math.max(0, Math.min(Samples - 1, (hovered ?? Samples) + step)));
    });

    return {figure, update(received, sent) {
      series = [received.slice(-Samples), sent.slice(-Samples)];
      const peak = Math.max(0, ...series[0], ...series[1]), maximum = ceiling(Math.max(peak, 1024));
      top.textContent = speed(maximum);
      series.forEach((values, order) => {
        const first = Samples - values.length;
        paths[order].setAttribute('d', values.map((value, index) => `${index ? 'L' : 'M'}${((first + index) / (Samples - 1) * Width).toFixed(1)} ${(Height - 1 - value / maximum * (Height - 4)).toFixed(1)}`).join(''));
      });
      plot.setAttribute('aria-label', `Tráfico del último minuto y medio. Ahora: recibe ${speed(received.at(-1))} y envía ${speed(sent.at(-1))}. Máximo: ${speed(peak)}. Usa las flechas para recorrerlo.`);
      show(hovered);
    }};
  }

  return Object.freeze({button, actions, icon, copyButton, copyText, download, input, select, toggle, switchRow, section, modal, bits, speed, networks, accessName, ago, limitInput, accessInput, trafficChart});
})();

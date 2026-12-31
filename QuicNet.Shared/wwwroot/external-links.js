/* Todo lo que se abre fuera de QuicNet pasa por aquí. No depende de QP: también se carga en la configuración inicial y en Ver juntos.
   El servidor decide si hace falta el aviso (OutsideTorGate.cs) y solo abre algo con el permiso que da el final de la cuenta atrás. */
(() => {
  // Los marcos de la propia interfaz (Ver juntos, privacidad) usan el aviso de la ventana principal.
  try {
    if (window.parent !== window && window.parent.QuicNetExternal) window.QuicNetExternal = window.parent.QuicNetExternal;
  } catch { /* Un marco ajeno usa el suyo. */ }

  function element(tag, className = '', content = '') {
    const node = document.createElement(tag);
    node.className = className;
    node.textContent = content;
    return node;
  }
  function button(label, style, onClick) {
    const node = element('button', `btn ${style}`, label);
    node.type = 'button';
    node.addEventListener('click', onClick);
    return node;
  }
  async function copy(text) {
    try { await navigator.clipboard.writeText(text); return true; } catch { return false; }
  }
  const parse = value => { try { return new URL(value, document.baseURI); } catch { return null; } };
  const isOnion = url => /^https?:$/.test(url.protocol) && /\.onion\.?$/i.test(url.hostname);

  const installers = {ffmpeg:'FFmpeg con WinGet', obs:'OBS Studio con WinGet', vbcable:'VB-CABLE'};
  const warnings = {
    link: ({target}) => {
      const url = parse(target), mail = url.protocol === 'mailto:';
      return {
        title: mail ? '¿Escribir este correo fuera de Tor?' : '¿Abrir este sitio fuera de Tor?',
        host: mail ? url.pathname : url.host, detail: target, link: target,
        text: mail ? 'Se abrirá tu programa de correo, que no usa Tor. El servidor de correo verá tu dirección IP real.'
          : 'Se abrirá en tu navegador, que no usa Tor. El sitio verá tu dirección IP real y tu proveedor de Internet sabrá que lo visitas.',
        confirm: 'Abrir fuera de Tor'
      };
    },
    file: ({target}) => ({
      title: '¿Abrir este archivo fuera de Tor?', host: target.slice(target.indexOf('\n') + 1),
      text: 'Se abrirá con otra aplicación, que no usa Tor. Un documento puede cargar contenido de Internet al abrirse y revelar tu dirección IP real a quien lo preparó.',
      confirm: 'Abrir fuera de Tor'
    }),
    share: () => ({
      title: '¿Compartir tu código fuera de Tor?', host: 'Código QR de invitación',
      text: 'La aplicación que elijas no usa Tor. El servicio que lo envíe podrá relacionar este código con tu cuenta y tu dirección IP real.',
      confirm: 'Compartir fuera de Tor'
    }),
    install: ({target}) => ({
      title: '¿Instalar fuera de Tor?', host: installers[target] || target,
      text: 'El instalador es otro programa y se conecta a Internet sin pasar por Tor. Los servidores de descarga verán tu dirección IP real.',
      confirm: 'Instalar fuera de Tor'
    }),
    'tor-download': ({target}) => ({
      title: '¿Descargar Tor?', host: parse(target).host,
      text: 'Tor no está instalado en este equipo y no se puede descargar a través de sí mismo. QuicNet usará una conexión directa solo para esta descarga: archive.torproject.org verá tu dirección IP real y tu proveedor de Internet sabrá que descargas Tor. QuicNet comprueba el archivo antes de usarlo.',
      confirm: 'Descargar sin Tor'
    })
  };

  let queue = Promise.resolve(), nextId = 0;
  /** Muestra el aviso y resuelve con true solo si se acepta después de la cuenta atrás. Los avisos nunca se amontonan. */
  function warn(options) {
    const shown = queue.then(() => show(options));
    queue = shown.catch(() => {});
    return shown;
  }
  function show({title, host, detail = '', text, link, confirm, waitMs = 3000}) {
    return new Promise(resolve => {
      const opener = document.activeElement, id = 'outsideTor' + ++nextId;
      const dialog = element('dialog', 'confirmation-dialog outside-tor-dialog');
      const heading = element('h2', '', title), target = element('p', 'outside-tor-host', host), message = element('p', '', text);
      heading.id = id + 'Title'; target.id = id + 'Target'; message.id = id + 'Text';
      dialog.setAttribute('aria-labelledby', heading.id);
      dialog.setAttribute('aria-describedby', `${target.id} ${message.id}`);
      dialog.append(heading, target);
      if (detail) {
        const full = element('p', 'outside-tor-url', detail);
        full.tabIndex = 0;
        full.setAttribute('role', 'group');
        full.setAttribute('aria-label', 'Dirección completa');
        dialog.append(full);
      }
      dialog.append(message);

      const actions = element('div', 'dialog-actions');
      const cancel = button(confirm ? 'Cancelar' : 'Cerrar', '', () => dialog.close());
      actions.append(cancel);
      if (link) {
        const copyLink = button('Copiar enlace', '', async () => {
          if (await copy(link)) { copyLink.textContent = 'Enlace copiado'; return; }
          const full = dialog.querySelector('.outside-tor-url');
          getSelection().selectAllChildren(full);
          copyLink.textContent = 'Enlace seleccionado';
        });
        actions.append(copyLink);
      }
      let timer, accepted = false;
      if (confirm) {
        const ready = performance.now() + waitMs;
        const accept = button('', 'danger', () => {
          if (performance.now() < ready) return;
          accepted = true;
          dialog.close();
        });
        accept.disabled = true;
        const tick = () => {
          const left = Math.ceil((ready - performance.now()) / 1000);
          accept.textContent = left > 0 ? `${confirm} (${left})` : confirm;
          accept.disabled = left > 0;
          if (left <= 0) clearInterval(timer);
        };
        tick();
        timer = setInterval(tick, 100);
        actions.append(accept);
      }
      dialog.append(actions);
      dialog.addEventListener('close', () => {
        clearInterval(timer);
        dialog.remove();
        if (opener?.isConnected) opener.focus({preventScroll:true});
        resolve(accepted);
      }, {once:true});
      document.body.append(dialog);
      dialog.showModal();
      cancel.focus();
    });
  }

  /** Envía una acción que puede salir de Tor. Devuelve la respuesta, o null si el usuario no acepta el aviso. */
  async function post(path, body = {}) {
    let outsideTor;
    for (;;) {
      const response = await fetch(path, {method:'POST', headers:{'Content-Type':'application/json'},
        body:JSON.stringify(outsideTor ? {...body, outsideTor} : body)});
      const data = await response.json().catch(() => null);
      const required = response.status === 409 && !outsideTor && data?.outsideTor;
      if (!required) {
        if (response.ok && data?.success !== false) return data || {};
        const error = new Error(data?.error || data?.message || 'QuicNet no pudo completar la acción.');
        error.details = data;
        throw error;
      }
      const describe = warnings[required.kind];
      if (!describe) throw new Error('QuicNet no reconoce este aviso.');
      if (!await warn({...describe(required), waitMs:required.waitMs})) return null;
      outsideTor = required.ticket;
    }
  }

  const opening = new Set();
  async function open(value) {
    const url = parse(value);
    if (!url || opening.has(url.href)) return;
    opening.add(url.href);
    try {
      if (isOnion(url)) {
        await warn({title:'Esta dirección solo funciona en Tor Browser', host:url.host, detail:url.href, link:url.href,
          text:'Es una dirección .onion. Un navegador normal no puede abrirla y, al intentarlo, revelaría a tu proveedor de Internet cuál es. Copia el enlace y ábrelo en Tor Browser.'});
        return;
      }
      await post('/api/external/open', {url:url.href});
    } catch (error) {
      if (window.QP?.toast) QP.toast(error.message, 'error');
      else await warn({title:'No se pudo abrir el enlace', host:url.host || url.protocol, detail:url.href, link:url.href, text:error.message});
    } finally { opening.delete(url.href); }
  }

  window.QuicNetExternal ??= {open, post};

  // qp: es el enlace de invitación de QuicNet; blob: y data: son contenido que ya está aquí.
  const internal = new Set(['blob:', 'data:', 'about:', 'javascript:', 'qp:', 'file:']);
  const external = url => url && url.origin !== location.origin && !internal.has(url.protocol);

  // Un clic, Ctrl+clic, el botón central y Entrar llegan aquí antes que a cualquier otro control de la página.
  function intercept(event) {
    const link = event.composedPath().find(node => node instanceof Element && node.matches('a, area'));
    const href = link?.getAttribute('href') ?? link?.getAttribute('xlink:href');
    const url = href ? parse(href.trim()) : null;
    if (!external(url)) return;
    event.preventDefault();
    if (event.type === 'click' || event.button === 1) void window.QuicNetExternal.open(url.href);
  }
  window.addEventListener('click', intercept, true);
  window.addEventListener('auxclick', intercept, true);

  const openWindow = window.open.bind(window);
  window.open = (value = '', ...rest) => {
    const url = value ? parse(value) : null;
    if (!external(url)) return openWindow(value, ...rest);
    void window.QuicNetExternal.open(url.href);
    return null;
  };

  // Última red: una navegación iniciada por cualquier otro medio tampoco sale de la interfaz.
  window.navigation?.addEventListener('navigate', event => {
    const url = parse(event.destination.url);
    if (!event.cancelable || !external(url)) return;
    event.preventDefault();
    void window.QuicNetExternal.open(url.href);
  });
})();

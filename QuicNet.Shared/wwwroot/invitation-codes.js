/* Códigos de invitación: enseña el tuyo como QR y lee el de otra persona con la cámara, una imagen o el portapapeles.
   Las identidades directa y Tor no se pueden relacionar entre sí, así que aquí se muestra una sola cada vez.
   La búsqueda del contacto sigue en dashboard.js (connectToken) y la apertura del diálogo en experience.js. */
(() => {
  const $ = id => document.getElementById(id);
  const NETWORKS = {
    wan: {name:'WAN', caption:'QuicNet · Conexión directa', file:'quicnet-directa.png', help:'Incluye tus direcciones de red. Dalo solo a quien quieras añadir.'},
    tor: {name:'Tor', caption:'QuicNet · Tor', file:'quicnet-tor.png', help:'No incluye tu dirección IP. Dalo solo a quien quieras añadir.'}
  };
  const BOTH = ' Tu identidad directa y la de Tor son distintas: quien reciba los dos códigos sabrá que ambas son tuyas.';
  const own = {wan:{active:false, code:''}, tor:{active:false, code:''}};
  let chosen = null, drawn = null;
  const network = () => chosen || (!own.wan.active && own.tor.active ? 'tor' : 'wan');
  // Android solo asocia los enlaces en minúsculas con la aplicación.
  const link = code => code.replace(/^qp:/i, 'qp:');
  const onAndroid = () => QP.capabilities?.platform === 'android';

  function renderOwn() {
    const key = network(), {active, code} = own[key], details = NETWORKS[key];
    for (const button of document.querySelectorAll('[data-own-network]')) button.setAttribute('aria-pressed', String(button.dataset.ownNetwork === key));
    const field = $('ownCode');
    // Sin reescribir lo que no cambia: así se conserva la selección manual entre actualizaciones.
    if (field.value !== code) field.value = code;
    field.placeholder = active ? 'Preparando código…' : 'Servicio inactivo';
    QP.setText('ownCodeHelp', details.help + (own.wan.active && own.tor.active ? BOTH : ''));
    $('copyOwnCode').disabled = $('copyOwnQr').disabled = $('sendOwnQr').disabled = !code;
    $('copyOwnCode').setAttribute('aria-label', `Copiar invitación ${details.name}`);
    $('copyOwnQr').hidden = typeof ClipboardItem !== 'function';
    $('sendOwnQr').querySelector('span').textContent = onAndroid() ? 'Compartir' : 'Guardar';
    // El QR se dibuja solo cuando se va a ver.
    if ($('invitationShare').hidden) return;
    const signature = `${key}\n${active}\n${code}`;
    if (drawn === signature) return;
    drawn = signature;
    QP.setText('ownCodeFeedback', '');
    let content;
    if (code) {
      try { content = QuicNetQr.svg(link(code), `Código QR de tu invitación ${details.name}`); }
      catch { content = QP.el('p', '', 'Este código es demasiado largo para un QR. Cópialo como texto.'); $('copyOwnQr').disabled = $('sendOwnQr').disabled = true; }
    } else content = QP.el('p', '', active ? 'Preparando código…' : `${details.name} no está activo. Actívalo en el modo de conexión para usar este código.`);
    $('ownQr').replaceChildren(content);
    $('ownQr').classList.toggle('empty', content.localName === 'p');
  }

  function render(status) {
    for (const key of Object.keys(own)) {
      const active = (status[key]?.isStarted ?? status[key]?.running) !== false;
      own[key] = {active, code: active ? fullToken(status.node?.[key + 'Token']) : ''};
    }
    renderOwn();
  }

  function show(view, service) {
    stopScan();
    if (service) chosen = service;
    $('invitationReceive').hidden = view !== 'add';
    $('invitationShare').hidden = view !== 'own';
    for (const button of document.querySelectorAll('[data-invitation-view]')) button.setAttribute('aria-pressed', String(button.dataset.invitationView === view));
    $('connectArea').scrollTop = 0;
    drawn = null;
    renderOwn();
  }

  function selectOwnCode() { $('ownCode').focus(); $('ownCode').select(); }
  async function copyCode() {
    const key = network(), {code} = own[key];
    if (!code) return;
    const copied = await QP.copy(code, {notify:false});
    if (!copied) selectOwnCode();
    QP.setText('ownCodeFeedback', copied ? `Invitación ${NETWORKS[key].name} copiada.` : 'Código seleccionado. Cópialo manualmente.');
  }
  const ownImage = key => QuicNetQr.png(link(own[key].code), NETWORKS[key].caption);
  async function copyImage() {
    const key = network();
    try {
      await navigator.clipboard.write([new ClipboardItem({'image/png':ownImage(key)})]);
      QP.setText('ownCodeFeedback', `Imagen del código ${NETWORKS[key].name} copiada. Pégala donde quieras enviarla.`);
    } catch {
      QP.setText('ownCodeFeedback', `No se pudo copiar la imagen. Usa «${onAndroid() ? 'Compartir' : 'Guardar'}».`);
    }
  }
  async function sendImage() {
    const key = network(), button = $('sendOwnQr');
    button.disabled = true;
    QP.setText('ownCodeFeedback', '');
    try {
      const blob = await ownImage(key);
      if (onAndroid()) {
        const bytes = new Uint8Array(await blob.arrayBuffer());
        // Con Tor activado, el servidor pide antes el aviso de salida.
        await QuicNetExternal.post('/api/app/share-image', {image:btoa(Array.from(bytes, byte => String.fromCharCode(byte)).join(''))});
        return;
      }
      const anchor = document.createElement('a'), url = URL.createObjectURL(blob);
      anchor.href = url; anchor.download = NETWORKS[key].file;
      document.body.append(anchor); anchor.click(); anchor.remove();
      setTimeout(() => URL.revokeObjectURL(url), 10000);
    } catch (error) { QP.setText('ownCodeFeedback', error.message); }
    finally { button.disabled = !own[network()].code; }
  }

  // Lectura. Quien escanea ha elegido a esa persona: se busca sin otro paso, y confiar en ella sigue pidiendo revisión.
  let scan = null;
  const busy = () => $('tokenInput').readOnly;
  function clearResult(message = '') {
    QP.setText('connectFeedback', message);
    $('reviewInvitation').hidden = $('activateTokenTransport').hidden = true;
  }
  function accept(text) {
    const invitation = findInvitation(text);
    if (!invitation || busy()) return false;
    stopScan();
    const input = $('tokenInput');
    input.value = invitation;
    input.dispatchEvent(new Event('input', {bubbles:true}));
    void connectToken();
    return true;
  }

  function stopScan() {
    if (!scan) return false;
    const {stream} = scan;
    scan = null;
    stream?.getTracks().forEach(track => track.stop());
    $('invitationVideo').srcObject = null;
    $('invitationScanner').hidden = true;
    $('invitationForm').hidden = false;
    return true;
  }

  function cameraError(error) {
    if (['NotAllowedError', 'SecurityError'].includes(error?.name))
      return onAndroid() ? 'QuicNet no tiene permiso para usar la cámara. Permítelo en los ajustes de Android o usa «Leer imagen».'
        : 'No hay permiso para usar la cámara. Permítelo en el sistema o usa «Leer imagen».';
    if (['NotFoundError', 'OverconstrainedError'].includes(error?.name)) return 'No se encontró ninguna cámara. Usa «Leer imagen» con una foto del código.';
    return 'No se pudo abrir la cámara. Comprueba que no la use otra aplicación o usa «Leer imagen».';
  }

  async function startScan() {
    if (scan || busy()) return;
    const session = scan = {stream:null}, video = $('invitationVideo');
    clearResult();
    $('invitationForm').hidden = true;
    $('invitationScanner').hidden = false;
    QP.setText('scannerStatus', 'Abriendo la cámara…');
    $('stopInvitationScan').focus({preventScroll:true});
    try {
      if (!navigator.mediaDevices?.getUserMedia) throw new Error('unavailable');
      const stream = await navigator.mediaDevices.getUserMedia({audio:false,
        video:{facingMode:{ideal:'environment'}, width:{ideal:1280}, height:{ideal:720}}});
      if (scan !== session) { stream.getTracks().forEach(track => track.stop()); return; }
      session.stream = stream;
      video.srcObject = stream;
      await video.play();
    } catch (error) {
      if (scan !== session) return;
      stopScan();
      QP.setText('connectFeedback', cameraError(error));
      $('scanInvitationBtn').focus({preventScroll:true});
      return;
    }
    if (scan !== session) return;
    const prompt = 'Encuadra el código QR de la otra persona.';
    QP.setText('scannerStatus', prompt);
    const canvas = document.createElement('canvas'), context = canvas.getContext('2d', {willReadFrequently:true});
    for (let attempt = 0, foreign = 0; scan === session; attempt++) {
      const side = Math.min(video.videoWidth, video.videoHeight);
      if (side) {
        // El mismo cuadrado central que se ve en pantalla.
        canvas.width = canvas.height = Math.min(side, 720);
        context.drawImage(video, (video.videoWidth - side) / 2, (video.videoHeight - side) / 2, side, side, 0, 0, canvas.width, canvas.height);
        const text = QuicNetQrReader.readFrame(context.getImageData(0, 0, canvas.width, canvas.height), attempt);
        if (text) {
          if (accept(text)) return;
          foreign = attempt;
          QP.setText('scannerStatus', 'Este QR no es una invitación de QuicNet.');
        } else if (foreign && attempt - foreign > 15) { foreign = 0; QP.setText('scannerStatus', prompt); }
      }
      await new Promise(resolve => setTimeout(resolve, 90));
    }
  }

  async function readImage(file) {
    if (!file || busy()) return;
    if ($('invitationReceive').hidden) show('add');
    stopScan();
    clearResult('Leyendo la imagen…');
    let message = 'No se encontró ningún código QR en la imagen. Prueba con una más nítida o recortada.';
    try {
      const text = await QuicNetQrReader.readImage(file);
      if (text) { if (accept(text)) return; message = 'Este QR no es una invitación de QuicNet.'; }
    } catch { message = 'No se pudo abrir la imagen.'; }
    QP.setText('connectFeedback', message);
  }
  /** Lee una imagen del portapapeles. Devuelve false si no hay ninguna. */
  async function pasteImage() {
    try {
      for (const item of await navigator.clipboard.read()) {
        const type = item.types.find(value => value.startsWith('image/'));
        if (type) { await readImage(await item.getType(type)); return true; }
      }
    } catch { /* Sin acceso al portapapeles, o vacío. */ }
    return false;
  }
  const imageIn = data => [...(data?.files || [])].find(file => file.type.startsWith('image/'));

  document.addEventListener('DOMContentLoaded', () => {
    const dialog = $('addContactDialog');
    for (const button of document.querySelectorAll('[data-invitation-view]')) button.addEventListener('click', () => show(button.dataset.invitationView));
    for (const button of document.querySelectorAll('[data-own-network]')) button.addEventListener('click', () => { chosen = button.dataset.ownNetwork; renderOwn(); });
    $('ownCode').addEventListener('focus', () => $('ownCode').select());
    $('copyOwnCode').addEventListener('click', copyCode);
    $('copyOwnQr').addEventListener('click', copyImage);
    $('sendOwnQr').addEventListener('click', sendImage);
    $('scanInvitationBtn').addEventListener('click', startScan);
    $('stopInvitationScan').addEventListener('click', () => { stopScan(); $('scanInvitationBtn').focus({preventScroll:true}); });
    const picker = $('invitationImage');
    $('readInvitationImageBtn').addEventListener('click', () => picker.click());
    picker.addEventListener('change', () => { const file = picker.files[0]; picker.value = ''; void readImage(file); });
    dialog.addEventListener('paste', event => {
      const file = imageIn(event.clipboardData);
      if (file) { event.preventDefault(); void readImage(file); }
    });
    dialog.addEventListener('dragover', event => { if (event.dataTransfer?.types.includes('Files')) { event.preventDefault(); event.stopPropagation(); } });
    dialog.addEventListener('drop', event => {
      if (!event.dataTransfer?.types.includes('Files')) return;
      event.preventDefault(); event.stopPropagation();
      void readImage(imageIn(event.dataTransfer));
    });
    dialog.addEventListener('close', stopScan);
    document.addEventListener('visibilitychange', () => { if (document.hidden) stopScan(); });
    QuicMenu.register('#ownQr', () => own[network()].code ? [
      typeof ClipboardItem === 'function' && {label:'Copiar imagen', icon:'ui-icon-copy', action:copyImage},
      {label:onAndroid() ? 'Compartir' : 'Guardar', icon:'ui-icon-download', action:sendImage}
    ] : [], 'Código QR');
  });

  QP.invitationCodes = {render, show, stopScan, pasteImage, selectOwnCode};
})();

/* Foto de cada contacto para las notificaciones del sistema. Windows y Linux no siempre abren el AVIF del perfil, así que
   se dibuja aquí en PNG, redonda y con el logotipo de QuicNet en la esquina, y el programa la guarda para usarla sin ventana. */
(() => {
  const SIDE = 192, endpoint = '/api/app/notice-pictures';
  let known = null, loading = null, running = false, again = false;
  const failed = new Set();

  const isTor = peer => peer.isTor || peer.networkType === 'Tor' || peer.activeTransport?.toLowerCase() === 'tor' || !!peer.onionAddress;
  function contacts(status) {
    const all = new Map();
    for (const peer of [...(status?.peers || []), ...(status?.savedPeers || [])]) if (peer.id && peer.isTrusted) all.set(peer.id, {...all.get(peer.id), ...peer});
    return [...all.values()].slice(0, 512);
  }
  /** Changes when the photo or the initials do. */
  async function versionOf(source) {
    const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(source)));
    return [...digest.slice(0, 8)].map(byte => byte.toString(16).padStart(2, '0')).join('');
  }
  async function load(url) {
    const image = new Image();
    image.src = url;
    await image.decode();
    return image;
  }
  async function draw(peer, photo, badge) {
    const canvas = document.createElement('canvas'), paint = canvas.getContext('2d'), half = SIDE / 2;
    canvas.width = canvas.height = SIDE;
    paint.imageSmoothingQuality = 'high';
    paint.beginPath(); paint.arc(half, half, half, 0, Math.PI * 2);
    paint.save(); paint.clip();
    if (photo) paint.drawImage(await load(photo), 0, 0, SIDE, SIDE);
    else {
      const tor = isTor(peer);
      paint.fillStyle = tor ? '#3d2c50' : '#203d56'; paint.fillRect(0, 0, SIDE, SIDE);
      paint.fillStyle = tor ? '#cfb4ee' : '#80d4ff'; paint.textAlign = 'center'; paint.textBaseline = 'middle';
      paint.font = `600 ${SIDE * .4}px Inter, 'Segoe UI', system-ui, sans-serif`;
      paint.fillText(QP.initials(peer.name), half, half * 1.05);
    }
    paint.restore();
    if (badge) {
      // A gap around the logo keeps it readable over any photo.
      const size = SIDE * .4, x = SIDE - size / 2, y = SIDE - size / 2;
      paint.globalCompositeOperation = 'destination-out';
      paint.beginPath(); paint.arc(x, y, size / 2 + 7, 0, Math.PI * 2); paint.fill();
      paint.globalCompositeOperation = 'source-over';
      paint.fillStyle = '#0e1b2c'; paint.beginPath(); paint.arc(x, y, size / 2, 0, Math.PI * 2); paint.fill();
      const logo = size * .7;
      paint.drawImage(await load('/quicnet-icon.png'), x - logo / 2, y - logo / 2, logo, logo);
    }
    return new Promise((resolve, reject) => canvas.toBlob(blob => blob ? resolve(blob) : reject(new Error('No se pudo dibujar la foto.')), 'image/png'));
  }

  async function update() {
    const status = QP.state.status;
    if (!status || !QP.capabilities) return;
    known ??= await (loading ??= QP.api(endpoint).finally(() => { loading = null; }));
    // Android already puts the logo on the photo.
    const badge = QP.capabilities.platform !== 'android';
    for (const peer of contacts(status)) {
      const tor = isTor(peer), avatar = (tor ? status.torAvatars : status.avatars)?.[peer.id];
      const photo = /^[0-9a-f]{64}$/i.test(avatar || '') ? `/api/profile/avatar/${peer.id}?v=${avatar}${tor ? '&network=tor' : ''}` : '';
      const version = await versionOf(`1|${badge}|${tor}|${photo ? avatar : QP.initials(peer.name)}`);
      if (known[peer.id] === version || failed.has(peer.id + version)) continue;
      try {
        const picture = await draw(peer, photo, badge);
        await QP.api(`${endpoint}?peer=${peer.id}&v=${version}`, {method:'POST', headers:{'Content-Type':'image/png'}, body:picture});
        known[peer.id] = version;
      } catch { failed.add(peer.id + version); /* The notice is shown without a photo. */ }
    }
  }
  async function schedule() {
    if (running) { again = true; return; }
    running = true;
    try { await update(); } catch { /* The next status tries again. */ }
    finally { running = false; if (again) { again = false; setTimeout(schedule, 2000); } }
  }
  let signature = '';
  document.addEventListener('DOMContentLoaded', () => QP.on('status_updated', status => {
    const next = JSON.stringify([!!QP.capabilities, status.avatars, status.torAvatars, contacts(status).map(peer => [peer.id, QP.initials(peer.name)])]);
    if (next === signature) return;
    signature = next;
    // Never at the same time as the first paint of the window.
    setTimeout(schedule, 1500);
  }));
})();

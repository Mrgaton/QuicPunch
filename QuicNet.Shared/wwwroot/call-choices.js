// Sharing and playback choices, kept by the app between sessions. localStorage is only the copy that can be read at once:
// it belongs to the address of the interface, and its port can change from one session to the next.
(globalThis.QuicNetMedia ??= {}).callChoices = (() => {
  const keys = ['qp_screen_config', 'qp_remote_screen_config', 'qp_native_playback'];
  const endpoint = '/api/voice/screen-share/choices';
  const written = new Set(), listeners = new Map();
  let saving = Promise.resolve();

  function read(key) {
    try { return JSON.parse(localStorage.getItem(key)); } catch { return null; }
  }
  function store(key, value) {
    try { localStorage.setItem(key, JSON.stringify(value)); } catch { }
  }
  function send() {
    const values = Object.fromEntries(keys.map(key => [key, read(key)]).filter(([, value]) => value));
    saving = saving.then(() => QP.api(endpoint, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(values) }))
      .catch(error => { QP.toast?.('No se pudo guardar el ajuste: ' + error.message, 'error'); });
  }
  function write(key, value) {
    written.add(key); store(key, value); send();
  }
  // The listener runs when the app kept something other than the copy of this browser.
  function onRestored(key, listener) { listeners.set(key, listener); }

  async function restore() {
    const saved = await QP.api(endpoint).catch(() => null);
    if (!saved || typeof saved !== 'object') return;
    for (const key of keys) {
      if (written.has(key) || !saved[key] || JSON.stringify(saved[key]) === JSON.stringify(read(key))) continue;
      store(key, saved[key]);
      listeners.get(key)?.(saved[key]);
    }
    if (keys.some(key => read(key) && !saved[key])) send();
  }
  return { read, write, onRestored, restore };
})();

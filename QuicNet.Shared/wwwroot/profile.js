/* Edit the display name for the selected network. */
(() => {
  document.addEventListener('DOMContentLoaded', () => {
    const $ = id => document.getElementById(id);
    const form = $('profileForm');
    if (!form) return;
    const input = $('profileDisplayName');
    const message = $('profileSaveStatus');
    const network = $('profileNetwork');
    const isTor = () => network.querySelector('input:checked').value === 'tor';
    const url = () => '/api/profile' + (isTor() ? '?network=tor' : '');
    let busy = false;
    let loaded = false;
    function controls() {
      input.disabled = !loaded;
      input.readOnly = busy;
      $('profileSave').disabled = busy || !loaded;
      $('profileReset').disabled = busy || !loaded;
      $('profileRetry')?.toggleAttribute('disabled', busy);
      // Keep focus on the active radio while the other profile is unavailable.
      for (const option of network.elements) option.disabled = busy && !option.checked;
      form.setAttribute('aria-busy', String(busy));
      $('profileSave').textContent = busy && loaded ? 'Guardando…' : 'Guardar nombre';
    }
    function render(profile) {
      input.value = profile.customName;
      input.placeholder = profile.deviceName;
      $('profileDeviceName').textContent = profile.deviceName;
    }
    async function load() {
      if (busy || loaded) return;
      busy = true;
      controls();
      message.textContent = 'Consultando perfil…';
      try {
        render(await QP.api(url()));
        loaded = true;
        message.textContent = '';
        $('profileRetry')?.toggleAttribute('hidden', true);
      } catch (error) { message.textContent = `No se pudo consultar tu perfil: ${error.message}`; $('profileRetry')?.toggleAttribute('hidden', false); }
      finally { busy = false; controls(); }
    }
    async function save(displayName) {
      if (busy || !loaded) return;
      busy = true; controls(); message.textContent = 'Guardando…';
      try {
        const profile = await QP.api(url(), { method: 'POST', body: JSON.stringify({ displayName }) });
        render(profile);
        message.textContent = `Nombre guardado: ${profile.displayName}`;
        // The profile is already persisted. A separate status refresh must not
        // turn that successful save into an apparent failure or lock the form.
        QP.getStatus(true).catch(error => QP.reportError(error, 'Actualizar el nombre en las demás vistas', 'warn'));
      } catch (error) { message.textContent = error.message; }
      finally { busy = false; controls(); }
    }
    form.addEventListener('submit', event => { event.preventDefault(); save(input.value); });
    $('profileReset').addEventListener('click', () => save(''));
    $('profileRetry')?.addEventListener('click', load);
    network?.addEventListener('change', () => {
      const tor = isTor();
      $('profileNetworkHelp').textContent = tor ? 'El nombre personalizado y la foto se comparten con tus contactos Tor de confianza.' : 'El nombre y la foto que usas en WAN.';
      $('profileNameHelp').textContent = tor ? 'El descubrimiento público muestra tu seudónimo.' : 'Por defecto usamos el nombre de tu equipo.';
      $('profileDefaultNameLabel').textContent = tor ? 'Seudónimo de Tor' : 'Nombre del equipo';
      $('profileReset').textContent = tor ? 'Usar seudónimo' : 'Usar nombre del equipo';
      input.value = input.placeholder = '';
      $('profileDeviceName').textContent = '—';
      loaded = false;
      load();
    });
    QP.on('settings_section_changed', ({ section }) => { if (section === 'profile') load(); });
    QP.on('view_changed', () => { if (QP.currentPage === 'settings') load(); });
    load();
  });
})();

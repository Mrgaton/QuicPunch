/* Categories keep every control mounted, so changing sections never loses edits. */
(() => {
  document.addEventListener('DOMContentLoaded', () => {
    const root = document.getElementById('view-settings');
    const tabs = [...root.querySelectorAll('[data-settings-section]')];
    const picker = document.getElementById('settingsCategory');
    const panels = [...root.querySelectorAll('[data-settings-panel]')];
    const diagnostics = [...root.querySelectorAll('[data-group="diagtabs"]')];
    for (const [index, button] of diagnostics.entries()) {
      button.addEventListener('keydown', event => {
        const next = {ArrowLeft:(index + diagnostics.length - 1) % diagnostics.length,
          ArrowRight:(index + 1) % diagnostics.length, Home:0, End:diagnostics.length - 1}[event.key];
        if (!Number.isInteger(next)) return;
        event.preventDefault();
        diagnostics[next].focus();
        diagnostics[next].click();
      });
      button.addEventListener('click', () => {
        const url = new URL(location.href);
        if (url.searchParams.get('section') !== 'diagnostics') return;
        if (index === 0) url.searchParams.delete('tab');
        else url.searchParams.set('tab', button.dataset.subtab);
        if (url.href !== location.href) history.replaceState(history.state, '', url);
      });
    }
    function select(section, updateUrl = false) {
      if (!tabs.some(tab => tab.dataset.settingsSection === section)) section = 'profile';
      for (const tab of tabs) {
        const active = tab.dataset.settingsSection === section;
        tab.setAttribute('aria-selected', String(active));
        tab.tabIndex = active ? 0 : -1;
      }
      for (const panel of panels) panel.hidden = panel.dataset.settingsPanel !== section;
      picker.value = section;
      document.getElementById('appBehaviorForm').hidden = !['startup', 'notifications'].includes(section);
      document.getElementById('settingsBehaviorTitle').textContent = section === 'startup' ? 'Inicio y segundo plano' : 'Notificaciones';
      if (section === 'diagnostics') document.getElementById('networkDiagnostics').open = true;
      if (updateUrl) {
        const url = new URL(location.href);
        url.searchParams.delete('tab');
        const active = diagnostics.find(button => button.classList.contains('active'));
        if (section === 'diagnostics' && active && active !== diagnostics[0]) url.searchParams.set('tab', active.dataset.subtab);
        if (section === 'profile') url.searchParams.delete('section');
        else url.searchParams.set('section', section);
        if (url.href !== location.href) history.pushState({ page: 'settings' }, '', url);
        window.scrollTo({ top: 0, behavior: 'instant' });
      }
      QP.emit('settings_section_changed', { section });
    }
    for (const tab of tabs) {
      tab.addEventListener('click', () => select(tab.dataset.settingsSection, true));
      tab.addEventListener('keydown', event => {
        const index = tabs.indexOf(tab);
        const next = event.key === 'ArrowDown' ? (index + 1) % tabs.length :
          event.key === 'ArrowUp' ? (index + tabs.length - 1) % tabs.length :
          event.key === 'Home' ? 0 : event.key === 'End' ? tabs.length - 1 : -1;
        if (next < 0) return;
        event.preventDefault();
        tabs[next].focus();
        select(tabs[next].dataset.settingsSection, true);
      });
    }
    picker.addEventListener('change', () => select(picker.value, true));
    const fromUrl = () => {
      const query=new URLSearchParams(location.search);select(query.get('section'));
      if (query.get('section') === 'diagnostics') {
        const chosen = diagnostics.find(button => button.dataset.subtab === query.get('tab')) || diagnostics[0];
        chosen.click();
        if (chosen.dataset.subtab === 'tab-activity-logs') {
          const logs = document.getElementById('logs');
          logs.focus({preventScroll:true});
          chosen.scrollIntoView({block:'nearest'});
        }
      }
    };
    QP.on('view_changed', ({ page }) => { if (page === 'settings') fromUrl(); });
    fromUrl();
  });
})();

(() => {
  let pending = null;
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

  window.confirmTorDiscoveryRisk = () => {
    if (pending) return pending;
    pending = new Promise(resolve => {
      const opener = document.activeElement;
      let accepted = false;
      const dialog = element('dialog', 'tor-discovery-warning');
      dialog.setAttribute('aria-labelledby', 'torDiscoveryRiskTitle');
      dialog.setAttribute('aria-describedby', 'torDiscoveryRiskText');
      const title = element('h2', '', 'Privacidad del descubrimiento por Tor');
      title.id = 'torDiscoveryRiskTitle';
      const text = element('p', '', 'Nostr recibirá tu dirección .onion, tu seudónimo Tor y la hora de publicación. Los anuncios viajan por Tor. Si también anuncias tu conexión directa, un observador podría comparar los horarios y asociar tu servicio Tor con la IP pública anunciada por esa conexión. Los servidores de Nostr pueden conservar los anuncios.');
      text.id = 'torDiscoveryRiskText';
      const advice = element('p', 'tor-discovery-advice', 'Si necesitas anonimato, mantenlo desactivado y comparte tu invitación Tor por un canal de confianza.');
      const label = element('label', 'tor-discovery-acknowledgement');
      const checkbox = element('input'); checkbox.type = 'checkbox';
      label.append(checkbox, element('span', '', 'Acepto publicar estos datos en Nostr.'));
      const actions = element('div', 'dialog-actions');
      const cancel = button('Mantener desactivado', '', () => dialog.close());
      const enable = button('Activar descubrimiento Tor', 'danger', () => {
        if (!checkbox.checked) return;
        accepted = true; dialog.close();
      });
      enable.disabled = true;
      checkbox.addEventListener('change', () => { enable.disabled = !checkbox.checked; });
      actions.append(cancel, enable); dialog.append(title, text, advice, label, actions);
      dialog.addEventListener('close', () => {
        dialog.remove(); pending = null;
        if (opener?.isConnected) opener.focus({preventScroll:true});
        resolve(accepted);
      }, {once:true});
      document.body.append(dialog); dialog.showModal(); cancel.focus();
    });
    return pending;
  };
  if (window.QP) QP.confirmTorDiscoveryRisk = window.confirmTorDiscoveryRisk;
})();

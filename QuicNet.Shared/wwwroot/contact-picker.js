// The existing select remains the owner of eligibility, identity keys and form values.
(() => {
  const clean = value => String(value || '').normalize('NFD').replace(/\p{M}/gu,'').toLocaleLowerCase('es');
  const compare = new Intl.Collator('es',{sensitivity:'base',numeric:true});
  const el = (tag, cls, text) => QP.el(tag, cls, text);
  const pickers = new Map();
  const id = key => document.getElementById(key);
  function mount(select) {
    if (!select) return;
    const trigger = el('button','select peer-choice');
    trigger.type = 'button';
    trigger.setAttribute('aria-haspopup','dialog');
    const label = document.querySelector('label[for="'+select.id+'"]');
    trigger.id = select.id + 'Choose';
    if (label) label.htmlFor = trigger.id;
    select.classList.add('peer-choice-source');
    select.tabIndex = -1;
    select.setAttribute('aria-hidden','true');
    select.after(trigger);
    const dialog = el('dialog','peer-picker');
    dialog.setAttribute('aria-label','Elegir contacto');
    const head = el('div','picker-head');
    const close = el('button','btn sm','Cancelar');
    close.type = 'button';
    close.onclick = () => dialog.close();
    head.append(el('h2','',select.id === 'virtualDevicePeer' ? 'Dispositivo de origen' : 'Elegir contacto'),close);
    const query = el('input','input');
    query.type = 'search';
    query.placeholder = 'Buscar por nombre o dispositivo';
    query.setAttribute('aria-label',query.placeholder);
    query.setAttribute('role','combobox');
    query.setAttribute('aria-expanded','true');
    query.setAttribute('aria-autocomplete','list');
    const result = el('div','picker-count');
    result.setAttribute('role','status');
    const list = el('div','picker-list');
    list.setAttribute('role','listbox');
    list.setAttribute('aria-label','Contactos');
    list.id = select.id + 'Options';
    query.setAttribute('aria-controls',list.id);
    dialog.append(head,query,result,list);
    if (select.id === 'diskPersonFilter') {
      const all = el('button','btn','Todos los contactos');
      all.type = 'button';
      all.onclick = () => choose({key:''});
      dialog.append(all);
    }
    let options = [], active = '', selected = '', matches = [], limit = 60;
    function describe(host, item) {
      const avatar = el('span','avatar picker-avatar');
      QP.paintAvatar(avatar,{ ...item.peer, name:item.name });
      const copy = el('span','picker-copy');
      copy.append(el('strong','',item.name),el('small','',item.detail));
      host.append(avatar,copy);
    }
    function highlight(index, scroll) {
      index = Math.min(matches.length-1,Math.max(0,index));
      active = matches[index]?.key || '';
      if (index >= list.children.length) { limit = index+60; draw(); }
      list.querySelector('.is-active')?.classList.remove('is-active');
      const current = list.children[index];
      if (!current) return query.removeAttribute('aria-activedescendant');
      current.classList.add('is-active');
      query.setAttribute('aria-activedescendant',current.id);
      if (scroll) current.scrollIntoView({block:'nearest'});
    }
    function choose(item) {
      if (!item || select.disabled || ![...select.options].some(o => o.value === item.key && !o.disabled)) return;
      select.value = item.key;
      dialog.close();
      select.dispatchEvent(new Event('change',{bubbles:true}));
      sync();
    }
    function draw() {
      const term = clean(query.value.trim());
      matches = options.filter(o => o.search.includes(term));
      const position = Math.max(0,matches.findIndex(o => o.key === active));
      limit = Math.max(limit,position+1);
      const rows = matches.slice(0,limit).map((item,i) => {
        const row = el('div','picker-row');
        row.id = list.id+'-'+i;
        row.setAttribute('role','option');
        row.setAttribute('aria-selected',String(item.key === selected));
        row.setAttribute('aria-posinset',i+1);
        row.setAttribute('aria-setsize',matches.length);
        describe(row,item);
        row.onclick = () => choose(item);
        return row;
      });
      list.replaceChildren(...rows);
      result.textContent = matches.length ? (matches.length === 1 ? '1 contacto' : matches.length+' contactos') :
        options.length ? 'Sin coincidencias. Prueba otro nombre.' : 'No hay contactos disponibles.';
      highlight(position,false);
    }
    function description(peer,state) {
      return [peer.isQuicConnected ? 'Conectado' : QP.userPresence?.(peer,state)?.label || 'Sin conexión',
        peer.deviceName || (peer.isTor || peer.networkType === 'Tor' ? 'Tor' : select.id === 'virtualDevicePeer' ? '' : peer.networkType?.toUpperCase()),
        Number.isFinite(peer.ping) && select.id === 'speedTestPeerSelect' ? peer.ping + ' ms' : ''].filter(Boolean).join(' · ');
    }
    let triggerKey = null;
    function sync(full = false) {
      const state = QP.state.status || {};
      selected = select.value;
      trigger.disabled = select.disabled;
      const source = select.selectedOptions[0];
      if (!dialog.open && full !== true) {
        const peer = selected && [...(state.peers || []),...(state.savedPeers || [])]
          .find(p => p.id === selected || p.certHash === selected);
        const name = peer?.savedName || peer?.name || source?.textContent || 'Elegir contacto';
        const detail = peer ? description(peer,state) + (source?.textContent.endsWith(' · '+selected.slice(-6)) ? ' · '+selected.slice(-6) : '') : '';
        const key = JSON.stringify([selected,name,detail,state.avatars?.[peer?.id],state.torAvatars?.[peer?.id]]);
        if (key === triggerKey) return;
        triggerKey = key;
        trigger.replaceChildren();
        if (peer) describe(trigger,{peer,name,detail});
        else trigger.textContent = name;
        trigger.setAttribute('aria-label',(label?.textContent || 'Contacto')+' · '+name+(detail ? ' · '+detail : ''));
        return;
      }
      triggerKey = null;
      const peers = new Map();
      for (const p of [...(state.savedPeers || []),...(state.peers || [])]) {
        const record = {...peers.get(p.certHash),...p};
        for (const k of [p.certHash,p.id]) if (k) peers.set(k,record);
      }
      trigger.replaceChildren();
      const rank = new Map(options.map((entry,i)=>[entry.key,i]));
      options = [...select.options].filter(o=>o.value && !o.disabled).map(o=>{
        const peer = peers.get(o.value) || {};
        const name = peer.savedName || peer.name || o.textContent;
        const presence = QP.userPresence?.(peer,state);
        const order = peer.isQuicConnected ? 0 : presence?.state === 'available' ? 1 : presence?.state === 'connecting' ? 2 : 3;
        const detail = description(peer,state);
        return {key:o.value,peer,name,order,detail,search:clean([name,peer.name,peer.deviceName,peer.savedName].join(' '))};
      });
      const counts = new Map();
      for(const row of options) counts.set(clean(row.name),(counts.get(clean(row.name))||0)+1);
      for(const row of options) if(counts.get(clean(row.name))>1) {
        row.detail += ' · '+row.key.slice(-6);
        row.search += ' '+clean(row.key.slice(-6));
      }
      if (dialog.open) options.sort((a,b)=>(rank.get(a.key)??Infinity)-(rank.get(b.key)??Infinity));
      else options.sort((a,b)=>a.order-b.order||compare.compare(a.name,b.name)||a.key.localeCompare(b.key));
      const chosen = options.find(o=>o.key===selected);
      if(chosen) describe(trigger,chosen);
      else trigger.textContent = select.selectedOptions[0]?.textContent || 'Elegir contacto';
      trigger.setAttribute('aria-label',(label?.textContent || 'Contacto')+' · '+trigger.textContent);
      if (dialog.open) draw();
    }
    trigger.onclick = () => {
      sync(true);
      (trigger.closest('dialog[open],.modal-backdrop') || document.body).append(dialog);
      query.value = ''; active = selected; limit = 60;
      draw(); dialog.showModal(); query.focus();
      highlight(Math.max(0,matches.findIndex(o=>o.key===active)),true);
    };
    dialog.onclose = () => { dialog.remove(); matches = []; options = []; list.replaceChildren(); if (trigger.isConnected && !trigger.disabled) trigger.focus({preventScroll:true}); };
    query.oninput = () => { active = ''; limit = 60; draw(); list.scrollTop = 0; };
    list.onscroll = () => { if (limit < matches.length && list.scrollTop + list.clientHeight >= list.scrollHeight - 80) { limit += 60; draw(); } };
    query.onkeydown = e => {
      if (e.isComposing) return;
      const pos = matches.findIndex(o=>o.key === active);
      if (e.key === 'Tab') { dialog.close(); return; }
      if (e.key === 'Enter') {e.preventDefault();choose(matches[pos]);}
      if (['ArrowDown','ArrowUp'].includes(e.key)) { e.preventDefault(); highlight(pos+(e.key==='ArrowDown'?1:-1),true); }
    };
    QP.on('view_changed',() => { if (dialog.open) dialog.close(); });
    select.addEventListener('change',sync);
    QP.on('status_updated', () => { if (dialog.open) sync(); });
    new MutationObserver(sync).observe(select,{childList:true,attributes:true,attributeFilter:['disabled']});
    pickers.set(select.id,sync);
    sync();
  }
  // Android's Back button closes the topmost thing first, and a menu is always above a dialog.
  QP.dismissWorkflowDialog = () => {
    if (QuicMenu.isOpen) { QuicMenu.close(); return true; }
    if (globalThis.EmojiPicker?.isOpen()) { EmojiPicker.close(true); return true; }
    if (QP.invitationCodes?.stopScan()) return true;
    const current = [...document.querySelectorAll('dialog[open]')].at(-1);
    if (!current?.matches('.add-contact-dialog,.peer-picker,.speed-report,.reaction-details,.speech-dialog')) return false;
    current.close();
    return true;
  };
  QP.syncPeerChoice = key => pickers.get(key)?.();
  document.addEventListener('DOMContentLoaded',()=>{
    for(const key of ['diskRecipient','diskGrantRecipient','diskPersonFilter','diskDevice','virtualDevicePeer','speedTestPeerSelect']) mount(id(key));
  });
})();

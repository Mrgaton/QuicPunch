/* Pools privados de descubrimiento: la lista de Privacidad y la entrada con una invitación pegada en cualquier sitio.
   Los miembros se encuentran entre sí; confiar en cada uno sigue siendo una decisión aparte. */
(() => {
  const NETWORK = {wan:'Conexión directa', tor:'Tor'};
  const isInvitation = text => /^qp:\/\/pool\//i.test(String(text || '').trim());
  const request = body => QP.api('/api/pools', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(body)});
  const SEEN = {
    wan:'Sus miembros verán tu nombre, tu identidad directa y tu dirección IP.',
    tor:'Sus miembros verán tu seudónimo, tu identidad Tor y tu dirección .onion, pero no tu IP.'
  };
  let refresh = async () => {};

  // Devuelve true si se ha entrado. Los errores los enseña quien llama.
  async function join(text) {
    const pool = await request({action:'preview', invitation:text});
    if (pool.member) { QP.toast(`Ya estás en «${pool.name}».`); return true; }
    const accepted = await QP.confirmAction({title:`¿Entrar en «${pool.name}»?`, confirmLabel:'Entrar',
      message:`Pool privado por ${NETWORK[pool.network]}. ${SEEN[pool.network]} Entra solo si confías en quien te ha invitado: cualquiera que tenga la invitación es miembro.`});
    if (!accepted) return false;
    await request({action:'join', invitation:text});
    QP.toast(`Has entrado en «${pool.name}».`);
    await refresh();
    return true;
  }
  QP.pools = {isInvitation, join};

  document.addEventListener('DOMContentLoaded', () => {
    const get = id => document.getElementById(id);
    const list = get('poolList'), feedback = get('poolFeedback'), create = get('poolCreate'), enter = get('poolJoin');
    if (!list) return;
    let busy = false, drawn = '', loadedAt = 0;

    const say = (text, state = '') => { feedback.textContent = text; feedback.dataset.state = state; };
    async function run(work) {
      if (busy) return;
      busy = true;
      for (const control of get('privatePools').querySelectorAll('button')) control.disabled = true;
      say('');
      try { await work(); }
      catch (error) { say(error.message, 'error'); }
      finally {
        busy = false;
        for (const control of get('privatePools').querySelectorAll('button')) control.disabled = false;
      }
    }

    async function share(info, done) {
      const copied = await QP.copy(info.invitation, {notify:false});
      get('poolInvitationRow').hidden = copied;
      if (!copied) { get('poolInvitation').value = info.invitation; get('poolInvitation').focus(); get('poolInvitation').select(); }
      say(`${done} ${copied ? 'Invitación copiada' : 'Copia la invitación'}: envíala por un canal de confianza, porque quien la tenga es miembro.`);
    }

    function describe(pool) {
      if (pool.paused) return 'En pausa: ni te anuncias ni buscas aquí.';
      if (!pool.networkActive) return `En espera: activa ${pool.network === 'tor' ? 'Tor' : 'la conexión directa'} para usarlo.`;
      if (!pool.connectedRelays) return 'Conectando con los servidores…';
      if (!pool.members.length) return 'Nadie más por ahora.';
      const names = pool.members.slice(0, 4).map(member => (member.name || 'Sin nombre') + (member.contact ? '' : ' (no guardado)'));
      return `Ahora: ${names.join(', ')}${pool.members.length > 4 ? ` y ${pool.members.length - 4} más` : ''}.`;
    }

    function row(pool) {
      const item = QP.el('div', 'set-row'), copy = QP.el('div', 'set-copy'), actions = QP.el('div', 'set-actions');
      item.dataset.pool = pool.id;
      const status = QP.el('small', 'set-state', describe(pool));
      copy.append(QP.el('strong', '', pool.name), QP.el('small', '', NETWORK[pool.network]), status);
      const button = (label, style, work) => {
        const node = QP.button(label, style, () => run(work));
        node.setAttribute('aria-label', `${label}: ${pool.name}`);
        return node;
      };
      const change = action => async () => {
        await request({action, id:pool.id});
        get('poolInvitationRow').hidden = true; get('poolInvitation').value = '';
        await load();
      };
      actions.append(
        button('Invitar', '', async () => share(await request({action:'invite', id:pool.id}), '')),
        button(pool.paused ? 'Reanudar' : 'Pausar', 'ghost', change(pool.paused ? 'resume' : 'pause')),
        button('Renovar clave', 'ghost', async () => {
          if (!await QP.confirmAction({title:`¿Renovar la clave de «${pool.name}»?`, confirmLabel:'Renovar clave', danger:true,
            message:'Sirve para dejar fuera a alguien. Tendrás que enviar la invitación nueva a todos los que se queden, y hasta que la usen no os encontraréis en este pool. Quien se vaya conserva la identidad y la última dirección que vio de ti: si no quieres que conecte, bloquéalo también.'})) return;
          const info = await request({action:'renew', id:pool.id});
          await load();
          await share(info, 'Clave renovada.');
        }),
        button('Salir', 'ghost', async () => {
          if (!await QP.confirmAction({title:`¿Salir de «${pool.name}»?`, confirmLabel:'Salir', danger:true,
            message:'Dejarás de anunciarte a sus miembros. Para volver necesitarás otra invitación. Tus contactos guardados no cambian.'})) return;
          await change('leave')();
        }));
      item.append(copy, actions);
      return item;
    }

    async function load() {
      const state = await QP.api('/api/pools');
      loadedAt = Date.now();
      const next = JSON.stringify(state);
      if (next === drawn) return;
      drawn = next;
      // Las actualizaciones llegan solas: se conserva el botón que tuviera el foco.
      const focused = list.contains(document.activeElement) ? document.activeElement.getAttribute('aria-label') : null;
      list.replaceChildren(...(state.pools || []).map(row));
      list.hidden = !state.pools?.length;
      if (focused) [...list.querySelectorAll('button')].find(node => node.getAttribute('aria-label') === focused)?.focus();
      if (busy) for (const control of list.querySelectorAll('button')) control.disabled = true;
      if (state.fault) say(state.fault, 'error');
    }
    refresh = load;

    create.addEventListener('submit', event => {
      event.preventDefault();
      run(async () => {
        const info = await request({action:'create', name:get('poolName').value, network:get('poolNetwork').value});
        create.reset();
        await load();
        await share(info, `«${info.name}» creado.`);
      });
    });
    enter.addEventListener('submit', event => {
      event.preventDefault();
      run(async () => { if (await join(get('poolCode').value)) enter.reset(); });
    });

    const visible = () => list.closest('[data-settings-panel]')?.checkVisibility?.() ?? !list.closest('[hidden]');
    const update = () => { if (!busy && visible() && Date.now() - loadedAt > 4000) { loadedAt = Date.now(); load().catch(() => {}); } };
    QP.on('status_updated', update);
    get('settings-tab-privacy')?.addEventListener('click', () => { loadedAt = 0; setTimeout(update); });
    update();
  });
})();

(() => {
  const $ = id => document.getElementById(id);
  let peer = '', shares = [], selected = null, exploring = false, path = '', skip = 0, generation = 0, busy = false, poll = null, mountUrl = null;
  let cancelled = false, polling = false;
  let navigating = false;
  let pathContext = null;
  let byPerson = false, accessDraft = null, fileForGrant = null;
  let sharesRendered, filesRendered;
  let automaticPending = false;
  let contactsLoaded = false;
  const android = () => !!window.__qp_is_android || QP.state.status?.platform === 'android';
  const canWrite = () => !navigating && selected && !selected.singleFile && !selected.volumeUnavailable && (!peer || selected.writable) && !exploring;
  const depositing = () => !!peer && !!selected?.uploadOnly;
  const permissionLabel = share => share.uploadOnly ? 'Solo depósito' : share.writable ? 'Lectura y escritura' : 'Solo lectura';
  const unavailable = 'El disco está desconectado. El acceso sigue guardado.';
  const fileSize = new Intl.NumberFormat('es', {maximumFractionDigits:1});
  const sizeLabel = bytes => {
    const exponent = Math.min(3, Math.floor(Math.log(Math.max(1, bytes)) / Math.log(1024)));
    return fileSize.format(bytes / 1024 ** exponent) + ' ' + ['B', 'KiB', 'MiB', 'GiB'][exponent];
  };
  const node = (tag, text, cls) => { const n = document.createElement(tag); n.textContent = text; if (cls) n.className = cls; return n; };
  const status = (text, error = false) => {
    const region = $('diskStatus');
    if (region.textContent !== text) region.textContent = text;
    region.dataset.error = String(error);
  };
  const button = (text, fn) => { const b = node('button', text, 'btn sm'); b.type = 'button'; b.addEventListener('click', () => run(fn)); return b; };
  function showSharing(open) {
    $('diskQuickPanel').hidden = !open;
    $('diskShareToggle').setAttribute('aria-expanded', String(open));
    $('diskShareToggleLabel').textContent = open ? 'Cerrar opciones' : 'Compartir archivos';
  }
  const expiresAfter = input => Number(input.value) ? new Date(Date.now() + Number(input.value) * 3600000).toISOString() : null;
  const recipientName = hash => [...$('diskRecipient').options].find(o => o.value === hash)?.textContent || 'Contacto autorizado';
  const filteredContact = () => {
    const hash = $('diskPersonFilter').value;
    return QP.state.status?.savedPeers?.find(p => p.certHash === hash && p.isTrusted !== false);
  };
  async function run(fn) { try { await fn(); } catch (e) { status(e.message, true); } }
  async function op(request, target = peer) {
    const result = await QP.api('/api/virtual-disk/operation', {method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({peerId:target || null,request})}).catch(error => {
      error.code ??= error.details?.code;
      throw error;
    });
    if (!result.success) { const error = Error(result.error || 'Operación denegada'); error.code = result.code; throw error; }
    return result;
  }
  function contacts(snapshot) {
    const devices = $('diskDevice'), recipients = $('diskRecipient');
    if (!snapshot || !devices || busy || navigating) return;
    contactsLoaded = true;
    const trusted = [...new Map([...(snapshot?.peers || []), ...(snapshot?.savedPeers || [])].filter(p => p.isTrusted !== false && p.certHash).map(p => [p.certHash,p])).values()];
    const old = devices.value, recipient = recipients.value, person = $('diskPersonFilter').value;
    devices.replaceChildren(new Option('Este dispositivo', '')); recipients.replaceChildren(new Option('Elige un contacto', ''));
    trusted.forEach(p => { devices.add(new Option(p.name || p.savedName || 'Contacto', p.id)); recipients.add(new Option(p.name || p.savedName || 'Contacto', p.certHash)); });
    if ([...devices.options].some(o => o.value === old)) devices.value = old;
    else if (old && peer === old) {
      peer = ''; generation++; selected = null; exploring = false; path = ''; shares = [];
      $('diskFiles').replaceChildren(node('p','El equipo seleccionado ya no está disponible. Elige otro equipo para continuar.','muted'));
      renderShares(); status('El equipo seleccionado ya no está disponible. Se muestran las carpetas de este dispositivo.');
      run(refresh);
    }
    if ([...recipients.options].some(o => o.value === recipient)) recipients.value = recipient;
    if (!trusted.length) recipients.replaceChildren(new Option('No hay contactos autorizados', ''));
    $('diskGrantRecipient').replaceChildren(...[...recipients.options].map(o => o.cloneNode(true)));
    $('diskPersonFilter').replaceChildren(new Option('Todos los contactos', ''), ...[...recipients.options].filter(o => o.value).map(o => o.cloneNode(true)));
    if ([...$('diskPersonFilter').options].some(o => o.value === person)) $('diskPersonFilter').value = person;
    controls();
  }
  async function refresh(refreshFiles = false) {
    if (navigating) return;
    const epoch = generation, target = peer;
    const result = await op({operation:'shares'}, target);
    if (epoch !== generation) return;
    shares = result.shares || [];
    $('diskExplore').hidden = !result.canExplore;
    if (exploring && !result.canExplore) { exploring = false; path = ''; $('diskFiles').replaceChildren(); }
    if (selected) {
      selected = shares.find(s => s.id === selected.id) || null;
      if (!selected) { path = ''; $('diskFiles').replaceChildren(node('p','El acceso ha caducado o ha sido revocado.')); }
    }
    renderShares(); controls();
    if (!exploring && !selected) status('');
    else status(exploring ? 'Exploración de administrador.' : selected.volumeUnavailable ? unavailable : permissionLabel(selected) + (peer ? '.' : ' para el contacto.'));
    if (refreshFiles && selected && !exploring && skip <= 200) await list(false, true);
  }
  async function pollVisibleDisk() {
    if (document.hidden || document.body.dataset.page !== 'virtual-disk' || busy || navigating || polling || $('diskAccessDialog').open) return;
    polling = true;
    try { await run(() => refresh(true)); }
    finally { polling = false; }
  }
  async function enter(url = location.href) {
    if (busy) return;
    const receivedShare = new URL(url, location.origin).searchParams.get('share');
    if (receivedShare) {
      peer = ''; $('diskDevice').value = ''; generation++; selected = null; exploring = false; path = '';
      await refresh(); selected = shares.find(s => s.id === receivedShare) || null;
      if (selected) { await list(); renderShares(); }
      return;
    }
    const requested = new URL(url, location.origin).searchParams.get('shareWith');
    const contact = [...(QP.state.status?.peers || []), ...(QP.state.status?.savedPeers || [])].find(p => p.id === requested && p.isTrusted !== false);
    if (contact?.certHash) {
      peer = ''; $('diskDevice').value = ''; $('diskRecipient').value = contact.certHash;
      showSharing(true);
      generation++; selected = null; exploring = !android(); path = '';
      await refresh(); if (exploring) await list(); status('Elige archivos o una carpeta para compartir con '+(contact.name || 'este contacto')+'.');
    } else await refresh();
  }
  function renderShares() {
    const person = byPerson && !peer ? $('diskPersonFilter').value : '';
    const snapshot = JSON.stringify([peer, byPerson, person, selected?.id, busy, navigating, android(), shares, shares.map(s => recipientName(s.recipient))]);
    if (snapshot === sharesRendered) return;
    sharesRendered = snapshot;
    $('diskShares').replaceChildren();
    const visible = shares.filter(s => !person || s.recipient === person);
    if (!peer) {
      visible.sort((a, b) => {
        const byName = (a.name || '').localeCompare(b.name || '', 'es');
        return byPerson
          ? recipientName(a.recipient).localeCompare(recipientName(b.recipient), 'es') || a.recipient.localeCompare(b.recipient) || byName
          : byName || (a.root || '').localeCompare(b.root || '', 'es') || recipientName(a.recipient).localeCompare(recipientName(b.recipient), 'es');
      });
    }
    if (!visible.length) {
      const empty = node('p', '', 'disk-empty-state disk-empty-folder');
      empty.append(
        node('strong', person ? 'Sin accesos vigentes' : 'Aún no hay recursos compartidos'),
        node('span', person ? 'Selecciona otro contacto.' : peer
          ? 'Pide al contacto que comparta una carpeta contigo.'
          : 'Comparte archivos o selecciona otro equipo.')
      );
      $('diskShares').append(empty);
    }
    let group;
    visible.forEach(s => {
      if (byPerson && !peer && group !== s.recipient) {
        group = s.recipient;
        $('diskShares').append(node('h3', recipientName(group), 'disk-person-heading'));
      }
      const row = node('div', '', 'disk-share'); row.dataset.selected = String(selected?.id === s.id);
      const choose = button(s.name, async () => { if (busy) return; await navigate('', s, false); }); choose.classList.add('disk-name');
      if (selected?.id === s.id) choose.setAttribute('aria-current', 'true');
      choose.disabled = busy || navigating;
      choose.append(node('small', permissionLabel(s) + (s.allowDelete ? ' · Permite borrar' : '') + (s.expiresUtc ? ' · Hasta ' + new Date(s.expiresUtc).toLocaleString() : ' · Hasta revocar')));
      if (s.volumeUnavailable) choose.append(node('small', 'Disco desconectado', 'disk-offline'));
      if (!peer) {
        if (!byPerson) choose.append(node('small', 'Para '+recipientName(s.recipient)));
        choose.append(node('small', s.root || ''));
      }
      row.append(choose);
      if (!peer) row.append(button('Editar acceso', () => {
        if (busy || navigating) return;
        accessDraft = s;
        $('diskAccessTarget').textContent = s.name + ' · ' + recipientName(s.recipient) + ' · ' + permissionLabel(s);
        $('diskAccessPermission').value = s.uploadOnly ? 'deposit' : s.writable ? 'write' : 'read';
        $('diskAccessPermission').options.namedItem('diskDepositPermission').hidden = !s.uploadOnly;
        $('diskAccessPermission').disabled = !!(s.singleFile || s.uploadOnly);
        $('diskAccessDelete').checked = s.allowDelete;
        $('diskAccessDelete').disabled = !s.writable || s.uploadOnly;
        $('diskAccessExpiry').value = 'keep';
        $('diskAccessDialog').showModal();
      }));
      if (!peer || s.administratorGrant) row.append(button('Revocar', async () => {
        if (busy || navigating) return;
        const target = peer;
        if (!await QP.confirmAction({title:'¿Revocar el acceso?',message:'Se cerrarán las transferencias abiertas de «' + s.name + '».',confirmLabel:'Revocar acceso',danger:true})) return;
        await op({operation:'revoke',shareId:s.id},target);
        if (target === peer) await refresh();
      }));
      if (!android() && !s.volumeUnavailable && (!peer || !s.uploadOnly)) row.append(button('Montar unidad', async () => {
        const result = await QP.api('/api/virtual-disk/mount',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({peerId:peer||null,shareId:s.id,native:!window.__qp_is_android})});
        if (result.success === false || !result.mountUrl) throw Error(result.error || 'No se pudo conectar la unidad. Puedes abrir los archivos desde esta vista.');
        mountUrl = result.mountUrl; $('diskMountPanel').hidden = false; $('diskMountPath').value = result.nativePath || result.mountUrl;
        $('diskMountStatus').textContent = result.code === 'Mounted' ? 'Unidad conectada en el explorador del sistema.' : 'Abre esta dirección con un cliente WebDAV local. Si Windows no conecta, utiliza la vista de archivos.';
      }));
      $('diskShares').append(row);
    });
  }
  function controls() {
    const locked = busy || navigating;
    // Polls must not replace an unfinished path, including after focus moves away.
    const context = JSON.stringify([peer, selected?.id, exploring, path, generation]);
    if (context !== pathContext) { $('diskPath').value = path; pathContext = context; }
    $('diskGrantPanel').hidden = !exploring || (!path && !fileForGrant);
    $('diskGrantJump').hidden = $('diskGrantPanel').hidden;
    $('diskGrantJump').disabled = locked;
    $('diskGrantRemoteHelp').hidden = !peer;
    $('diskGrantRecipientField').hidden = !!peer;
    $('diskGrantRecipient').value = $('diskRecipient').value;
    $('diskGrantRecipient').disabled = locked;
    $('diskShareToggle').hidden = !!peer;
    $('diskConnect').hidden = !peer;
    if (peer && !$('diskQuickPanel').hidden) showSharing(false);
    $('diskOrganize').hidden = !!peer;
    $('diskPersonFilterField').hidden = !byPerson;
    $('diskByResource').setAttribute('aria-pressed', String(!byPerson));
    $('diskByPerson').setAttribute('aria-pressed', String(byPerson));
    const contact = filteredContact();
    const isAdmin = contact?.profile === 'administrator';
    $('diskAutomaticPanel').hidden = !byPerson || !!peer || !contact;
    $('diskAutomatic').disabled = locked || automaticPending || isAdmin;
    if (!automaticPending) $('diskAutomatic').checked = isAdmin || !!contact?.automaticPermissions?.includes('virtual-disk');
    $('diskAutomaticHelp').textContent = isAdmin ? 'Ya puede conectar por su perfil de administrador.' : 'Se aplican los permisos de cada recurso.';
    $('diskPickFolder').hidden = !android();
    $('diskUploadLabel').hidden = !canWrite() || locked;
    $('diskFolderUploadLabel').hidden = !canWrite() || locked || android() || depositing();
    $('diskDropHint').hidden = !canWrite() || android();
    $('diskMkdir').hidden = !canWrite() || locked || depositing();
    const canBrowse = (!!selected && !selected.singleFile && !depositing()) || exploring, hasRecipient = !!$('diskRecipient').value;
    $('diskPathForm').hidden = !canBrowse;
    $('diskUp').hidden = !canBrowse;
    $('diskUp').disabled = locked || !canBrowse || !path;
    const file = exploring ? fileForGrant : null;
    $('diskGrantJump').textContent = file ? 'Compartir este archivo' : 'Compartir esta ubicación';
    $('diskFilesLocation').textContent = exploring ? 'Exploración del equipo' : selected?.name || '';
    $('diskFilesLocation').hidden = !selected && !exploring;
    $('diskPermission').disabled = !!file || locked;
    $('diskAllowDelete').disabled = !!file || $('diskPermission').value !== 'write' || locked;
    $('diskGrantScope').textContent = file ? file.name + ' · Solo lectura'
      : 'Incluye los archivos y subcarpetas actuales y futuros de ' + path + '.';
    $('diskGrant').textContent = file ? 'Compartir este archivo' : 'Compartir carpeta seleccionada';
    for (const id of ['diskDevice','diskRecipient','diskExchangeExpiry','diskSend','diskReceive','diskPickFolder','diskExplore','diskRefresh','diskConnect','diskPath']) $(id).disabled = locked;
    $('diskPath').disabled = locked || !canBrowse;
    $('diskGo').disabled = locked || !canBrowse;
    for (const id of ['diskSend','diskReceive','diskPickFolder']) $(id).disabled = locked || !hasRecipient;
    $('diskGrant').disabled = locked || !(file?.path || path) || (!peer && !hasRecipient);
    const hasAvailableRecipients = hasRecipient || [...$('diskRecipient').options].some(option => option.value);
    $('diskRecipientHelp').textContent = !contactsLoaded || hasRecipient ? '' : hasAvailableRecipients
      ? 'Selecciona un contacto para compartir archivos o activar la recepción.'
      : 'Necesitas un contacto autorizado para compartir o activar la recepción.';
    $('diskRecipientActions').hidden = hasAvailableRecipients || !contactsLoaded;
    $('diskRecipient').disabled = locked || !contactsLoaded;
    $('diskReviewContacts').hidden = !(QP.state.status?.peers || []).some(contact => contact.isTrusted === false);
    $('diskCancel').hidden = !busy; $('diskCancel').disabled = cancelled;
  }
  async function navigate(nextPath, nextShare = selected, nextExploring = exploring) {
    if (busy || navigating || (!nextShare && !nextExploring)) return;
    const active = document.activeElement;
    const enteredFromList = $('diskShares').contains(active) || $('diskFiles').contains(active);
    const previous = {path, selected, exploring, fileForGrant, nodes: Array.from($('diskFiles').childNodes)};
    const epoch = ++generation;
    path = nextPath; selected = nextShare; exploring = nextExploring; fileForGrant = null;
    navigating = true;
    $('diskFiles').replaceChildren(node('p', 'Cargando archivos…', 'muted'));
    controls();
    try {
      await list();
      if (epoch === generation && enteredFromList) {
        const heading = $('diskFilesTitle');
        heading.focus({preventScroll:true});
        if (matchMedia('(max-width: 700px)').matches) heading.scrollIntoView({block:'nearest'});
      }
    }
    catch (error) {
      if (epoch === generation) {
        path = previous.path; selected = previous.selected; exploring = previous.exploring; fileForGrant = previous.fileForGrant;
        $('diskFiles').replaceChildren(...previous.nodes); controls(); renderShares();
      }
      throw error;
    }
    finally { navigating = false; controls(); renderShares(); }
  }
  async function list(append = false, keepStable = false) {
    if (!exploring && !selected) return;
    if (selected?.volumeUnavailable) {
      filesRendered = null;
      $('diskFiles').replaceChildren(node('p', unavailable, 'muted'));
      $('diskMore').hidden = true;
      controls();
      return;
    }
    const epoch = generation;
    const result = await op({operation:exploring?'explore':'list',shareId:selected?.id,path,skip:append ? skip : 0});
    if (epoch !== generation) return;
    const entries = result.entries || [];
    const snapshot = append ? null : JSON.stringify([epoch, selected?.writable, selected?.allowDelete, selected?.uploadOnly, android(), result.more, entries]);
    if (keepStable && snapshot === filesRendered) return;
    filesRendered = snapshot;
    if (!append) { skip = 0; $('diskFiles').replaceChildren(); }
    for (const entry of entries) {
      const row = node('div', '', 'disk-file');
      const name = node(entry.directory ? 'button' : 'span', entry.name, 'disk-name');
      if (entry.directory) name.classList.add('disk-folder-name');
      if (entry.directory) { name.type = 'button'; name.addEventListener('click', () => run(() => navigate(entry.path))); }
      row.append(name);
      if (!entry.directory && Number.isFinite(entry.length)) row.append(node('span', sizeLabel(entry.length), 'disk-file-size'));
      if (!entry.directory && exploring && (!android() || peer)) row.append(button('Elegir archivo', () => {
        fileForGrant = entry;
        controls();
        $('diskGrantPanel').scrollIntoView({block:'nearest'});
        $('diskExpiry').focus({preventScroll:true});
      }));
      if (!entry.directory && !exploring) {
        if (android()) {
          const destinationPeer = peer, shareId = selected.id;
          row.append(button('Guardar en el móvil', async () => {
            status('Elige dónde guardar '+entry.name+'.');
            const reply = await QP.api('/api/virtual-disk/save',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({peerId:destinationPeer||null,shareId,path:entry.path})});
            if (!reply.success) throw Error(reply.error || 'No se pudo guardar el archivo.');
            status('Archivo guardado y verificado: '+entry.name);
          }));
        } else {
          const link = node('a','Descargar','btn sm'); link.href = '/api/virtual-disk/download?' + new URLSearchParams({peerId:peer || '00000000-0000-0000-0000-000000000000',shareId:selected.id,path:entry.path}); link.download = entry.name; row.append(link);
        }
      }
      if (!exploring && selected?.allowDelete) row.append(button('Borrar', async () => {
        if (busy) return;
        const epoch = generation, target = peer, shareId = selected.id;
        if (!await QP.confirmAction({
          title: entry.directory ? '¿Borrar la carpeta?' : '¿Borrar el archivo?',
          message: `Se borrará «${entry.name}» de la carpeta compartida.`,
          confirmLabel: 'Borrar',
          danger: true
        })) return;
        if (epoch !== generation || selected?.id !== shareId || busy) return;
        let version = null;
        if (!entry.directory) {
          const read = await op({operation:'open-read',shareId,path:entry.path}, target);
          version = read.version;
          await op({operation:'close',transferId:read.transferId}, target);
        }
        await op({operation:'delete',shareId,path:entry.path,version}, target);
        if (epoch === generation) await list();
      }));
      $('diskFiles').append(row);
    }
    if (!entries.length && !append) $('diskFiles').append(node('p', depositing() ? 'Puedes dejar archivos en esta bandeja. Solo el propietario ve su contenido.' : 'La carpeta está vacía.','muted'));
    skip += entries.length; $('diskMore').hidden = !result.more; controls();
  }
  async function upload(files) {
    files = Array.from(files || []);
    if (!files.length || !canWrite() || busy) return;
    const target = peer, shareId = selected.id, base = path, epoch = generation;
    busy = true; cancelled = false; controls(); $('diskProgress').hidden = false; $('diskProgress').value = 0;
    const total = files.reduce((sum, file) => sum + file.size, 0);
    let completedBytes = 0, completedFiles = 0, failed = 0;
    const directories = new Set();
    $('diskQueue').replaceChildren();
    const rows = files.map(file => { const row = node('li', file.webkitRelativePath || file.name); row.dataset.state = 'pending'; $('diskQueue').append(row); return row; });
    const checkCancelled = () => { if (cancelled) throw Error('Envío cancelado'); };
    try {
      for (let index = 0; index < files.length; index++) {
        if (cancelled) break;
        const file = files[index], row = rows[index];
        const relative = file.webkitRelativePath || file.name;
        let transfer = null;
        try {
          checkCancelled();
          if (file.size > 10737418240) throw Error('El límite por archivo es de 10 GiB.');
          const parts = relative.split('/');
          if (parts.some(part => !part || part === '.' || part === '..' || /[\\:\x00]/.test(part))) throw Error('Ruta de archivo no válida.');
          for (let count = 1; count < parts.length; count++) {
            const folder = [base, ...parts.slice(0,count)].filter(Boolean).join('/');
            if (directories.has(folder)) continue;
            checkCancelled();
            try { await op({operation:'mkdir',shareId,path:folder},target); }
            catch (e) { if (e.code !== 'Conflict') throw e; await op({operation:'list',shareId,path:folder},target); }
            directories.add(folder);
          }
          const destination = [base, relative].filter(Boolean).join('/');
          row.dataset.state = 'active'; row.textContent = relative+' · Enviando';
          try { transfer = (await op({operation:'begin-write',shareId,path:destination,length:file.size},target)).transferId; }
          catch (e) {
            if (depositing() || e.code !== 'Conflict' || !await QP.confirmAction({
              title: '¿Reemplazar el archivo?',
              message: `Ya existe «${relative}» en la carpeta de destino.`,
              confirmLabel: 'Reemplazar archivo',
              danger: true
            })) throw e;
            checkCancelled();
            const read = await op({operation:'open-read',shareId,path:destination},target);
            await op({operation:'close',transferId:read.transferId},target);
            checkCancelled();
            transfer = (await op({operation:'begin-write',shareId,path:destination,length:file.size,version:read.version},target)).transferId;
          }
          for (let offset = 0; offset < file.size; offset += 131072) {
            checkCancelled();
            const bytes = new Uint8Array(await file.slice(offset,offset+131072).arrayBuffer());
            let binary = ''; for (let i=0;i<bytes.length;i+=8192) binary += String.fromCharCode(...bytes.subarray(i,i+8192));
            checkCancelled();
            await op({operation:'write',transferId:transfer,offset,data:btoa(binary)},target);
            $('diskProgress').value = total ? (completedBytes+offset+bytes.length)/total : 0;
            $('diskTransfer').textContent = 'Enviando '+(index+1)+' de '+files.length+' · '+file.name+' · '+Math.round((offset+bytes.length)/file.size*100)+'%';
          }
          checkCancelled();
          await op({operation:'commit',transferId:transfer},target); transfer = null;
          completedFiles++; row.dataset.state = 'done'; row.textContent = relative+' · Guardado y verificado';
        } catch (e) {
          row.dataset.state = cancelled ? 'cancelled' : 'error'; row.textContent = relative+' · '+e.message;
          if (!cancelled) failed++;
        } finally {
          completedBytes += file.size;
          if (transfer) try { await op({operation:'close',transferId:transfer},target); } catch {}
        }
      }
      for (const row of rows) if (row.dataset.state === 'pending') { row.dataset.state = 'cancelled'; row.textContent += ' · Cancelado'; }
      $('diskTransfer').textContent = completedFiles+' de '+files.length+' archivos guardados y verificados'+(failed?' · '+failed+' con error':'')+(cancelled?' · Envío cancelado':'');
      status(cancelled ? 'Envío cancelado. Los archivos completados se conservan.' : failed ? 'Revisa los archivos con error antes de volver a enviarlos.' : 'Transferencia terminada. El contacto puede abrir los archivos desde su disco virtual.', failed > 0);
    } finally {
      busy = false; $('diskProgress').hidden = true;
      for (const id of ['diskUpload','diskFolderUpload','diskSendFiles']) $(id).value = '';
      controls();
      if (epoch === generation) await list();
    }
  }
  async function prepareExchange(operation) {
    if (busy) throw Error('Espera a que termine el envío actual.');
    const recipient = $('diskRecipient').value;
    if (!recipient) throw Error('Añade o autoriza un contacto antes de compartir.');
    const expiry = $('diskExchangeExpiry');
    const expiresUtc = expiresAfter(expiry), duration = expiry.selectedOptions[0].textContent;
    busy = true; controls(); $('diskCancel').hidden = true;
    try {
      const reply = await op({operation,recipient,expiresUtc},'');
      peer = ''; $('diskDevice').value = ''; generation++; selected = reply.shares[0]; exploring = false; path = '';
      await refresh(); await list();
      status(operation === 'deposit-inbox' ? 'Recepción activada ' + (expiresUtc ? 'durante ' : '') + duration.toLowerCase() + '. El contacto puede depositar archivos en esta carpeta.' : 'Carpeta de envío lista. Elige los archivos que quieres compartir.');
    } finally { busy = false; controls(); }
  }
  function init() {
    contacts(QP.state.status); controls();
    $('diskShareToggle').addEventListener('click', () => showSharing($('diskQuickPanel').hidden));
    for (const [id, value] of [['diskByResource', false], ['diskByPerson', true]]) {
      $(id).addEventListener('click', () => { byPerson = value; controls(); renderShares(); });
    }
    $('diskPersonFilter').addEventListener('change', () => { controls(); renderShares(); });
    $('diskAutomatic').addEventListener('change', () => run(async () => {
      const contact = filteredContact(), allowed = $('diskAutomatic').checked;
      if (!contact || automaticPending) return;
      automaticPending = true;
      $('diskPersonFilter').disabled = true;
      controls();
      try {
        await QP.api('/api/peer/automatic-permission', {method:'POST',headers:{'Content-Type':'application/json'},
          body:JSON.stringify({certHash:contact.certHash,permission:'virtual-disk',allowed})});
        await QP.getStatus(true);
        status(allowed ? 'El contacto puede conectar sin confirmación.' : 'Las nuevas conexiones del contacto requieren confirmación.');
      } finally {
        automaticPending = false;
        $('diskPersonFilter').disabled = false;
        controls();
      }
    }));
    $('diskAccessCancel').addEventListener('click', () => $('diskAccessDialog').close());
    $('diskAccessPermission').addEventListener('change', () => {
      $('diskAccessDelete').disabled = $('diskAccessPermission').value !== 'write';
    });
    $('diskAccessForm').addEventListener('submit', event => {
      event.preventDefault();
      const expiry = $('diskAccessExpiry'), writable = $('diskAccessPermission').value === 'write';
      const request = {operation:'update-grant',shareId:accessDraft.id,writable,allowDelete:writable && $('diskAccessDelete').checked,
        expiresUtc:expiry.value === 'keep' ? accessDraft.expiresUtc ?? null : expiresAfter(expiry)};
      $('diskAccessDialog').close();
      run(async () => { await op(request, ''); await refresh(true); status('Acceso actualizado.'); });
    });
    QP.on('status_updated', contacts);
    QP.on('view_changed', ({page,url}) => {
      clearInterval(poll); poll = null;
      if (page === 'virtual-disk') { run(() => enter(url)); poll = setInterval(pollVisibleDisk, 5000); }
    });
    document.addEventListener('visibilitychange', pollVisibleDisk);
    if (document.body.dataset.page === 'virtual-disk') { run(() => enter()); poll = setInterval(pollVisibleDisk, 5000); }
    $('diskDevice').addEventListener('change', () => {
      peer = $('diskDevice').value;
      generation++; selected = null; exploring = false; path = ''; fileForGrant = null;
      shares = []; sharesRendered = null;
      $('diskFiles').replaceChildren();
      $('diskShares').replaceChildren();
      $('diskExplore').hidden = true;
      controls();
      if (!peer) run(refresh);
      else status('Pulsa Conectar. Si el contacto no ha autorizado las conexiones automáticas, tendrá que aceptar la solicitud.');
    });
    $('diskRecipient').addEventListener('change', controls);
    $('diskGrantRecipient').addEventListener('change', () => {
      $('diskRecipient').value = $('diskGrantRecipient').value;
      controls();
    });
    $('diskConnect').addEventListener('click', () => run(async () => { if (!peer) return; await QP.api('/api/virtual-disk/connect',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({peerId:peer})}); status('Conectando; espera la aceptación del propietario si es necesaria.'); }));
    $('diskRefresh').addEventListener('click', () => run(async () => { await refresh(); if (selected || exploring) await list(); }));
    $('diskExplore').addEventListener('click', () => run(() => navigate('', null, true)));
    $('diskUp').addEventListener('click', () => run(() => navigate(exploring ? path.replace(/[\\/]+$/,'').replace(/[^\\/]+$/,'') : path.split('/').slice(0,-1).join('/'))));
    $('diskPathForm').addEventListener('submit', e => { e.preventDefault(); run(() => navigate($('diskPath').value)); });
    $('diskMore').addEventListener('click', () => run(() => list(true)));
    $('diskGrantJump').addEventListener('click', () => $('diskGrantTitle').focus());
    $('diskPermission').addEventListener('change', controls);
    $('diskGrantForm').addEventListener('submit', e => { e.preventDefault(); run(async () => {
      if (busy) return;
      const file = fileForGrant;
      const writable = !file && $('diskPermission').value === 'write';
      await op({operation:file ? 'grant-file' : 'grant',path:file?.path ?? path,recipient:$('diskRecipient').value,writable,allowDelete:writable && $('diskAllowDelete').checked,expiresUtc:expiresAfter($('diskExpiry'))});
      await refresh();
      status(file ? 'Archivo compartido.' : 'Carpeta compartida. Selecciónala para acceder a sus archivos.');
    }); });
    for (const id of ['diskUpload','diskFolderUpload']) $(id).addEventListener('change', () => run(() => upload($(id).files)));
    for (const [buttonId, inputId] of [['diskUploadLabel','diskUpload'], ['diskFolderUploadLabel','diskFolderUpload']])
      $(buttonId).addEventListener('click', () => { if (canWrite() && !busy) $(inputId).click(); });
    $('diskCancel').addEventListener('click', () => { cancelled = true; $('diskCancel').disabled = true; $('diskTransfer').textContent = 'Cancelando después del bloque en curso…'; });
    $('diskSend').addEventListener('click', () => { if (busy) return; if (!$('diskRecipient').value) { status('Añade o autoriza un contacto antes de compartir.',true); return; } $('diskSendFiles').value = ''; $('diskSendFiles').click(); });
    // Preparing the share after selection keeps the native picker inside the user gesture.
    const sendInput = $('diskSendFiles');
    sendInput.addEventListener('change', async () => {
      const files = Array.from(sendInput.files || []);
      if (!files.length) return;
      await run(async () => { await prepareExchange('outbox'); await upload(files); });
    });
    $('diskReceive').addEventListener('click', () => run(() => prepareExchange('deposit-inbox')));
    $('diskAddContact').addEventListener('click', event => QP.openContactInvitation(event.currentTarget));
    $('diskReviewContacts').addEventListener('click', () => {
      QP.navigate('dashboard');
      const review = document.querySelector('[data-contact-filter="review"]');
      review?.click();
      review?.focus();
    });
    $('diskPickFolder').addEventListener('click', () => run(async () => {
      if (busy) return;
      const reply = await QP.api('/api/virtual-disk/pick-folder',{method:'POST',headers:{'Content-Type':'application/json'},body:'{}'});
      if (!reply.success) throw Error(reply.error || 'No se seleccionó una carpeta.');
      generation++; selected = null; exploring = true; path = reply.nativePath; fileForGrant = null;
      $('diskFiles').replaceChildren(node('p','Carpeta seleccionada. Elige los permisos y pulsa Compartir carpeta seleccionada.'));
      showSharing(false);
      controls(); status('Android ha autorizado esta carpeta. Revisa con quién quieres compartirla.');
      $('diskGrantTitle').focus({preventScroll:true});
      $('diskGrantPanel').scrollIntoView({block:'nearest'});
    }));
    const drop = $('diskFiles');
    drop.addEventListener('dragover', e => { if (canWrite() && !busy) { e.preventDefault(); drop.classList.add('disk-dragging'); } });
    drop.addEventListener('dragleave', () => drop.classList.remove('disk-dragging'));
    drop.addEventListener('drop', e => {
      e.preventDefault(); drop.classList.remove('disk-dragging');
      if ([...e.dataTransfer.items].some(item => item.webkitGetAsEntry?.()?.isDirectory)) { status('Para enviar una carpeta, utiliza «Enviar carpeta».',true); return; }
      run(() => upload(e.dataTransfer.files));
    });
    const mkdirDialog = $('diskMkdirDialog');
    const mkdirName = $('diskMkdirName');
    let mkdirTarget;
    $('diskMkdir').addEventListener('click', () => {
      if (!canWrite() || busy || mkdirDialog.open) return;
      mkdirTarget = { epoch: generation, shareId: selected.id, path };
      mkdirName.value = '';
      mkdirName.setCustomValidity('');
      mkdirDialog.showModal();
    });
    $('diskMkdirCancel').addEventListener('click', () => mkdirDialog.close());
    mkdirName.addEventListener('input', () => mkdirName.setCustomValidity(''));
    $('diskMkdirForm').addEventListener('submit', event => {
      event.preventDefault();
      const name = mkdirName.value;
      if (!name.trim() || /[/\\]/.test(name) || name === '.' || name === '..') {
        mkdirName.setCustomValidity('Introduce un nombre de carpeta válido.');
        mkdirName.reportValidity();
        return;
      }
      const target = mkdirTarget;
      mkdirDialog.close();
      if (!canWrite() || busy || target.epoch !== generation || target.shareId !== selected.id || target.path !== path) return;
      run(async () => {
        await op({ operation:'mkdir', shareId:target.shareId, path:[target.path, name].filter(Boolean).join('/') });
        if (target.epoch === generation) await list();
      });
    });
    $('diskAuditRefresh').addEventListener('click', () => run(async () => { const reply = await op({operation:'audit'},''); const rows = (reply.audit || []).slice(-50).reverse().map(a => node('p',new Date(a.utc).toLocaleString()+' · '+a.actor+' · '+a.operation+' · '+a.path+' · '+(a.success?'Correcto':'Denegado'))); $('diskAudit').replaceChildren(...(rows.length ? rows : [node('p','Todavía no hay actividad de archivos en este dispositivo.','muted')])); }));
    $('diskUnmount').addEventListener('click', () => run(async () => { if (mountUrl) await QP.api('/api/virtual-disk/unmount',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({url:mountUrl})}); mountUrl = null; $('diskMountPanel').hidden = true; }));
  }
  if (document.readyState && document.readyState !== 'loading') init();
  else document.addEventListener('DOMContentLoaded', init, { once: true });
})();

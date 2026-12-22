// Control plane only. Compressed media and decoded pixels never cross this bridge.
globalThis.QuicNetNativeVideo = (() => {
  const streams = new Map(), geometry = new Map(), updates = new Map(), sending = new Set();
  let controlling = '';
  let snapshot = {local:{available:false,decoders:[]},peers:[],streams:[]}, scheduled=false, pendingRefresh=null;
  function schedule() { if(scheduled)return;scheduled=true;requestAnimationFrame(()=>{scheduled=false;layout();}); }
  async function sendLayout(peer){
    if(sending.has(peer))return;sending.add(peer);
    try{
      while(updates.has(peer)){
        const value=updates.get(peer);updates.delete(peer);
        try {
          await QP.api('/api/voice/native-video/layout',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(value)});
          if (value.visible && controlling === peer) await QP.returnToLive?.(peer);
        }
        catch(error){geometry.delete(peer);const entry=streams.get(peer);if(entry){entry.loadingEl.textContent='Visor nativo: '+error.message;entry.loadingEl.classList.remove('hidden');}break;}
      }
    }finally{sending.delete(peer);}
  }
  function queueLayout(value){updates.set(value.peerId,value);void sendLayout(value.peerId);}
  function fitRect(box, width, height) {
    if (!(width > 0 && height > 0)) return box;
    const scale = Math.min(box.width / width, box.height / height);
    const w = width * scale, h = height * scale;
    return new DOMRect(box.x + (box.width - w) / 2, box.y + (box.height - h) / 2, w, h);
  }
  function fitEntry(box, entry) {
    const monitor = entry.remoteInput?.monitor;
    return fitRect(box, entry.width * (monitor?.width ?? 1), entry.height * (monitor?.height ?? 1));
  }
  function frameGeometry(entry, box) {
    const fitted = fitEntry(box, entry);
    const clip = entry.viewer?.frameRect(box, fitted) || fitted;
    const monitor = entry.remoteInput?.monitor;
    if (!monitor) return { rect: clip, clip };
    const width = clip.width / monitor.width, height = clip.height / monitor.height;
    return { rect: new DOMRect(clip.x - width * monitor.x, clip.y - height * monitor.y, width, height), clip };
  }
  function layout() {
    const covered=!!document.querySelector('.modal-backdrop:not(.hidden),dialog[open],.voice-person-menu[open]');
    const contactsCover = matchMedia('(max-width:760px)').matches && !!document.querySelector('#voiceDrawer:not([hidden])');
    const keepDecoding = contactsCover || !!document.querySelector('#screenShareSettingsModal:not(.hidden)');
    const fullscreen = document.fullscreenElement || document.webkitFullscreenElement || document.querySelector('.is-tile-fullscreen');
    for(const [peer,entry] of streams){
      const box=entry.nativeTarget.getBoundingClientRect();
      const { rect, clip } = frameGeometry(entry, box);
      let left = Math.max(0, box.left, clip.left), top = Math.max(0, box.top, clip.top);
      let right = Math.min(innerWidth, box.right, clip.right), bottom = Math.min(innerHeight, box.bottom, clip.bottom);
      for (let parent = entry.nativeTarget.parentElement; parent; parent = parent.parentElement) {
        const style = getComputedStyle(parent), bounds = parent.getBoundingClientRect();
        if (/hidden|auto|scroll|clip/.test(style.overflowX)) { left = Math.max(left, bounds.left); right = Math.min(right, bounds.right); }
        if (/hidden|auto|scroll|clip/.test(style.overflowY)) { top = Math.max(top, bounds.top); bottom = Math.min(bottom, bounds.bottom); }
        // The fixed tile (or browser top layer) escapes the call grid's scroll clip.
        if (parent === fullscreen) break;
      }
      const remoteTools = entry.cardEl.querySelector('.remote-tools:not([hidden])');
      if (!remoteTools && entry.cardEl === fullscreen && entry.headerEl && getComputedStyle(entry.headerEl).visibility === 'visible')
        top = Math.max(top, entry.headerEl.getBoundingClientRect().bottom);
      const volume = entry.headerEl?.querySelector('.screen-tile-vol-group[open] .screen-tile-volume-panel');
      if (volume && getComputedStyle(volume).visibility === 'visible')
        top = Math.max(top, volume.getBoundingClientRect().bottom);
      const onScreen = !document.hidden && (!fullscreen || fullscreen.contains(entry.nativeTarget)) &&
        entry.nativeTarget.getClientRects().length > 0 && right - left > 1 && bottom - top > 1;
      const visible = onScreen && !covered && !contactsCover;
      // Round edges in viewport coordinates, then subtract their common origin.
      const x = Math.round(rect.left), y = Math.round(rect.top);
      const value = {
        peerId: peer, camera:entry.kind === 'camera', x, y, width: Math.round(rect.right) - x, height: Math.round(rect.bottom) - y,
        visible, keepDecoding: onScreen && !visible && keepDecoding, scale: devicePixelRatio || 1,
        zoom: entry.viewer?.zoom ?? 1, fullScreen: entry.cardEl === fullscreen,
        clipX: Math.max(0, Math.round(left) - x), clipY: Math.max(0, Math.round(top) - y),
        clipWidth: Math.max(0, Math.round(right) - Math.round(left)),
        clipHeight: Math.max(0, Math.round(bottom) - Math.round(top))
      };
      // Android textures sit above the WebView. Preserve pixels between the controls.
      if (remoteTools && visible) {
        entry.remoteInput.refreshCursor();
        value.overlays = [];
        for (const el of entry.cardEl.querySelectorAll('.remote-bar,.remote-panel,.remote-caption,.remote-keys,.remote-cursor')) {
          const r = el.getBoundingClientRect();
          if (r.width && r.height) value.overlays.push({ x:r.left, y:r.top, width:r.width, height:r.height,
            cursor:el.classList.contains('remote-cursor'), outside:el.classList.contains('outside') });
        }
      }
      const signature=JSON.stringify(value);if(geometry.get(peer)===signature)continue;
      geometry.set(peer,signature);
      queueLayout(value);
    }
  }
  function state(data){
    const entry=streams.get(data?.peerId);if(!entry)return;
    if (data.bufferLimited && !entry.bufferLimited) QP.emit('native_buffer_limited', data.peerId);
    entry.bufferLimited = !!data.bufferLimited;
    if(data.width>0&&data.height>0&&(entry.width!==data.width||entry.height!==data.height)){entry.width=data.width;entry.height=data.height;schedule();}
    const film = !entry.isLocal && entry.kind !== 'camera' && !data.bufferLimited && QP.isFilmPlayback?.(data.peerId);
    if (film && data.presented > 0) entry.audioPlayer?.sync?.(data.playoutDelayMs);
    entry.loadingEl.textContent = data.error || (film ? 'Preparando película · 5 s de margen…' : 'Conectando vídeo…');
    entry.loadingEl.classList.toggle('hidden',!data.error&&data.presented>0);
    clearTimeout(entry.trafficTimer);
    entry.nativeStats = data;
    const renderStats = (fps, bitrate) => {
      const codec = ({1:'H.264',3:'VP9',4:'AV1',5:'H.265'})[data.codecId || entry.codecId] || 'JPEG';
      const rate = bitrate > 0
        ? (bitrate >= 1e6 ? (bitrate / 1e6).toLocaleString('es', { maximumFractionDigits: 2 }) + ' Mb/s' : Math.round(bitrate / 1000) + ' kb/s')
        : '— Mb/s';
      entry.codecBadge.textContent = [entry.isLocal ? 'Envío' : 'Recepción', codec,
        data.width > 0 && data.height > 0 ? data.width + '×' + data.height : null,
        fps > 0 ? Math.round(fps) + ' FPS' : '— FPS', rate].filter(Boolean).join(' · ');
      entry.codecBadge.title = entry.codecBadge.textContent;
      entry.remoteInput?.refreshStats();
    };
    renderStats(data.timing?.presentedFps ?? data.fps, data.bitrate);
    if (data.timing && !data.error) {
      const t = data.timing;
      entry.codecBadge.title = `${entry.codecBadge.textContent}\n${Math.round(data.fps)} FPS recibidos · ${Math.round(t.decodedFps)} FPS decodificados · ${Math.round(t.presentedFps)} FPS presentados\nCola de recepción p95: ${t.receiveQueue.p95Ms.toFixed(1)} ms · Decodificación p95: ${t.decode.p95Ms.toFixed(1)} ms`;
    }
    if (data.error) {
      entry.codecBadge.textContent = data.error;
      entry.codecBadge.title = data.error;
      entry.cardEl.classList.add("show-stream-info");
      schedule();
    } else entry.trafficTimer = setTimeout(() => renderStats(0, 0), 3000);
    entry.decoderStatus=data.mode;
  }
  function status(item){if(!item||item.status==='unknown')return ['unknown','Pendiente','·'];if(item.hardware===true)return ['hardware','Hardware','★'];if(item.software===true)return ['software','Software','✓'];return ['unsupported','No compatible','×'];}
  function renderMatrix(){
    const body=document.getElementById('nativeDecoderMatrix');if(!body)return;body.replaceChildren();
    const rows=[{name:'Este dispositivo',capabilities:snapshot.local},...snapshot.peers.map(peer=>({name:peer.name||document.querySelector(`[data-stream-peer-id="${peer.peerId}"] .screen-tile-name`)?.textContent||peer.peerId.slice(0,8),capabilities:peer.capabilities}))];
    for(const row of rows){const tr=document.createElement('tr');const label=document.createElement('th');label.scope='row';label.dataset.label='Participante';label.textContent=row.name;tr.append(label);
      for(const id of [1,5,3,4]){const item=row.capabilities?.decoders?.find(c=>c.codecId===id);const cell=document.createElement('td');cell.dataset.label=({1:'H.264',5:'HEVC',3:'VP9',4:'AV1'})[id];const [kind,label,icon]=status(item);const badge=document.createElement('span');badge.className='native-capability';badge.dataset.status=kind;badge.setAttribute('aria-label',label);badge.append(document.createTextNode(label));const mark=document.createElement('span');mark.className='native-capability-icon';mark.textContent=icon;mark.setAttribute('aria-hidden','true');badge.append(mark);cell.append(badge);cell.title=item?`GPU: ${item.hardware===true?'sí':item.hardware===false?'no':'pendiente'} · CPU: ${item.software===true?'sí':item.software===false?'no':'pendiente'}. ${item.reason} Prueba: ${item.testWidth}×${item.testHeight}. ${item.component||''}`:'Este participante todavía no ha enviado una prueba nativa.';tr.append(cell);}body.append(tr);}
  }
  async function refresh(force=false){
    if(pendingRefresh)return pendingRefresh;
    pendingRefresh=QP.api('/api/voice/native-video'+(force?'?refresh=1':'')).then(data=>{snapshot=data;for(const current of data.streams||[])state(current);renderMatrix();QP.emit('native_video_inventory');return data;}).finally(()=>pendingRefresh=null);
    return pendingRefresh;
  }
  function initPlayback(){
    const buffer = document.getElementById('nativePlaybackBuffer');
    const frames = document.getElementById('nativePlaybackFrames');

    const preset = document.getElementById('nativePlaybackPreset');
    const manual = document.getElementById('nativePlaybackManual');
    if (!buffer || !frames || !preset || !manual) return;
    const description = document.getElementById('nativePlaybackDescription');
    const feedback = document.getElementById('nativePlaybackStatus');
    const presets = {
      '5000': [96, 'Añade cinco segundos de margen al vídeo y su sonido. La conversación sigue en directo.'],
      '0': [4, 'Para conversar o controlar otra pantalla con la menor demora posible.'],
      '80': [16, 'Recomendada para llamadas y presentaciones.'],
      '350': [64, 'Suaviza los cortes breves en conexiones irregulares.']
    };
    const render = () => {
      document.getElementById('playbackLive').hidden = preset.value !== '5000';
      manual.hidden = preset.value !== 'custom';
      description.textContent = presets[preset.value]?.[1] || 'Un margen mayor suaviza los cortes a cambio de más retardo.';
    };
    const inherit = document.getElementById('playbackInherit');
    const decoder = document.getElementById('playbackDecoder');
    let defaults = {bufferMs:80, maxQueueFrames:16, decoder:'auto'};
    const overrides = new Map();
    const effective = id => overrides.get(id) || defaults;
    QP.isFilmPlayback = id => effective(id).bufferMs === 5000;
    let target = '', pending = Promise.resolve();
    function display() {
      const value = effective(target);
      const current = streams.get(target)?.kind === 'camera' && value.bufferMs === 5000 ?
        {bufferMs:80,maxQueueFrames:16,decoder:'auto'} : value;
      decoder.value = current.decoder;
      preset.querySelector('[value="5000"]').disabled = streams.get(target)?.kind === 'camera';
      buffer.value = String(current.bufferMs);
      frames.value = String(current.maxQueueFrames);
      preset.value = presets[buffer.value]?.[0] === current.maxQueueFrames ? buffer.value : 'custom';
      inherit.hidden = !overrides.has(target);
      render();
    }
    QP.selectPlaybackTarget = (id, name) => {
      target = id;
      document.getElementById('playbackScope').textContent = id
        ? 'Solo para el vídeo de ' + name + ' en esta transmisión.'
        : 'Para todos los vídeos que recibes en este dispositivo.';
      feedback.textContent = '';
      feedback.removeAttribute('data-error');
      display();
    };
    QP.forgetPlaybackTarget = id => {
      overrides.delete(id);
      if (id && target === id) QP.selectPlaybackTarget('');
    };
    QP.on('native_buffer_limited', id => {
      const current = {bufferMs:350, maxQueueFrames:64, decoder:'auto'};
      overrides.set(id,current);
      QP.emit('native_playback_changed', {...current,peerId:id});
      if (target === id) display();
      QP.toast('Este vídeo necesita más memoria. Se ha reducido el retardo para continuar la reproducción.', 'warning');
    });
    QP.on('remote_input_state', data => {
      controlling = data.session && !data.session.incoming ? String(data.session.peerId).toLowerCase() : '';
      if (controlling && streams.has(controlling)) void QP.returnToLive(controlling);
    });
    function apply(id, current, reset = false) {
      if (controlling && current.bufferMs === 5000 && (id === controlling || (!id && !overrides.has(controlling)))) {
        display();
        feedback.toggleAttribute('data-error',true);
        feedback.textContent = 'Termina el control remoto para activar Película.';
        return Promise.resolve(false);
      }
      if (target === id) {
        feedback.removeAttribute('data-error');
        feedback.textContent = 'Aplicando…';
      }
      const stream = streams.get(id);
      pending = pending.then(async () => {
        if (id && stream !== streams.get(id)) return false;
        const query = id ? '?peer=' + encodeURIComponent(id) + (reset ? '&inherit=1' : '') : '';
        try {
          await QP.api('/api/voice/native-video/playback' + query, {
            method:'POST', signal:AbortSignal.timeout(8000), headers:{'Content-Type':'application/json'}, body:JSON.stringify(current)
          });
          if (id && stream !== streams.get(id)) return false;
          if (!id) {
            defaults = current;
            try { localStorage.setItem('qp_native_playback', JSON.stringify({...current, diagnostic:current.decoder !== 'auto'})); } catch {}
          } else if (reset) overrides.delete(id);
          else overrides.set(id, current);
          QP.emit('native_playback_changed', {...effective(id), peerId:id, inherit:reset});
          if (target === id) {
            inherit.hidden = !overrides.has(id);
            if (reset) display();
            feedback.textContent = id && !reset ? 'Aplicado a esta transmisión.' : 'Aplicado en este dispositivo.';
          }
          return true;
        } catch (error) {
          if (target === id) {
            display();
            feedback.toggleAttribute('data-error', true);
            feedback.textContent = 'No se pudo aplicar el ajuste. ' + error.message;
          }
          return false;
        }
      });
      return pending;
    }
    function save() {
      if ((!buffer.checkValidity() && preset.value !== '5000') || !frames.checkValidity()) {
        feedback.toggleAttribute('data-error', true);
        feedback.textContent = 'Introduce un búfer entre 0 y 500 ms y entre 2 y 96 fotogramas.';
        return;
      }
      return apply(target, {bufferMs:buffer.valueAsNumber, maxQueueFrames:frames.valueAsNumber, decoder:decoder.value});
    }
    inherit.onclick = () => apply(target, defaults, true);
    let saved;
    try { saved = JSON.parse(localStorage.getItem('qp_native_playback')); } catch {}
    if (saved && Number.isInteger(saved.bufferMs) && saved.bufferMs >= 0 && (saved.bufferMs <= 500 || saved.bufferMs === 5000) &&
        Number.isInteger(saved.maxQueueFrames) && saved.maxQueueFrames >= 2 && saved.maxQueueFrames <= 96) {
      defaults = {bufferMs:saved.bufferMs, maxQueueFrames:saved.maxQueueFrames,
        decoder:saved.diagnostic && ['software','hardware'].includes(saved.decoder) ? saved.decoder : 'auto'};
      if (saved.decoder && saved.decoder !== 'auto' && !saved.diagnostic) {
        try { localStorage.setItem('qp_previous_decoder',saved.decoder); } catch {}
      }
      void apply('', defaults);
    }
    display();
    for (const field of [buffer, frames, decoder]) field.addEventListener('change', save);
    QP.returnToLive = async (id = target) => {
      await pending;
      id = String(id || '').toLowerCase();
      if (effective(id).bufferMs <= 500 || (id && !streams.has(id) && !overrides.has(id))) return true;
      const ok = await apply(id, {bufferMs:80, maxQueueFrames:16, decoder:'auto'});
      if (ok && target === id) display();
      return ok;
    };
    document.getElementById('playbackLive').onclick = () => QP.returnToLive();
    preset.addEventListener('change', () => {
      if (preset.value === 'custom' && buffer.valueAsNumber > 500) buffer.value = '350';
      render();
      if (!manual.hidden) return;
      buffer.value = preset.value;
      frames.value = presets[preset.value][0];
      void save();
    });
  }
  if(document.readyState==='loading')document.addEventListener('DOMContentLoaded',initPlayback,{once:true});else initPlayback();
  const observer=new ResizeObserver(schedule);
  function attach(entry, target) {
    entry.nativeTarget = target;
    streams.set(entry.peerId, entry);
    observer.observe(target);
    if (entry.headerEl) observer.observe(entry.headerEl);
    schedule();
  }
  function detach(peer) {
    const entry = streams.get(peer);
    if (!entry) return;
    observer.unobserve(entry.nativeTarget);
    clearTimeout(entry.trafficTimer);
    if (entry.headerEl) observer.unobserve(entry.headerEl);
    streams.delete(peer);
    geometry.delete(peer);
    queueLayout({peerId: peer, x: 0, y: 0, width: 1, height: 1, visible: false});
  }
  addEventListener('resize',schedule);addEventListener('scroll',schedule,true);document.addEventListener('visibilitychange',schedule);document.addEventListener('fullscreenchange',schedule);
  document.addEventListener('webkitfullscreenchange',schedule);
  document.addEventListener('focusin',schedule);
  document.addEventListener('focusout',schedule);
  new MutationObserver(changes=>{if(changes.some(c=>c.type==='childList'||c.target.matches?.('.modal-backdrop,.spa-view,dialog,body,.screen-tile,.screen-share-grid,.voice-person-menu,.screen-tile-vol-group,#voiceDrawer')))schedule();}).observe(document.documentElement,{subtree:true,childList:true,attributes:true,attributeFilter:['class','open','hidden']});
  QP.on('native_video_state',state);
  QP.on('native_video_capabilities',caps=>{snapshot.local=caps;renderMatrix();});
  QP.on('screen_codec_capabilities',()=>{void refresh().catch(()=>{});});
  return {attach,detach,fitRect,fitEntry,frameGeometry,refresh,schedule,get snapshot(){return snapshot;}};
})();

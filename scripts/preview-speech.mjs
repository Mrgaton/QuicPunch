// Voz a texto en la vista previa: simula la descarga y, con --speech=<carpeta>, sirve el modelo real.
// La carpeta contiene vocab.txt, decoder.onnx, encoder.onnx y runtime.wasm.
import {createReadStream, statSync} from 'node:fs';
import {resolve, basename} from 'node:path';

export function previewSpeech(folder) {
  const sizes = {full:696_395_000, light:430_395_000};
  const status = {installed:!!folder, downloading:false, received:0, total:folder ? sizes.light : sizes.full, error:'', model:'Parakeet Ultra 0.6B v3', revision:'preview', files:[],
    quality:folder ? 'light' : '', target:'', qualities:Object.entries(sizes).map(([id, size]) => ({id, size, installed:!!folder && id === 'light'}))};
  const downloaded = id => status.qualities.find(entry => entry.id === id);
  let timer;
  const stop = () => { clearInterval(timer); status.downloading = false; status.target = ''; };
  const use = id => { status.installed = true; status.quality = id; status.total = status.received = sizes[id]; };
  return function handle(path, method, res, json, query) {
    if (path === '/api/speech') return json(status), true;
    if (path.startsWith('/api/speech/assets/') && folder) {
      const name = basename(path), file = resolve(folder, name);
      res.writeHead(200, {'Content-Type':name.endsWith('.wasm') ? 'application/wasm' : 'application/octet-stream', 'Content-Length':statSync(file).size, 'Cache-Control':'no-store'});
      createReadStream(file).pipe(res);
      return true;
    }
    if (method !== 'POST' || !path.startsWith('/api/speech/')) return false;
    if (path.endsWith('/install') && !status.downloading) {
      const quality = sizes[query?.get('quality')] ? query.get('quality') : status.quality || 'full';
      status.error = '';
      if (downloaded(quality).installed) use(quality);
      else {
        status.downloading = true; status.target = quality; status.received = 0; status.total = sizes[quality];
        timer = setInterval(() => {
          status.received = Math.min(status.total, status.received + status.total / 20);
          if (status.received >= status.total) { stop(); downloaded(quality).installed = true; use(quality); }
        }, 100);
      }
    } else if (path.endsWith('/cancel')) stop();
    else if (path.endsWith('/remove')) { stop(); status.installed = false; status.quality = ''; status.received = 0; for (const entry of status.qualities) entry.installed = false; }
    return json(status), true;
  };
}

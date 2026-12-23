// Voz a texto en la vista previa: simula la descarga y, con --speech=<carpeta>, sirve el modelo real.
// La carpeta contiene vocab.txt, decoder.onnx, encoder.onnx y runtime.wasm (la que crea la aplicación en speech/).
import {createReadStream, statSync} from 'node:fs';
import {resolve, basename} from 'node:path';

export function previewSpeech(folder) {
  const total = 236938174;
  const status = {installed:!!folder, downloading:false, received:folder ? total : 0, total, error:'', model:'Parakeet Redux 0.6B v3', revision:'preview', files:[]};
  let timer;
  const stop = () => { clearInterval(timer); status.downloading = false; };
  return function handle(path, method, res, json) {
    if (path === '/api/speech') return json(status), true;
    if (path.startsWith('/api/speech/assets/') && folder) {
      const name = basename(path), file = resolve(folder, name);
      res.writeHead(200, {'Content-Type':name.endsWith('.wasm') ? 'application/wasm' : 'application/octet-stream', 'Content-Length':statSync(file).size, 'Cache-Control':'no-store'});
      createReadStream(file).pipe(res);
      return true;
    }
    if (method !== 'POST' || !path.startsWith('/api/speech/')) return false;
    if (path.endsWith('/install') && !status.installed && !status.downloading) {
      status.downloading = true; status.error = '';
      timer = setInterval(() => {
        status.received = Math.min(total, status.received + total / 20);
        if (status.received >= total) { stop(); status.installed = true; }
      }, 100);
    } else if (path.endsWith('/cancel')) stop();
    else if (path.endsWith('/remove')) { stop(); status.installed = false; status.received = 0; }
    return json(status), true;
  };
}

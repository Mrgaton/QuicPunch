// Versiones anteriores: el CDN solo guarda el .zst, así que se descomprime y comprueba en el navegador.
import { ZSTDDecoder } from './vendor/zstddec-0.3.1.js';

const links = document.querySelectorAll('a[data-sha256]');
const status = document.getElementById('status');
let busy = false, objectUrl;

async function download(link) {
  const response = await fetch(new URL(link.getAttribute('href'), location.href), { redirect: 'error' });
  if (!response.ok) throw Error('No se pudo descargar el archivo. Vuelve a intentarlo.');
  const total = Number(response.headers.get('content-length')) || 0;
  const reader = response.body.getReader(), chunks = [];
  let count = 0;
  for (;;) {
    const { value, done } = await reader.read();
    if (done) break;
    chunks.push(value);
    count += value.byteLength;
    status.textContent = `Descargando… ${(count / 1048576).toFixed(1)}${total ? ` / ${(total / 1048576).toFixed(1)}` : ''} MB`;
  }
  status.textContent = 'Descomprimiendo y comprobando en tu dispositivo…';
  const decoder = new ZSTDDecoder();
  await decoder.init();
  const bytes = decoder.decode(new Uint8Array(await new Blob(chunks).arrayBuffer()), Number(link.dataset.size));
  const hash = [...new Uint8Array(await crypto.subtle.digest('SHA-256', bytes))].map(v => v.toString(16).padStart(2, '0')).join('');
  if (bytes.byteLength !== Number(link.dataset.size) || hash !== link.dataset.sha256) throw Error('El archivo no coincide con el publicado. No lo abras.');
  if (objectUrl) URL.revokeObjectURL(objectUrl);
  objectUrl = URL.createObjectURL(new Blob([bytes], { type: 'application/octet-stream' }));
  const save = document.createElement('a');
  save.href = objectUrl;
  save.download = link.dataset.name;
  save.click();
  status.textContent = `${link.dataset.name} comprobado. Ya puedes guardarlo e instalarlo.`;
}

for (const link of links) link.addEventListener('click', async event => {
  event.preventDefault();
  if (busy) return;
  busy = true;
  status.className = '';
  status.textContent = 'Conectando con el servidor de descargas…';
  status.scrollIntoView({ block: 'nearest' });
  try { await download(link); }
  catch (error) {
    console.error(error);
    status.textContent = error.message;
    status.className = 'error';
  }
  finally { busy = false; }
});

// Example conversation for `preview-webui.mjs --chat`: text, replies, a photo, a voice note and a file.
import {crc32, deflateSync} from 'node:zlib';

const minute = 60000;

function pcmWave(seconds = 7) {
  const rate = 16000, samples = rate * seconds, wave = Buffer.alloc(44 + samples * 2);
  wave.write('RIFF', 0); wave.writeUInt32LE(36 + samples * 2, 4); wave.write('WAVEfmt ', 8);
  wave.writeUInt32LE(16, 16); wave.writeUInt16LE(1, 20); wave.writeUInt16LE(1, 22);
  wave.writeUInt32LE(rate, 24); wave.writeUInt32LE(rate * 2, 28); wave.writeUInt16LE(2, 32); wave.writeUInt16LE(16, 34);
  wave.write('data', 36); wave.writeUInt32LE(samples * 2, 40);
  for (let i = 0; i < samples; i++) {
    const time = i / rate, envelope = Math.abs(Math.sin(time * 2.1)) * Math.abs(Math.sin(time * 0.7 + 0.4));
    wave.writeInt16LE(Math.round(6000 * envelope * Math.sin(time * 2 * Math.PI * 180)), 44 + i * 2);
  }
  return `data:audio/wav;base64,${wave.toString('base64')}`;
}

// A landscape painted pixel by pixel: the chat does not preview SVG files.
function landscape(width = 480, height = 300) {
  const rows = Buffer.alloc((width * 3 + 1) * height), mix = (from, to, at) => from.map((value, i) => Math.round(value + (to[i] - value) * at));
  for (let y = 0; y < height; y++) for (let x = 0; x < width; x++) {
    const far = 150 + 32 * Math.sin(x / 46) + 14 * Math.sin(x / 17 + 1), near = 226 + 20 * Math.sin(x / 71 + 2);
    const color = y > near ? [35, 44, 80] : y > far ? [59, 70, 117] : Math.hypot(x - 350, y - 82) < 28 ? [255, 233, 196] : mix([246, 185, 138], [122, 134, 200], y / height);
    rows.set(color, y * (width * 3 + 1) + 1 + x * 3);
  }
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type), data]), size = Buffer.alloc(4), sum = Buffer.alloc(4);
    size.writeUInt32BE(data.length); sum.writeUInt32BE(crc32(body));
    return Buffer.concat([size, body, sum]);
  };
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width, 0); header.writeUInt32BE(height, 4); header.set([8, 2, 0, 0, 0], 8);
  const png = Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', header), chunk('IDAT', deflateSync(rows)), chunk('IEND', Buffer.alloc(0))]);
  return `data:image/png;base64,${png.toString('base64')}`;
}

export function chatPreview([ana, laptop]) {
  const now = Date.now();
  const message = (peer, msgId, minutesAgo, isMe, body, extra = {}) => ({
    peerId: peer.id, msgId, isMe, sender: isMe ? 'Tú' : peer.name, timestampMs: now - minutesAgo * minute,
    time: '', message: typeof body === 'string' ? body : JSON.stringify(body), isConfirmed: true, isRead: true, deliveryState: 'sent', ...extra
  });
  return [
    message(ana, 'm1', 1500, false, 'Buenas, ¿al final vienes el finde? 🙂'),
    message(ana, 'm2', 1499, false, 'He mirado el tiempo y parece que el sábado **no llueve**.'),
    message(ana, 'm3', 1490, true, 'Sí, salgo el viernes por la tarde. ¡Me apunto a la ruta! 🥾⛰️'),
    message(ana, 'm4', 64, false, {type: 'image', name: 'Mirador.png', mime: 'image/png', size: 1024, data: landscape()}),
    message(ana, 'm5', 63, false, 'Esto es desde el mirador, a unos 20 minutos andando.'),
    message(ana, 'm6', 58, true, {type: 'text', text: 'Qué pasada 😍 ¿A qué hora quedamos?', replyTo: {msgId: 'm5', excerpt: 'Esto es desde el mirador, a unos 20 minutos andando.'}, mentions: []}),
    message(ana, 'm7', 41, false, {type: 'audio', name: 'Voice note', mime: 'audio/wav', size: 224044, durationSeconds: 7, data: pcmWave()}),
    message(ana, 'm8', 30, true, 'Perfecto, a las 9 en la estación. Te paso la ruta para que la tengas sin cobertura.'),
    message(ana, 'm9', 29, true, {type: 'file_offer', fileId: 'preview-file', name: 'Ruta del mirador.gpx', size: 482133, mime: 'application/gpx+xml'}),
    message(ana, 'm10', 6, false, 'Genial, lo abro luego:\n```sh\ngpx info "Ruta del mirador.gpx"\n```'),
    message(ana, 'm11', 5, false, '👍'),
    message(ana, 'm12', 2, true, 'Nos vemos el sábado', {isRead: false}),
    message(laptop, 'n1', 300, true, 'https://gato.ovh/notas', {isRead: false})
  ];
}

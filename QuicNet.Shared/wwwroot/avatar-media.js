/* Local-only media decoding. ImageDecoder preserves GIF/WebP/AVIF animation and disposal;
   engines without it use avatar-animation.js. */
import { isAvifSequence, avifAsMovie, parseGif, parseWebp, composer } from './avatar-animation.js';
const rasterTypes = ['image/jpeg','image/png','image/webp','image/avif','image/gif'];
export const MAX_AVATAR_BYTES = 512 * 1024;
export function checkDimensions(width, height) {
  if (!width || !height || width * height > 64 * 1024 * 1024 || width > 16384 || height > 16384) throw new Error('El contenido tiene una resolución demasiado grande. Usa una copia de menor resolución.');
}
function serialFrames(source) {
  let pending = Promise.resolve();
  const get = source.frameAt;
  source.frameAt = time => { const next = pending.then(() => get(time)); pending = next.catch(() => {}); return next; };
  return source;
}
function videoEvent(video, name) {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => finish(new Error('No se pudo leer el vídeo. Prueba un MP4 o WebM compatible.')), 15000);
    const success = () => finish(); const error = () => finish(new Error('El navegador no puede decodificar este vídeo. Prueba un MP4 o WebM compatible.'));
    function finish(error) { clearTimeout(timer); video.removeEventListener(name, success); video.removeEventListener('error', error); error ? reject(error) : resolve(); }
    video.addEventListener(name, success, { once: true }); video.addEventListener('error', error, { once: true });
  });
}
async function openVideo(blob) {
  const video = document.createElement('video'), url = URL.createObjectURL(blob);
  video.muted = true; video.playsInline = true; video.preload = 'auto';
  // WebKitGTK only refreshes the frames of a video that is on screen: detached, every seek shows the first one.
  video.setAttribute('aria-hidden', 'true');
  video.style.cssText = 'position:fixed;left:0;bottom:0;width:2px;height:2px;opacity:0.01;pointer-events:none;z-index:2147483647';
  document.body.append(video);
  const discard = () => { video.pause(); video.removeAttribute('src'); video.load(); video.remove(); URL.revokeObjectURL(url); };
  const ready = videoEvent(video, 'loadeddata'); video.src = url; video.load();
  try {
    await ready; checkDimensions(video.videoWidth, video.videoHeight);
    if (!Number.isFinite(video.duration) || video.duration <= 0) throw new Error('El vídeo no tiene una duración válida.');
    return serialFrames({ width: video.videoWidth, height: video.videoHeight, duration: video.duration, animated: true,
      async frameAt(time) {
        const target = Math.max(0, Math.min(video.duration - 0.001, time));
        if (Math.abs(video.currentTime - target) > 0.001 || video.readyState < 2) { const seeked = videoEvent(video, 'seeked'); video.currentTime = target; await seeked; }
        return { drawable: video, release() {} };
      }, close: discard
    });
  } catch (error) { discard(); throw error; }
}
const still = bitmap => ({ width: bitmap.width, height: bitmap.height, duration: 0, animated: false, async frameAt() { return { drawable: bitmap, release() {} }; }, close() { bitmap.close(); } });
function frameEnds(durations) {
  let total = 0;
  return durations.map(duration => total += Math.max(0.01, Math.min(10, duration)));
}
const frameIndex = (ends, time) => { const index = ends.findIndex(end => end > time); return index < 0 ? ends.length - 1 : index; };
/** GIF and animated WebP without ImageDecoder. Returns null for a single picture. */
async function openComposed(file) {
  const bytes = new Uint8Array(await file.arrayBuffer());
  const animation = file.type === 'image/gif' ? parseGif(bytes) : bytes.length > 20 && (bytes[20] & 2) && String.fromCharCode(...bytes.subarray(12, 16)) === 'VP8X' ? parseWebp(bytes) : null;
  if (!animation || animation.frames.length < 2) return null;
  if (animation.frames.length > 600) throw new Error('Usa una animación de hasta 600 fotogramas.');
  const { width, height, frames } = animation; checkDimensions(width, height);
  for (const frame of frames) checkDimensions(frame.width, frame.height);
  const ends = frameEnds(frames.map(frame => frame.duration)), canvas = composer(animation);
  await canvas.render(0);
  return serialFrames({ width, height, duration: ends.at(-1), animated: true,
    async frameAt(time) { return { drawable: await canvas.render(frameIndex(ends, time)), release() {} }; }, close() {}
  });
}
export async function openAvatarMedia(file) {
  if (!file || file.size > 50 * 1024 * 1024) throw new Error('Escoge una imagen, GIF, AVIF animado o vídeo de hasta 50 MB.');
  const isVideo = file.type.startsWith('video/') || /\.(mp4|webm|mov|m4v|mkv)$/i.test(file.name);
  if (isVideo) return openVideo(file);
  if (!rasterTypes.includes(file.type)) throw new Error('Formato no compatible. Escoge JPG, PNG, WebP, GIF, AVIF o un vídeo.');
  if (typeof ImageDecoder !== 'undefined' && file.type !== 'image/jpeg' && await ImageDecoder.isTypeSupported(file.type)) {
    const decoder = new ImageDecoder({ data: await file.arrayBuffer(), type: file.type, preferAnimation: true });
    try {
      await decoder.tracks.ready; await decoder.completed;
      const track = decoder.tracks.selectedTrack;
      if (!track || track.frameCount > 600) throw new Error('Usa una animación de hasta 600 fotogramas.');
      const first = (await decoder.decode({ frameIndex: 0 })).image;
      const width = first.displayWidth, height = first.displayHeight; checkDimensions(width, height);
      const animated = track.animated && track.frameCount > 1;
      if (!animated) {
        const bitmap = await createImageBitmap(first); first.close(); decoder.close();
        return still(bitmap);
      }
      const ends = []; let duration = 0;
      for (let index = 0; index < track.frameCount; index++) {
        const frame = index === 0 ? first : (await decoder.decode({ frameIndex: index })).image;
        checkDimensions(frame.displayWidth, frame.displayHeight);
        if (frame.displayWidth !== width || frame.displayHeight !== height) { frame.close(); throw new Error('Los fotogramas deben mantener la misma resolución.'); }
        duration += Math.max(0.01, Math.min(10, (frame.duration || 100000) / 1000000)); ends.push(duration); frame.close();
      }
      return serialFrames({ width, height, duration, animated: true,
        async frameAt(time) { let index = ends.findIndex(end => end > time); if (index < 0) index = ends.length - 1; const { image } = await decoder.decode({ frameIndex: index }); return { drawable: image, release() { image.close(); } }; },
        close() { decoder.close(); }
      });
    } catch (error) { decoder.close(); throw error; }
  }
  // Never flatten an animation silently on an engine without ImageDecoder.
  if (file.type === 'image/avif' && isAvifSequence(new Uint8Array(await file.slice(0, 128).arrayBuffer())))
    return openVideo(avifAsMovie(new Uint8Array(await file.arrayBuffer())));
  if (file.type === 'image/gif' || file.type === 'image/webp') {
    const animation = await openComposed(file);
    if (animation) return animation;
  }
  const bitmap = await createImageBitmap(file, { imageOrientation: 'from-image' });
  try { checkDimensions(bitmap.width, bitmap.height); } catch (error) { bitmap.close(); throw error; }
  return still(bitmap);
}

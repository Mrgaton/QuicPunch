import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';

// En el ámbito global, como en la página: dentro de node:vm cada acceso a Math es muy lento.
for (const file of ['qr-code.js', 'qr-reader.js'])
  (0, eval)(readFileSync(new URL('../../QuicNet.Shared/wwwroot/' + file, import.meta.url), 'utf8'));
const {QuicNetQr: qr, QuicNetQrReader: reader} = globalThis;

const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_';
const invitation = length => 'qp://' + Array.from({length}, (_, i) => alphabet[(i * 37 + i * i) % 64]).join('');
let seed = 11;
const random = () => (seed = seed * 48271 % 2147483647) / 2147483647;

// Una foto: giro, perspectiva, suavizado, sombra y ruido. `damage` tapa parte del código.
function photograph(text, {angle = 0, tilt = 0, half = 250, damage = 0, side = 720} = {}) {
  const grid = qr.matrix(text), size = grid.length + 8, data = new Uint8ClampedArray(side * side * 4);
  const cos = Math.cos(angle), sin = Math.sin(angle);
  const paper = (x, y) => {
    const column = Math.floor(x) - 4, row = Math.floor(y) - 4;
    if (x < 0 || y < 0 || x >= size || y >= size) return 120;
    if (damage && Math.hypot(column - size * .6, row - size * .6) < damage) return 255;
    return grid[row]?.[column] ? 0 : 255;
  };
  for (let y = 0; y < side; y++) for (let x = 0; x < side; x++) {
    let sum = 0;
    for (const [sx, sy] of [[.25, .25], [.75, .25], [.25, .75], [.75, .75]]) {
      const dx = (x + sx - side / 2) / half, dy = (y + sy - side / 2) / half, depth = 1 - tilt * dy;
      const u = (dx * cos + dy * sin) / depth, v = (dy * cos - dx * sin) / depth;
      sum += paper((u + 1) * size / 2, (v + 1) * size / 2);
    }
    const value = sum / 4 * (.45 + .4 * x / side) + 25 + (random() - .5) * 24, at = (y * side + x) * 4;
    data[at] = data[at + 1] = data[at + 2] = value; data[at + 3] = 255;
  }
  return {data, width: side, height: side};
}
const read = pixels => [0, 1, 2].map(attempt => reader.readFrame(pixels, attempt)).find(Boolean) ?? null;

// Los tamaños reales: un código Tor (94 letras), uno directo con IPv6 y uno con muchas direcciones.
for (const length of [60, 94, 150, 320]) {
  const text = invitation(length);
  for (const [name, options] of Object.entries({
    straight: {}, rotated: {angle: .6, half: 220}, upsideDown: {angle: 3.0}, tilted: {tilt: .15}, both: {angle: -1.1, tilt: .1, half: 230}
  })) assert.equal(read(photograph(text, options)), text, `${length} letters, ${name}`);
}
assert.equal(read(photograph(invitation(94), {damage: 4})), invitation(94), 'Error correction repairs a covered area');
assert.equal(read(photograph(invitation(94), {damage: 14})), null, 'A ruined code is refused instead of misread');
assert.equal(read(photograph('Año ✓ 你好', {angle: .2})), 'Año ✓ 你好', 'Text keeps its UTF-8 letters');

const noise = {data: Uint8ClampedArray.from({length: 400 * 400 * 4}, () => random() * 255), width: 400, height: 400};
assert.equal(read(noise), null);
assert.equal(read({data: new Uint8ClampedArray(4), width: 1, height: 1}), null);

// Todas las versiones: tamaño, alineación simétrica y espacio exacto para sus datos.
for (let version = 1; version <= 40; version++) {
  const {fixed} = qr.frame(version), size = version * 4 + 17;
  let cells = 0;
  qr.walk(fixed, () => cells++);
  assert.equal(fixed.length, size);
  assert.equal(cells >> 3, qr.layout(version, 'M').total, `Version ${version} holds its codewords`);
  if (version > 1) assert.equal(qr.alignment(version).at(-1), size - 7);
}
assert.throws(() => qr.matrix('x'.repeat(2400)), /demasiado largo/);
console.log('PASS QR codes: every version layout, rotated, tilted, shaded and damaged photos, foreign text and noise');

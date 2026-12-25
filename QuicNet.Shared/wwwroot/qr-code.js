// Código QR para la configuración de dos pasos: modo byte, corrección M y versiones 1 a 10
// (hasta 213 bytes). El secreto se dibuja aquí mismo; no sale hacia ningún servicio.
globalThis.QuicNetQr = (() => {
  // [palabras totales, corrección por bloque, bloques, centros de los patrones de alineación]
  const VERSIONS = [null, [26,10,1,[]], [44,16,1,[6,18]], [70,26,1,[6,22]], [100,18,2,[6,26]], [134,24,2,[6,30]],
    [172,16,4,[6,34]], [196,18,4,[6,22,38]], [242,22,4,[6,24,42]], [292,22,5,[6,26,46]], [346,26,5,[6,28,50]]];
  const EXP = new Array(512), LOG = new Array(256);
  for (let i = 0, x = 1; i < 255; i++) { EXP[i] = EXP[i + 255] = x; LOG[x] = i; x <<= 1; if (x & 256) x ^= 0x11d; }
  const multiply = (a, b) => a && b ? EXP[LOG[a] + LOG[b]] : 0;

  function correction(data, degree) {
    let generator = [1];
    for (let i = 0; i < degree; i++) {
      const next = new Array(generator.length + 1).fill(0);
      generator.forEach((value, index) => { next[index] ^= value; next[index + 1] ^= multiply(value, EXP[i]); });
      generator = next;
    }
    const remainder = new Array(degree).fill(0);
    for (const byte of data) {
      const factor = byte ^ remainder.shift();
      remainder.push(0);
      for (let i = 0; i < degree; i++) remainder[i] ^= multiply(generator[i + 1], factor);
    }
    return remainder;
  }

  function codewords(bytes, version) {
    const [total, ec, blocks] = VERSIONS[version];
    const capacity = total - ec * blocks;
    const bits = [];
    const push = (value, length) => { for (let i = length - 1; i >= 0; i--) bits.push(value >>> i & 1); };
    push(4, 4);
    push(bytes.length, version < 10 ? 8 : 16);
    bytes.forEach(byte => push(byte, 8));
    push(0, Math.min(4, capacity * 8 - bits.length));
    while (bits.length % 8) bits.push(0);
    const data = [];
    for (let i = 0; i < bits.length; i += 8) data.push(bits.slice(i, i + 8).reduce((value, bit) => value << 1 | bit, 0));
    for (let pad = 236; data.length < capacity; pad ^= 236 ^ 17) data.push(pad);

    const short = Math.floor(capacity / blocks), long = capacity % blocks;
    const parts = [];
    for (let i = 0, offset = 0; i < blocks; i++) {
      const length = short + (i >= blocks - long ? 1 : 0);
      const part = data.slice(offset, offset += length);
      parts.push({data: part, ec: correction(part, ec)});
    }
    const result = [];
    for (let i = 0; i <= short; i++) for (const part of parts) if (i < part.data.length) result.push(part.data[i]);
    for (let i = 0; i < ec; i++) for (const part of parts) result.push(part.ec[i]);
    return result;
  }

  function bch(value, generator, length) {
    let remainder = value << length;
    const top = bit => 31 - Math.clz32(bit);
    while (remainder && top(remainder) >= top(generator)) remainder ^= generator << (top(remainder) - top(generator));
    return value << length | remainder;
  }

  const MASKS = [(r, c) => (r + c) % 2, r => r % 2, (r, c) => c % 3, (r, c) => (r + c) % 3,
    (r, c) => (Math.floor(r / 2) + Math.floor(c / 3)) % 2, (r, c) => r * c % 2 + r * c % 3,
    (r, c) => (r * c % 2 + r * c % 3) % 2, (r, c) => ((r + c) % 2 + r * c % 3) % 2];

  function draw(words, version, mask) {
    const size = version * 4 + 17;
    const grid = Array.from({length: size}, () => new Array(size).fill(false));
    const fixed = Array.from({length: size}, () => new Array(size).fill(false));
    const set = (row, column, dark) => { grid[row][column] = !!dark; fixed[row][column] = true; };

    for (let i = 0; i < size; i++) { set(6, i, i % 2 === 0); set(i, 6, i % 2 === 0); }
    for (const [row, column] of [[3, 3], [3, size - 4], [size - 4, 3]])
      for (let dy = -4; dy <= 4; dy++) for (let dx = -4; dx <= 4; dx++) {
        const y = row + dy, x = column + dx, ring = Math.max(Math.abs(dx), Math.abs(dy));
        if (y >= 0 && y < size && x >= 0 && x < size) set(y, x, ring !== 2 && ring !== 4);
      }
    const centers = VERSIONS[version][3], last = centers[centers.length - 1];
    for (const row of centers) for (const column of centers) {
      if (row === 6 && (column === 6 || column === last) || row === last && column === 6) continue;
      for (let dy = -2; dy <= 2; dy++) for (let dx = -2; dx <= 2; dx++)
        set(row + dy, column + dx, Math.max(Math.abs(dx), Math.abs(dy)) !== 1);
    }

    const format = bch(mask, 0x537, 10) ^ 0x5412;
    const bit = i => format >>> i & 1;
    for (let i = 0; i <= 5; i++) set(i, 8, bit(i));
    set(7, 8, bit(6)); set(8, 8, bit(7)); set(8, 7, bit(8));
    for (let i = 9; i < 15; i++) set(8, 14 - i, bit(i));
    for (let i = 0; i < 8; i++) set(8, size - 1 - i, bit(i));
    for (let i = 8; i < 15; i++) set(size - 15 + i, 8, bit(i));
    set(size - 8, 8, true);
    if (version >= 7) {
      const info = bch(version, 0x1f25, 12);
      for (let i = 0; i < 18; i++) {
        const a = size - 11 + i % 3, b = Math.floor(i / 3);
        set(b, a, info >>> i & 1); set(a, b, info >>> i & 1);
      }
    }

    let index = 0;
    for (let right = size - 1; right >= 1; right -= 2) {
      if (right === 6) right = 5;
      for (let step = 0; step < size; step++) {
        const row = (right + 1 & 2) === 0 ? size - 1 - step : step;
        for (const column of [right, right - 1]) {
          if (fixed[row][column]) continue;
          const dark = index < words.length * 8 && words[index >>> 3] >>> (7 - (index & 7)) & 1;
          index++;
          grid[row][column] = !!dark !== (MASKS[mask](row, column) === 0);
        }
      }
    }
    return grid;
  }

  // Las cuatro penalizaciones de la norma: elegir bien la máscara ayuda a la cámara.
  function penalty(grid) {
    const size = grid.length;
    let score = 0, dark = 0;
    for (const lines of [grid, grid[0].map((_, column) => grid.map(row => row[column]))]) {
      for (const line of lines) {
        for (let i = 1, run = 1; i <= size; i++) {
          if (i < size && line[i] === line[i - 1]) run++;
          else { if (run >= 5) score += run - 2; run = 1; }
        }
        const text = line.map(Number).join('');
        for (const pattern of ['10111010000', '00001011101'])
          for (let at = text.indexOf(pattern); at >= 0; at = text.indexOf(pattern, at + 1)) score += 40;
      }
    }
    for (let row = 0; row < size; row++) for (let column = 0; column < size; column++) {
      if (grid[row][column]) dark++;
      if (row && column && grid[row][column] === grid[row - 1][column] && grid[row][column] === grid[row][column - 1] &&
          grid[row][column] === grid[row - 1][column - 1]) score += 3;
    }
    return score + Math.floor(Math.abs(dark * 100 / (size * size) - 50) / 5) * 10;
  }

  function matrix(text) {
    const bytes = [...new TextEncoder().encode(text)];
    const version = VERSIONS.findIndex((entry, i) => entry && bytes.length + (i < 10 ? 2 : 3) <= entry[0] - entry[1] * entry[2]);
    if (version < 0) throw new Error('El texto es demasiado largo para el código QR.');
    const words = codewords(bytes, version);
    let best = null, bestScore = Infinity;
    for (let mask = 0; mask < 8; mask++) {
      const grid = draw(words, version, mask), score = penalty(grid);
      if (score < bestScore) { best = grid; bestScore = score; }
    }
    return best;
  }

  // Siempre negro sobre blanco y con su margen, también en tema oscuro.
  function svg(text, label) {
    const grid = matrix(text), size = grid.length + 8, ns = 'http://www.w3.org/2000/svg';
    const node = document.createElementNS(ns, 'svg');
    node.setAttribute('viewBox', `0 0 ${size} ${size}`);
    node.setAttribute('role', 'img');
    node.setAttribute('aria-label', label);
    node.setAttribute('shape-rendering', 'crispEdges');
    const background = document.createElementNS(ns, 'rect');
    background.setAttribute('width', size); background.setAttribute('height', size); background.setAttribute('fill', '#fff');
    const path = document.createElementNS(ns, 'path');
    path.setAttribute('fill', '#000');
    path.setAttribute('d', grid.map((row, y) => row.map((dark, x) => dark ? `M${x + 4} ${y + 4}h1v1h-1z` : '').join('')).join(''));
    node.append(background, path);
    return node;
  }

  return {matrix, svg};
})();

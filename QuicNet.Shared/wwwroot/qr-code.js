// Generador de códigos QR: modo byte y versiones 1 a 40. Lo usan la verificación en dos pasos y los códigos
// de invitación. El contenido se dibuja aquí mismo; no sale hacia ningún servicio. qr-reader.js comparte su geometría.
globalThis.QuicNetQr = (() => {
  // Por nivel: [bits del formato, corrección por bloque de cada versión, bloques de cada versión].
  const LEVELS = {
    L: [1, [7,10,15,20,26,18,20,24,30,18,20,24,26,30,22,24,28,30,28,28,28,28,30,30,26,28,30,30,30,30,30,30,30,30,30,30,30,30,30,30],
      [1,1,1,1,1,2,2,2,2,4,4,4,4,4,6,6,6,6,7,8,8,9,9,10,12,12,12,13,14,15,16,17,18,19,19,20,21,22,24,25]],
    M: [0, [10,16,26,18,24,16,18,22,22,26,30,22,22,24,24,28,28,26,26,26,26,28,28,28,28,28,28,28,28,28,28,28,28,28,28,28,28,28,28,28],
      [1,1,1,2,2,4,4,4,5,5,5,8,9,9,10,10,11,13,14,16,17,17,18,20,21,23,25,26,28,29,31,33,35,37,38,40,43,45,47,49]],
    Q: [3, [13,22,18,26,18,24,18,22,20,24,28,26,24,20,30,24,28,28,26,30,28,30,30,30,30,28,30,30,30,30,30,30,30,30,30,30,30,30,30,30],
      [1,1,2,2,4,4,6,6,8,8,8,10,12,16,12,17,16,18,21,20,23,23,25,27,29,34,34,35,38,40,43,45,48,51,53,56,59,62,65,68]],
    H: [2, [17,28,22,16,22,28,26,26,24,28,24,28,22,24,24,30,28,28,26,28,30,24,30,30,30,30,30,30,30,30,30,30,30,30,30,30,30,30,30,30],
      [1,1,2,4,4,4,5,6,8,8,11,11,16,16,18,16,19,21,25,25,25,34,30,32,35,37,40,42,45,48,51,54,57,60,63,66,70,74,77,81]]
  };
  // Palabras totales, corrección por bloque y bloques de una versión.
  function layout(version, level) {
    const align = version > 1 ? Math.floor(version / 7) + 2 : 0;
    const modules = (16 * version + 128) * version + 64 - (align && (25 * align - 10) * align - 55) - (version > 6 ? 36 : 0);
    return {total: modules >> 3, ec: LEVELS[level][1][version - 1], blocks: LEVELS[level][2][version - 1]};
  }
  // Centros de los patrones de alineación.
  function alignment(version) {
    if (version === 1) return [];
    const count = Math.floor(version / 7) + 2, step = version === 32 ? 26 : Math.ceil((version * 4 + 4) / (count * 2 - 2)) * 2;
    return [6, ...Array.from({length: count - 1}, (_, i) => version * 4 + 10 - (count - 2 - i) * step)];
  }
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
    const {total, ec, blocks} = layout(version, 'M');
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

  // Las partes fijas del código. `fixed` marca las casillas que no llevan datos.
  function frame(version, mask = 0) {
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
    const centers = alignment(version), last = centers[centers.length - 1];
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
    return {grid, fixed};
  }

  // Recorre las casillas de datos en el orden de la norma.
  function walk(fixed, visit) {
    const size = fixed.length;
    let index = 0;
    for (let right = size - 1; right >= 1; right -= 2) {
      if (right === 6) right = 5;
      for (let step = 0; step < size; step++) {
        const row = (right + 1 & 2) === 0 ? size - 1 - step : step;
        for (const column of [right, right - 1]) if (!fixed[row][column]) visit(row, column, index++);
      }
    }
  }

  function draw(words, version, mask) {
    const {grid, fixed} = frame(version, mask);
    walk(fixed, (row, column, index) => {
      const dark = index < words.length * 8 && words[index >>> 3] >>> (7 - (index & 7)) & 1;
      grid[row][column] = !!dark !== (MASKS[mask](row, column) === 0);
    });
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
    let version = 1;
    for (; version <= 40; version++) {
      const {total, ec, blocks} = layout(version, 'M');
      if (bytes.length + (version < 10 ? 2 : 3) <= total - ec * blocks) break;
    }
    if (version > 40) throw new Error('El texto es demasiado largo para el código QR.');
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

  // Imagen PNG con un pie, lista para copiar o enviar. Módulos grandes: aguanta la compresión de los mensajes.
  function png(text, caption) {
    const grid = matrix(text), scale = Math.max(8, Math.ceil(880 / (grid.length + 8))), side = (grid.length + 8) * scale;
    const canvas = document.createElement('canvas'), context = canvas.getContext('2d');
    canvas.width = side; canvas.height = side + 72;
    context.fillStyle = '#fff'; context.fillRect(0, 0, canvas.width, canvas.height);
    context.fillStyle = '#000';
    grid.forEach((row, y) => row.forEach((dark, x) => { if (dark) context.fillRect((x + 4) * scale, (y + 4) * scale, scale, scale); }));
    context.font = '600 34px system-ui, sans-serif'; context.textAlign = 'center';
    context.fillText(caption, side / 2, side + 24, side - 48);
    return new Promise((resolve, reject) => canvas.toBlob(blob => blob ? resolve(blob) : reject(new Error('No se pudo crear la imagen.')), 'image/png'));
  }

  return {matrix, svg, png, layout, alignment, frame, walk, bch, MASKS, LEVELS, EXP, LOG};
})();

// Lector de códigos QR para fotogramas de la cámara e imágenes. Todo ocurre en este equipo: ni la imagen ni el
// resultado salen de aquí, y no depende de los servicios de Google ni de que el sistema traiga un lector.
globalThis.QuicNetQrReader = (() => {
  const {layout, alignment, frame, walk, bch, MASKS, LEVELS, EXP, LOG} = QuicNetQr;
  const levels = Object.keys(LEVELS);

  function grayscale({data, width, height}) {
    const gray = new Uint8Array(width * height);
    for (let i = 0, at = 0; i < gray.length; i++, at += 4) {
      // Lo transparente cuenta como papel blanco.
      const alpha = data[at + 3], value = (data[at] * 77 + data[at + 1] * 150 + data[at + 2] * 29) >> 8;
      gray[i] = alpha === 255 ? value : 255 - ((255 - value) * alpha >> 8);
    }
    return {gray, width, height};
  }

  // Umbral según la luz de alrededor: aguanta sombras y reflejos suaves.
  function binarize({gray, width, height}, share) {
    const stride = width + 1, sums = new Uint32Array(stride * (height + 1));
    for (let y = 0; y < height; y++) for (let x = 0, line = 0; x < width; x++)
      sums[(y + 1) * stride + x + 1] = sums[y * stride + x + 1] + (line += gray[y * width + x]);
    const radius = Math.max(8, Math.round(Math.min(width, height) * share / 2)), dark = new Uint8Array(width * height);
    for (let y = 0; y < height; y++) {
      const top = Math.max(0, y - radius), bottom = Math.min(height, y + radius + 1);
      for (let x = 0; x < width; x++) {
        const left = Math.max(0, x - radius), right = Math.min(width, x + radius + 1);
        const mean = (sums[bottom * stride + right] - sums[top * stride + right] - sums[bottom * stride + left] + sums[top * stride + left]) /
          ((right - left) * (bottom - top));
        dark[y * width + x] = gray[y * width + x] < mean * .94 - 2 ? 1 : 0;
      }
    }
    return {dark, width, height};
  }

  // Proporción 1:1:3:1:1 de las esquinas. Devuelve el tamaño del módulo o 0.
  function finderModule(runs) {
    const total = runs[0] + runs[1] + runs[2] + runs[3] + runs[4], module = total / 7, slack = module * .6;
    return total >= 7 && Math.abs(runs[0] - module) < slack && Math.abs(runs[1] - module) < slack &&
      Math.abs(runs[2] - 3 * module) < 2 * slack && Math.abs(runs[3] - module) < slack && Math.abs(runs[4] - module) < slack ? module : 0;
  }

  // Mide la misma proporción desde un centro en horizontal o en vertical.
  function crossCheck({dark, width, height}, x, y, dx, dy, limit) {
    const at = i => {
      const px = x + dx * i, py = y + dy * i;
      return px < 0 || py < 0 || px >= width || py >= height ? -1 : dark[py * width + px];
    };
    if (at(0) !== 1) return null;
    const runs = [0, 0, 1, 0, 0];
    let back = 1, ahead = 1;
    while (at(-back) === 1) { back++; runs[2]++; }
    const start = -back + 1;
    while (at(ahead) === 1) { ahead++; runs[2]++; }
    const middle = (start + ahead) / 2;
    while (at(-back) === 0 && runs[1] <= limit) { back++; runs[1]++; }
    while (at(-back) === 1 && runs[0] <= limit) { back++; runs[0]++; }
    while (at(ahead) === 0 && runs[3] <= limit) { ahead++; runs[3]++; }
    while (at(ahead) === 1 && runs[4] <= limit) { ahead++; runs[4]++; }
    const module = finderModule(runs);
    return module ? {module, center: (dx ? x : y) + middle} : null;
  }

  function findCorners(image) {
    const {dark, width, height} = image, found = [];
    for (let y = 0; y < height; y++) {
      const runs = [0, 0, 0, 0, 0];
      let color = 0;
      for (let x = 0; x <= width; x++) {
        const value = x < width ? dark[y * width + x] : 1 - color;
        if (value === color) { runs[4]++; continue; }
        // Al terminar un tramo oscuro, los cinco últimos pueden ser una esquina.
        const module = color === 1 ? finderModule(runs) : 0;
        if (module) {
          const middle = Math.floor(x - runs[4] - runs[3] - runs[2] / 2), limit = module * 3;
          const vertical = crossCheck(image, middle, y, 0, 1, limit);
          const row = vertical && Math.min(height - 1, Math.floor(vertical.center));
          const horizontal = vertical && crossCheck(image, middle, row, 1, 0, limit);
          if (horizontal && Math.max(vertical.module, horizontal.module) < 2.2 * Math.min(vertical.module, horizontal.module)) {
            const size = (vertical.module + horizontal.module) / 2, cx = horizontal.center, cy = vertical.center;
            const known = found.find(item => Math.hypot(item.x - cx, item.y - cy) < 2 * item.module);
            if (known) {
              const n = known.count++;
              known.x = (known.x * n + cx) / (n + 1); known.y = (known.y * n + cy) / (n + 1);
              known.module = (known.module * n + size) / (n + 1);
            } else found.push({x: cx, y: cy, module: size, count: 1});
          }
        }
        runs.shift(); runs.push(1); color = value;
      }
    }
    return found.sort((a, b) => b.count - a.count).slice(0, 12);
  }

  // Grupos de tres esquinas que pueden formar un código, del más al menos probable.
  function findTriples(corners) {
    const triples = [];
    for (let i = 0; i < corners.length; i++) for (let j = i + 1; j < corners.length; j++) for (let k = j + 1; k < corners.length; k++) {
      const set = [corners[i], corners[j], corners[k]], sizes = set.map(item => item.module);
      const spread = Math.max(...sizes) / Math.min(...sizes);
      if (spread > 2) continue;
      // La esquina superior izquierda queda frente al lado más largo.
      const opposite = set.map((_, n) => Math.hypot(set[(n + 1) % 3].x - set[(n + 2) % 3].x, set[(n + 1) % 3].y - set[(n + 2) % 3].y));
      const vertex = opposite.indexOf(Math.max(...opposite)), long = opposite[vertex];
      const a = opposite[(vertex + 1) % 3], b = opposite[(vertex + 2) % 3];
      const square = Math.abs(long * long - a * a - b * b) / (long * long), ratio = Math.max(a, b) / Math.min(a, b);
      if (square > .5 || ratio > 2 || Math.min(a, b) < 12 * Math.min(...sizes)) continue;
      let [topLeft, topRight, bottomLeft] = [set[vertex], set[(vertex + 1) % 3], set[(vertex + 2) % 3]];
      if ((topRight.x - topLeft.x) * (bottomLeft.y - topLeft.y) - (topRight.y - topLeft.y) * (bottomLeft.x - topLeft.x) < 0)
        [topRight, bottomLeft] = [bottomLeft, topRight];
      // Una esquina de verdad se repite en unas tres filas por módulo; una casualidad, en muy pocas.
      const doubt = set.reduce((sum, item) => sum + Math.max(0, 1 - item.count / (2 * item.module)), 0);
      triples.push({topLeft, topRight, bottomLeft, cost: square + (ratio - 1) + (spread - 1) + doubt});
    }
    return triples.sort((a, b) => a.cost - b.cost).slice(0, 6);
  }

  // Perspectiva que lleva los centros de las esquinas, en módulos, a la imagen.
  function perspective(points, size) {
    const [x0, y0, x1, y1, x2, y2, x3, y3] = points, side = size - 7;
    const dx1 = x1 - x2, dx2 = x3 - x2, dx3 = x0 - x1 + x2 - x3, dy1 = y1 - y2, dy2 = y3 - y2, dy3 = y0 - y1 + y2 - y3;
    const base = dx1 * dy2 - dx2 * dy1;
    const g = (dx3 * dy2 - dx2 * dy3) / base, h = (dx1 * dy3 - dx3 * dy1) / base;
    const a = x1 - x0 + g * x1, b = x3 - x0 + h * x3, d = y1 - y0 + g * y1, e = y3 - y0 + h * y3;
    return (column, row) => {
      const u = (column - 3) / side, v = (row - 3) / side, w = g * u + h * v + 1;
      return [(a * u + b * v + x0) / w, (d * u + e * v + y0) / w];
    };
  }

  const templates = new Map();
  function template(version) {
    if (templates.has(version)) return templates.get(version);
    const {grid, fixed} = frame(version), size = grid.length, centers = alignment(version), last = centers.at(-1);
    const corner = [], cells = [];
    const add = (list, row, column) => list.push([column, row, grid[row][column] ? 1 : 0]);
    for (let i = 8; i < size - 8; i++) { add(cells, 6, i); add(cells, i, 6); }
    for (const [top, left] of [[0, 0], [0, size - 7], [size - 7, 0]])
      for (let row = 0; row < 7; row++) for (let column = 0; column < 7; column++) add(cells, top + row, left + column);
    for (const row of centers) for (const column of centers) {
      if (row === 6 && (column === 6 || column === last) || row === last && column === 6) continue;
      for (let dy = -2; dy <= 2; dy++) for (let dx = -2; dx <= 2; dx++) {
        add(cells, row + dy, column + dx);
        if (row === last && column === last) add(corner, row + dy, column + dx);
      }
    }
    const result = {size, fixed, cells, corner};
    templates.set(version, result);
    return result;
  }

  const CENTER = [[0, 0]], SAMPLES = [[0, 0], [-.25, -.25], [.25, -.25], [-.25, .25], [.25, .25]];
  // Cuánto coincide la rejilla con las partes conocidas del código, entre 0 y 1.
  function fitness({dark, width, height}, points, size, cells, samples = SAMPLES) {
    const project = perspective(points, size);
    let match = 0;
    for (const [column, row, value] of cells) for (const [dx, dy] of samples) {
      const [x, y] = project(column + dx, row + dy), px = Math.floor(x), py = Math.floor(y);
      if (px >= 0 && py >= 0 && px < width && py < height && dark[py * width + px] === value) match++;
    }
    return match / (cells.length * samples.length);
  }

  // La cuarta esquina no tiene marca: se busca su patrón de alineación y después se ajustan las cuatro.
  function fit(image, {topLeft, topRight, bottomLeft}, version) {
    const {size, cells, corner} = template(version), module = (topLeft.module + topRight.module + bottomLeft.module) / 3;
    let points = [topLeft.x, topLeft.y, topRight.x, topRight.y, topRight.x + bottomLeft.x - topLeft.x,
      topRight.y + bottomLeft.y - topLeft.y, bottomLeft.x, bottomLeft.y];
    if (corner.length) {
      const reach = Math.max(4, Math.round(size / 3)), base = points, places = [];
      for (let dy = -reach; dy <= reach; dy++) for (let dx = -reach; dx <= reach; dx++) {
        const next = [...base];
        next[4] += dx * module; next[5] += dy * module;
        places.push({next, score: fitness(image, next, size, corner, CENTER) - Math.hypot(dx, dy) * .004});
      }
      // Los datos pueden imitar ese patrón: entre los mejores sitios decide el código entero.
      const score = place => fitness(image, place.next, size, cells, CENTER);
      points = places.sort((a, b) => b.score - a.score).slice(0, 8).reduce((best, place) => score(place) > score(best) ? place : best).next;
    }
    let best = fitness(image, points, size, cells);
    for (let step = module; step > module / 10; step /= 2) for (let pass = 0, improved = true; improved && pass < 3; pass++) {
      improved = false;
      for (let i = 0; i < 8; i++) for (const sign of [-1, 1]) {
        const next = [...points];
        next[i] += sign * step;
        const score = fitness(image, next, size, cells);
        if (score > best) { best = score; points = next; improved = true; }
      }
    }
    return {points, score: best};
  }

  function sample({dark, width, height}, points, size) {
    const project = perspective(points, size);
    return Array.from({length: size}, (_, row) => Array.from({length: size}, (_, column) => {
      let votes = 0;
      for (const [dx, dy] of SAMPLES) {
        const [x, y] = project(column + dx, row + dy), px = Math.floor(x), py = Math.floor(y);
        if (px >= 0 && py >= 0 && px < width && py < height) votes += dark[py * width + px];
      }
      return votes > 2 ? 1 : 0;
    }));
  }

  function readFormat(grid) {
    const size = grid.length;
    let first = 0, second = 0;
    const put = (row, column, i) => { first |= grid[row][column] << i; };
    for (let i = 0; i <= 5; i++) put(i, 8, i);
    put(7, 8, 6); put(8, 8, 7); put(8, 7, 8);
    for (let i = 9; i < 15; i++) put(8, 14 - i, i);
    for (let i = 0; i < 8; i++) second |= grid[8][size - 1 - i] << i;
    for (let i = 8; i < 15; i++) second |= grid[size - 15 + i][8] << i;
    let best = null, distance = 4;
    for (const level of levels) for (let mask = 0; mask < 8; mask++) {
      const expected = bch(LEVELS[level][0] << 3 | mask, 0x537, 10) ^ 0x5412;
      for (const read of [first, second]) {
        let errors = 0;
        for (let bits = read ^ expected; bits; bits &= bits - 1) errors++;
        if (errors < distance) { distance = errors; best = {level, mask}; }
      }
    }
    return best;
  }

  const multiply = (a, b) => a && b ? EXP[LOG[a] + LOG[b]] : 0;
  const inverse = value => EXP[255 - LOG[value]];
  // Polinomios de menor a mayor grado.
  const evaluate = (polynomial, x) => polynomial.reduceRight((sum, value) => multiply(sum, x) ^ value, 0);

  // Reed-Solomon: corrige el bloque en el sitio. Devuelve false si tiene demasiados errores.
  function repair(block, ec) {
    const syndromes = Array.from({length: ec}, (_, i) => block.reduce((sum, value) => multiply(sum, EXP[i]) ^ value, 0));
    if (syndromes.every(value => value === 0)) return true;
    let locator = [1], previous = [1], length = 0, shift = 1, scale = 1;
    for (let n = 0; n < ec; n++) {
      let delta = syndromes[n];
      for (let i = 1; i <= length; i++) delta ^= multiply(locator[i] || 0, syndromes[n - i]);
      if (!delta) { shift++; continue; }
      const factor = multiply(delta, inverse(scale)), before = locator;
      locator = Array.from({length: Math.max(locator.length, previous.length + shift)},
        (_, i) => (locator[i] || 0) ^ multiply(factor, previous[i - shift] || 0));
      if (2 * length <= n) { length = n + 1 - length; previous = before; scale = delta; shift = 1; }
      else shift++;
    }
    if (2 * length > ec) return false;
    const evaluator = Array.from({length: ec}, (_, i) => {
      let sum = 0;
      for (let j = 0; j <= i; j++) sum ^= multiply(locator[j] || 0, syndromes[i - j]);
      return sum;
    });
    const derivative = locator.slice(1).map((value, i) => i % 2 ? 0 : value);
    let fixed = 0;
    for (let position = 0; position < block.length; position++) {
      const root = EXP[(255 - position) % 255];
      if (evaluate(locator, root)) continue;
      const slope = evaluate(derivative, root);
      if (!slope) return false;
      block[block.length - 1 - position] ^= multiply(EXP[position], multiply(evaluate(evaluator, root), inverse(slope)));
      fixed++;
    }
    return fixed === length;
  }

  function readWords(grid, version, {level, mask}) {
    const {total, ec, blocks} = layout(version, level), words = new Uint8Array(total);
    walk(template(version).fixed, (row, column, index) => {
      if (index < total * 8 && grid[row][column] ^ (MASKS[mask](row, column) === 0 ? 1 : 0)) words[index >>> 3] |= 128 >>> (index & 7);
    });
    const capacity = total - ec * blocks, short = Math.floor(capacity / blocks), long = capacity % blocks;
    const parts = Array.from({length: blocks}, () => []);
    let at = 0;
    for (let i = 0; i <= short; i++) for (let n = i < short ? 0 : blocks - long; n < blocks; n++) parts[n].push(words[at++]);
    for (let i = 0; i < ec; i++) for (const part of parts) part.push(words[at++]);
    const data = [];
    for (const part of parts) {
      if (!repair(part, ec)) return null;
      data.push(...part.slice(0, -ec));
    }
    return data;
  }

  const ALPHANUMERIC = '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:';
  function readText(data, version) {
    let at = 0;
    const take = count => {
      let value = 0;
      for (; count > 0; count--, at++) value = value << 1 | (data[at >>> 3] >>> (7 - (at & 7)) & 1);
      return value;
    };
    const size = version < 10 ? 0 : version < 27 ? 1 : 2, bytes = [];
    const write = text => { for (const letter of text) bytes.push(letter.charCodeAt(0)); };
    while (data.length * 8 - at >= 4) {
      const mode = take(4);
      if (mode === 0) break;
      if (mode === 7) { const first = take(8); if (first & 128) take(first & 64 ? 16 : 8); continue; }
      if (mode === 4) {
        for (let left = take(size ? 16 : 8); left > 0 && at < data.length * 8; left--) bytes.push(take(8));
      } else if (mode === 2) {
        let left = take(9 + size * 2);
        for (; left > 1; left -= 2) { const pair = take(11); write(ALPHANUMERIC[Math.floor(pair / 45)] ?? ''); write(ALPHANUMERIC[pair % 45]); }
        if (left) write(ALPHANUMERIC[take(6)] ?? '');
      } else if (mode === 1) {
        let left = take(10 + size * 2);
        for (; left > 2; left -= 3) write(String(take(10)).padStart(3, '0'));
        if (left) write(String(take(left === 2 ? 7 : 4)).padStart(left, '0'));
      } else return null;
    }
    return new TextDecoder().decode(new Uint8Array(bytes));
  }

  function decode(image) {
    for (const triple of findTriples(findCorners(image))) {
      const {topLeft, topRight, bottomLeft} = triple;
      const across = Math.hypot(topRight.x - topLeft.x, topRight.y - topLeft.y), down = Math.hypot(bottomLeft.x - topLeft.x, bottomLeft.y - topLeft.y);
      // En un código girado, la línea horizontal cruza la esquina en diagonal y mide un módulo mayor que el real.
      const tilt = (from, to, length) => Math.max(Math.abs(to.x - from.x), Math.abs(to.y - from.y)) / length;
      const modules = (across / tilt(topLeft, topRight, across) / ((topLeft.module + topRight.module) / 2) +
        down / tilt(topLeft, bottomLeft, down) / ((topLeft.module + bottomLeft.module) / 2)) / 2;
      const guess = Math.round((modules + 7 - 17) / 4), spread = Math.max(1, Math.round(guess * .12));
      const versions = [guess];
      for (let i = 1; i <= spread; i++) versions.push(guess - i, guess + i);
      const fits = versions.filter(version => version >= 1 && version <= 40)
        .map(version => ({version, ...fit(image, triple, version)})).filter(item => item.score > .75).sort((a, b) => b.score - a.score);
      for (const {version, points} of fits.slice(0, 2)) {
        const grid = sample(image, points, version * 4 + 17), format = readFormat(grid);
        const data = format && readWords(grid, version, format), text = data && readText(data, version);
        if (text) return text;
      }
    }
    return null;
  }

  // Tamaño de la zona que decide si un punto es oscuro. La cámara prueba uno por fotograma; una imagen, todos.
  const SHARES = [.25, .08, .7];
  const readFrame = (pixels, attempt = 0) => decode(binarize(grayscale(pixels), SHARES[attempt % SHARES.length]));

  /** Lee el QR de una imagen (Blob o File). Devuelve su texto o null. */
  async function readImage(blob) {
    const bitmap = await createImageBitmap(blob, {imageOrientation: 'from-image'});
    try {
      const longest = Math.max(bitmap.width, bitmap.height), canvas = document.createElement('canvas');
      const context = canvas.getContext('2d', {willReadFrequently: true});
      // Un código pequeño dentro de una foto grande necesita más detalle; uno enorme se lee mejor reducido.
      const sides = [...new Set([900, 1600, 450, 2600].map(side => Math.min(side, longest)))];
      for (const side of sides) {
        const scale = side / longest;
        // Margen blanco: hay capturas recortadas justo por el borde del código.
        const width = Math.max(1, Math.round(bitmap.width * scale)), height = Math.max(1, Math.round(bitmap.height * scale));
        canvas.width = width + 16; canvas.height = height + 16;
        context.fillStyle = '#fff'; context.fillRect(0, 0, canvas.width, canvas.height);
        context.imageSmoothingQuality = 'high';
        context.drawImage(bitmap, 8, 8, width, height);
        const image = grayscale(context.getImageData(0, 0, canvas.width, canvas.height));
        for (const share of SHARES) { const text = decode(binarize(image, share)); if (text) return text; }
        // Deja respirar a la interfaz entre tamaños.
        await new Promise(resolve => setTimeout(resolve));
      }
      return null;
    } finally { bitmap.close(); }
  }

  return {readFrame, readImage};
})();

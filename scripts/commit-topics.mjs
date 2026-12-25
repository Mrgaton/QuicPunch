// Reparte un árbol de trabajo grande en commits por tema sin leer el diff entero, compilando cada commit antes de
// mover la rama. También ejecuta una orden sobre una versión anterior, para saber si un fallo ya estaba.
//
//   node scripts/commit-topics.mjs digest [rutas...] [--base <ref>]
//   node scripts/commit-topics.mjs apply <plan> [--dry-run] [--verify | --verify-cmd "<orden>"] [--copy <ruta>]
//   node scripts/commit-topics.mjs baseline <ref> [--copy <ruta>] -- <orden...>
//
// Plan (un bloque por commit, en orden):
//   == Asunto del commit
//   Cuerpo opcional.
//   --
//   carpeta/**                 archivos completos (ruta o comodín; «**» recoge lo que quede)
//   ruta/Archivo.cs #0,3-4     bloques sueltos, numerados como en «digest <ruta>»
//   ruta/Archivo.cs :10-40     líneas añadidas, por su número en el archivo nuevo
//   ruta/Archivo.cs ~7-9       líneas retiradas, por su número en el archivo anterior
//   ruta/Archivo.cs <= copia   tras este commit el archivo queda como «copia» (estados que no salen de las líneas)
//   == excluir                 lo que se queda sin confirmar
import { execFileSync, spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, unlinkSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const VERIFY = 'dotnet build QuicPunchTests/QuicPunchTests.csproj -p:DesignTimeBuild=true -p:BuildProjectReferences=true -nologo -v q -clp:ErrorsOnly';
const EXCLUDE = 'excluir';

let repo;
function git(args, { input, env, binary } = {}) {
  const out = execFileSync('git', ['-c', 'core.quotePath=false', '-c', 'core.safecrlf=false', ...args], {
    cwd: repo, input, env: { ...process.env, ...env }, maxBuffer: 1 << 30, stdio: ['pipe', 'pipe', 'pipe'],
  });
  return binary ? out : out.toString('utf8');
}
const fail = message => { throw new Error(message); };
const splitLines = buffer => buffer.toString('latin1').match(/[^\n]*\n|[^\n]+$/g) ?? [];

/** Árbol con todo lo que hay en la carpeta, escrito en un índice aparte para no tocar el del repositorio. */
function snapshot(scratch) {
  const index = path.join(scratch, 'worktree.index');
  const real = path.resolve(repo, git(['rev-parse', '--git-path', 'index']).trim());
  if (existsSync(real)) copyFileSync(real, index);
  git(['add', '-A'], { env: { GIT_INDEX_FILE: index } });
  return git(['write-tree'], { env: { GIT_INDEX_FILE: index } }).trim();
}

/** Archivos cambiados entre dos árboles, con sus bloques (posiciones desde 0). */
export function changes(base, tree) {
  const raw = git(['diff-tree', '-r', '--no-renames', '--raw', '--no-abbrev', '-z', base, tree]).split('\0');
  const files = [];
  for (let i = 0; i + 1 < raw.length; i += 2) {
    const [oldMode, newMode, oldSha, newSha, status] = raw[i].slice(1).split(' ');
    files.push({ path: raw[i + 1], oldMode, newMode, oldSha, newSha, status, hunks: [], binary: false });
  }
  const patch = git(['diff-tree', '-r', '--no-renames', '-p', '-U0', '--diff-algorithm=histogram', '--no-color', '--no-ext-diff', base, tree], { binary: true }).toString('latin1');
  const sections = patch.split(/^diff --git /m).slice(1);
  if (sections.length !== files.length) fail(`git devolvió ${sections.length} diferencias para ${files.length} archivos (¿un cambio de tipo de archivo?)`);
  files.forEach((file, at) => {
    file.binary = /^(Binary files|GIT binary patch)/m.test(sections[at]);
    for (const m of sections[at].matchAll(/^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@/gm)) {
      const al = Number(m[2] ?? 1), bl = Number(m[4] ?? 1);
      file.hunks.push({ a: al ? Number(m[1]) - 1 : Number(m[1]), al, b: bl ? Number(m[3]) - 1 : Number(m[3]), bl });
    }
  });
  return files;
}

function blobs(shas) {
  const wanted = [...new Set(shas.filter(sha => !/^0+$/.test(sha)))];
  const found = new Map();
  if (!wanted.length) return found;
  const out = git(['cat-file', '--batch'], { input: wanted.join('\n') + '\n', binary: true });
  let at = 0;
  for (const sha of wanted) {
    const end = out.indexOf(10, at);
    const size = Number(out.toString('latin1', at, end).split(' ')[2]);
    found.set(sha, out.subarray(end + 1, end + 1 + size));
    at = end + 2 + size;
  }
  return found;
}

// --- Resumen ---

const DECLARATION = /\b(?:class|record|struct|interface|enum|function|def)\s+([A-Za-z_]\w+)|\b(?:public|internal|private|protected|static|async)\b[^=(]*?\b([A-Za-z_]\w+)\s*(?:<[^>]*>)?\(/;
const utf8 = line => Buffer.from(line, 'latin1').toString('utf8').trim();

function hint(file, lines) {
  if (file.status === 'A') {
    const comment = lines.slice(0, 6).map(utf8).find(x => /^(\/\/|#(?!!)|<!--|\/\*)/.test(x));
    if (comment) return comment.replace(/^[/#*<!-]+\s*/, '');
  }
  const added = file.hunks.flatMap(h => lines.slice(h.b, h.b + h.bl));
  const names = new Set();
  for (const line of added) {
    const m = DECLARATION.exec(line);
    if (m) names.add(m[1] ?? m[2]);
    if (names.size === 5) break;
  }
  return names.size ? [...names].join(', ') : utf8(added.find(x => /\w{3}/.test(x)) ?? '');
}

function digest(files, only, width = 100) {
  const content = blobs(files.flatMap(f => [f.oldSha, f.newSha]));
  const lines = f => splitLines(content.get(f.newSha) ?? Buffer.alloc(0));
  const clip = text => text.length > width ? text.slice(0, width - 1) + '…' : text;
  const out = [];
  if (only.length) {
    for (const file of files.filter(f => only.some(p => matches(p, f.path)))) {
      const now = lines(file), before = splitLines(content.get(file.oldSha) ?? Buffer.alloc(0));
      out.push(`${file.status} ${file.path}`);
      file.hunks.forEach((h, i) => {
        const range = (from, n) => n ? `${from + 1}${n > 1 ? '-' + (from + n) : ''}` : '';
        const sample = h.bl ? now.slice(h.b, h.b + h.bl) : before.slice(h.a, h.a + h.al);
        out.push(`  #${i} :${range(h.b, h.bl)} ~${range(h.a, h.al)}  ${clip(utf8(sample.find(x => /\w{3}/.test(x)) ?? sample[0] ?? ''))}`);
      });
    }
    return out.join('\n');
  }
  const count = (f, key) => f.hunks.reduce((sum, h) => sum + h[key], 0);
  out.push(`${files.length} archivos, +${files.reduce((s, f) => s + count(f, 'bl'), 0)} -${files.reduce((s, f) => s + count(f, 'al'), 0)}`);
  let folder;
  for (const file of files) {
    const dir = path.posix.dirname(file.path);
    if (dir !== folder) out.push(`${folder = dir}/`);
    const size = file.binary ? 'bin' : `+${count(file, 'bl')} -${count(file, 'al')} #${file.hunks.length}`;
    out.push(clip(`  ${file.status} ${path.posix.basename(file.path)} ${size}${file.binary || file.status === 'D' ? '' : '  ' + hint(file, lines(file))}`));
  }
  return out.join('\n');
}

// --- Plan ---

function matches(pattern, file) {
  if (pattern === file) return true;
  const regex = pattern.replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*\*\/|\*\*|\*|\?/g,
    token => token === '**/' ? '(?:.*/)?' : token === '**' ? '.*' : token === '*' ? '[^/]*' : '[^/]');
  return new RegExp(`^${regex}$`).test(file);
}

const numbers = text => text.split(',').flatMap(part => {
  const [from, to = from] = part.split('-').map(Number);
  if (!Number.isInteger(from) || !Number.isInteger(to) || to < from) fail(`rango no válido: ${text}`);
  return Array.from({ length: to - from + 1 }, (_, i) => from + i);
});

export function parsePlan(text) {
  const groups = [];
  let group, inBody = false;
  for (const line of text.replace(/\r\n/g, '\n').split('\n')) {
    if (line.startsWith('== ')) {
      group = { subject: line.slice(3).trim(), body: [], selectors: [] };
      group.excluded = group.subject === EXCLUDE;
      inBody = !group.excluded;
      groups.push(group);
    } else if (!group) {
      if (line.trim() && !line.startsWith('#')) fail(`texto antes del primer «==»: ${line}`);
    } else if (line.trim() === '--') inBody = false;
    else if (inBody) group.body.push(line);
    else if (line.trim() && !line.startsWith('#')) {
      const m = /^(.+?)(?:\s+(#|:|~)([\d,-]+)|\s+<=\s+(.+))?$/.exec(line.trim());
      group.selectors.push({ pattern: m[1], kind: m[2] ?? (m[4] ? '<=' : 'file'), numbers: m[3] ? numbers(m[3]) : null, source: m[4] });
    }
  }
  // Los excluidos no forman commit: van detrás de todos.
  groups.sort((a, b) => a.excluded - b.excluded);
  return groups;
}

/** Asigna cada línea cambiada a un commit. Devuelve los problemas en lugar de adivinar. */
export function assign(files, groups) {
  const problems = [], used = new Set();
  const byPath = new Map(files.map(f => [f.path, f]));
  const content = blobs(files.flatMap(f => [f.oldSha, f.newSha]));
  const trimmed = sha => splitLines(content.get(sha) ?? Buffer.alloc(0)).map(x => x.trimEnd());
  for (const file of files) {
    const before = trimmed(file.oldSha), after = trimmed(file.newSha);
    const rules = groups.flatMap((g, k) => g.selectors.map(s => ({ ...s, k, s })).filter(r => matches(r.pattern, file.path)));
    rules.forEach(r => used.add(r.s));
    const whole = rules.filter(r => r.kind === 'file');
    const exact = whole.filter(r => r.pattern === file.path);
    if (exact.length > 1) problems.push(`${file.path}: asignado entero dos veces`);
    const rest = (exact[0] ?? whole.find(r => r.pattern !== '**') ?? whole[0])?.k;
    const pick = (kind, n) => {
      const hits = rules.filter(r => r.kind === kind && r.numbers.includes(n));
      if (hits.length > 1) problems.push(`${file.path}: ${kind}${n} asignado dos veces`);
      return hits[0]?.k;
    };
    for (const r of rules.filter(r => r.kind === '#'))
      for (const n of r.numbers) if (n >= file.hunks.length) problems.push(`${file.path}: no existe el bloque #${n}`);
    for (const r of rules.filter(r => r.kind === ':' || r.kind === '~'))
      for (const n of r.numbers)
        if (!file.hunks.some(h => r.kind === ':' ? n > h.b && n <= h.b + h.bl : n > h.a && n <= h.a + h.al)) problems.push(`${file.path}: ${r.kind}${n} no es una línea cambiada`);
    file.snapshots = rules.filter(r => r.kind === '<=');
    if (!file.hunks.length) {
      file.group = rest;
      if (rest === undefined) problems.push(`sin asignar: ${file.path}`);
      continue;
    }
    file.hunks.forEach((h, i) => {
      const hunk = pick('#', i);
      h.added = Array.from({ length: h.bl }, (_, n) => pick(':', h.b + n + 1) ?? hunk ?? rest);
      // Lo retirado que reaparece igual viaja con su gemela; el resto desaparece con el primer reemplazo que llega.
      const byLine = h.added.filter((k, n) => k !== undefined && rules.some(r => r.kind === ':' && r.numbers.includes(h.b + n + 1)));
      h.twins = new Map();
      let last = -1;
      h.removed = Array.from({ length: h.al }, (_, n) => {
        const twin = h.added.findIndex((_, m) => m > last && after[h.b + m] === before[h.a + n]);
        const own = pick('~', h.a + n + 1) ?? hunk;
        if (twin >= 0 && (own === undefined || own === h.added[twin])) {
          h.twins.set(last = twin, n);
          return h.added[twin];
        }
        return own ?? (byLine.length ? Math.min(...byLine) : rest);
      });
      if ([...h.added, ...h.removed].includes(undefined)) problems.push(`sin asignar: ${file.path} #${i}`);
    });
  }
  for (const [k, g] of groups.entries()) for (const s of g.selectors) {
    if (!used.has(s) && s.pattern !== '**') problems.push(`no coincide con ningún cambio: ${s.pattern}`);
    if (s.kind !== 'file' && !byPath.has(s.pattern)) problems.push(`los bloques y líneas piden la ruta exacta: ${s.pattern} (commit ${k + 1})`);
  }
  return [...new Set(problems)];
}

function contentAt(file, k, before, after) {
  const old = splitLines(before), now = splitLines(after), out = [];
  let at = 0;
  for (const h of file.hunks) {
    out.push(...old.slice(at, h.a));
    // Lo que aún no se ha retirado va antes de lo nuevo; las gemelas conservan su sitio.
    const paired = new Set(h.twins.values());
    let next = 0;
    const flush = () => {
      for (; next < h.al && !paired.has(next); next++) if (h.removed[next] > k) out.push(old[h.a + next]);
    };
    flush();
    h.added.forEach((group, m) => {
      const twin = h.twins.get(m);
      if (group <= k) out.push(now[h.b + m]);
      else if (twin !== undefined) out.push(old[h.a + twin]);
      if (twin !== undefined) {
        next = twin + 1;
        flush();
      }
    });
    at = h.a + h.al;
  }
  out.push(...old.slice(at));
  // Un último renglón sin salto no puede quedar pegado al siguiente.
  return Buffer.from(out.map((line, i) => i + 1 < out.length && !line.endsWith('\n') ? line + '\n' : line).join(''), 'latin1');
}

/** Crea los commits como objetos sueltos: no mueve la rama ni toca el índice ni la carpeta. */
function build(base, files, groups, scratch) {
  const env = { GIT_INDEX_FILE: path.join(scratch, 'commit.index') };
  git(['read-tree', base], { env });
  const sign = git(['config', '--default', 'false', '--bool', 'commit.gpgsign']).trim() === 'true' ? ['-S'] : [];
  const content = blobs(files.flatMap(f => [f.oldSha, f.newSha]));
  const commits = [];
  let parent = base;
  for (const [k, group] of groups.entries()) {
    if (group.excluded) continue;
    const entries = [];
    for (const file of files) {
      const copy = file.snapshots.find(s => s.k === k);
      const whole = !file.hunks.length;
      if (!copy && (whole ? file.group !== k : !file.hunks.some(h => h.added.includes(k) || h.removed.includes(k)))) continue;
      const all = whole || file.hunks.every(h => [...h.added, ...h.removed].every(x => x <= k));
      if (copy) {
        const sha = git(['hash-object', '-w', `--path=${file.path}`, '--stdin'], { input: readFileSync(path.resolve(repo, copy.source)) }).trim();
        entries.push(`${file.status === 'D' ? file.oldMode : file.newMode} ${sha}\t${file.path}`);
      } else if (all && file.status === 'D') entries.push(`0 ${'0'.repeat(40)}\t${file.path}`);
      else if (all) entries.push(`${file.newMode} ${file.newSha}\t${file.path}`);
      else {
        const data = contentAt(file, k, content.get(file.oldSha) ?? Buffer.alloc(0), content.get(file.newSha) ?? Buffer.alloc(0));
        const sha = git(['hash-object', '-w', '--no-filters', '--stdin'], { input: data }).trim();
        entries.push(`${file.status === 'D' ? file.oldMode : file.newMode} ${sha}\t${file.path}`);
      }
    }
    if (!entries.length) fail(`el commit «${group.subject}» no tiene cambios`);
    git(['update-index', '-z', '--index-info'], { env, input: entries.join('\0') + '\0' });
    const tree = git(['write-tree'], { env }).trim();
    const message = [group.subject, group.body.join('\n').trim()].filter(Boolean).join('\n\n') + '\n';
    parent = git(['commit-tree', tree, '-p', parent, ...sign, '-F', '-'], { input: message }).trim();
    commits.push({ sha: parent, subject: group.subject, files: entries.length });
  }
  return commits;
}

// --- Árbol de trabajo aparte ---

/** Copia del repositorio fuera de la carpeta sincronizada, con lo que git ignora y hace falta para compilar. */
function withWorktree(ref, copies, action) {
  const holder = mkdtempSync(path.join(tmpdir(), 'qp-topics-'));
  const tree = path.join(holder, 'wt'), modules = path.join(tree, 'node_modules');
  git(['worktree', 'add', '-q', '--detach', tree, ref]);
  try {
    const ignored = git(['ls-files', '-o', '-i', '--exclude-standard', '-z', '--', ...copies]).split('\0').filter(Boolean);
    for (const file of ignored) {
      mkdirSync(path.dirname(path.join(tree, file)), { recursive: true });
      copyFileSync(path.join(repo, file), path.join(tree, file));
    }
    if (existsSync(path.join(repo, 'node_modules'))) symlinkSync(path.join(repo, 'node_modules'), modules, 'junction');
    return action(tree);
  } finally {
    // Primero el enlace, y solo el enlace: borrar la copia siguiéndolo vaciaría node_modules.
    if (lstatSync(modules, { throwIfNoEntry: false })?.isSymbolicLink()) unlinkSync(modules);
    git(['worktree', 'remove', '--force', tree]);
    rmSync(holder, { recursive: true, force: true });
  }
}

function verify(commits, command, copies) {
  return withWorktree(commits[0].sha, copies, tree => {
    for (const commit of commits) {
      execFileSync('git', ['checkout', '-q', commit.sha], { cwd: tree });
      const run = spawnSync(command, { cwd: tree, shell: true, maxBuffer: 1 << 28, encoding: 'utf8' });
      console.log(`${run.status === 0 ? 'OK   ' : 'FALLA'} ${commit.sha.slice(0, 7)} ${commit.subject}`);
      if (run.status === 0) continue;
      const lines = `${run.stdout}\n${run.stderr}`.replaceAll(tree + path.sep, '').split('\n');
      // CS0006 solo arrastra el error de un proyecto anterior.
      const errors = [...new Set(lines.filter(x => /\berror\b/i.test(x) && !x.includes('CS0006')))];
      console.log((errors.length ? errors : lines.slice(-15)).slice(0, 12).join('\n'));
      return false;
    }
    return true;
  });
}

// --- Órdenes ---

export function main(argv, cwd = process.cwd()) {
  repo = cwd;
  repo = git(['rev-parse', '--show-toplevel']).trim();
  const end = argv.indexOf('--');
  const command = end < 0 ? [] : argv.slice(end + 1);
  const args = end < 0 ? [...argv] : argv.slice(0, end);
  const option = name => {
    const at = args.indexOf(name);
    return at < 0 ? undefined : args.splice(at, 2)[1];
  };
  const flag = name => args.includes(name) && !!args.splice(args.indexOf(name), 1);
  const base = option('--base'), verifyCommand = option('--verify-cmd') ?? (flag('--verify') ? VERIFY : undefined);
  const copy = option('--copy'), copies = copy ? [copy] : ['QuicPunch/runtimes'];
  const dryRun = flag('--dry-run');
  const [verb, ...rest] = args;

  if (verb === 'baseline') {
    if (!rest[0] || !command.length) fail('uso: baseline <ref> -- <orden...>');
    return withWorktree(rest[0], copies, tree => {
      const line = command.map(a => /\s/.test(a) ? `"${a}"` : a).join(' ');
      const run = spawnSync(line, { cwd: tree, shell: true, maxBuffer: 1 << 28, encoding: 'utf8' });
      console.log(`${run.stdout}\n${run.stderr}`.trim().split('\n').slice(-20).join('\n'));
      console.log(`[${rest[0]}] salida ${run.status}`);
      return run.status ?? 1;
    });
  }

  const scratch = mkdtempSync(path.join(tmpdir(), 'qp-topics-'));
  try {
    const head = git(['rev-parse', base ?? 'HEAD']).trim();
    if (verb === 'digest') {
      console.log(digest(changes(head, snapshot(scratch)), rest));
      return 0;
    }
    if (verb !== 'apply' || !rest[0] || base) fail('uso: digest [rutas...] | apply <plan> [--dry-run] [--verify] | baseline <ref> -- <orden...>');
    if (git(['diff', '--cached', '--name-only']).trim()) fail('hay cambios preparados en el índice; confírmalos o desmárcalos antes');
    const groups = parsePlan(readFileSync(path.resolve(cwd, rest[0]), 'utf8'));
    const planFile = path.relative(repo, path.resolve(cwd, rest[0])).replaceAll('\\', '/');
    const files = changes(head, snapshot(scratch)).filter(f => f.path !== planFile);
    const problems = assign(files, groups);
    if (problems.length) {
      console.log(problems.slice(0, 30).join('\n') + (problems.length > 30 ? `\n… y ${problems.length - 30} más` : ''));
      return 1;
    }
    const commits = build(head, files, groups, scratch);
    for (const c of commits) console.log(`${c.sha.slice(0, 7)} ${c.subject} (${c.files})`);
    if (verifyCommand && !verify(commits, verifyCommand, copies)) {
      console.log('La rama no se ha movido.');
      return 1;
    }
    if (dryRun) console.log('Simulacro: la rama no se ha movido.');
    else {
      git(['update-ref', '-m', 'commit-topics', 'HEAD', commits.at(-1).sha, head]);
      git(['reset', '-q']);
      console.log(`Rama movida: ${commits.length} commits sobre ${head.slice(0, 7)}.`);
    }
    return 0;
  } finally {
    rmSync(scratch, { recursive: true, force: true });
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try { process.exitCode = main(process.argv.slice(2)); }
  catch (error) {
    console.error(error.stderr?.toString().trim() || error.message);
    process.exitCode = 1;
  }
}

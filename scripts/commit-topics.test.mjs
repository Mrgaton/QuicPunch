// Pruebas de commit-topics.mjs en un repositorio desechable: node --test scripts/commit-topics.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, unlinkSync, writeFileSync, existsSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { main } from './commit-topics.mjs';

function repository(t) {
  const dir = mkdtempSync(path.join(tmpdir(), 'qp-topics-test-'));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const git = (...args) => execFileSync('git', args, { cwd: dir, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
  const write = (file, text) => { mkdirSync(path.dirname(path.join(dir, file)), { recursive: true }); writeFileSync(path.join(dir, file), text); };
  git('init', '-q', '-b', 'master');
  for (const [key, value] of [['user.name', 'Prueba'], ['user.email', 'prueba@example.invalid'], ['commit.gpgsign', 'false'], ['core.autocrlf', 'false']]) git('config', key, value);
  return { dir, git, write, show: (ref, file) => git('show', `${ref}:${file}`) };
}

const run = (dir, ...args) => {
  const output = [], log = console.log;
  console.log = text => output.push(text);
  try { return { code: main(args, dir), text: output.join('\n') }; }
  finally { console.log = log; }
};

function changed(t) {
  const r = repository(t);
  r.write('a.txt', 'uno\r\ndos\r\ntres\r\ncuatro\r\ncinco\r\n');
  r.write('viejo.txt', 'fuera\n');
  r.write('bin.dat', Buffer.from([0, 1, 2]));
  r.git('add', '-A'); r.git('commit', '-qm', 'base');
  r.write('a.txt', 'UNO año\r\ndos\r\ntres\r\ncuatro\r\nnuevo A\r\nnuevo B\r\ncinco');
  unlinkSync(path.join(r.dir, 'viejo.txt'));
  r.write('sub/c.cs', '// Sirve para probar.\nclass Cosa {}\n');
  r.write('bin.dat', Buffer.from([0, 9, 9]));
  return r;
}

test('reparte bloques y líneas sin perder finales de línea ni acentos', t => {
  const r = changed(t);
  r.write('../' + path.basename(r.dir) + '.plan', '');
  r.write('plan.txt', '== Primero\nCuerpo.\n--\na.txt #0\na.txt :5\nsub/**\n== Segundo\n--\n**\n== excluir\nbin.dat\n');
  const result = run(r.dir, 'apply', 'plan.txt');
  assert.equal(result.code, 0, result.text);
  assert.equal(r.show('HEAD~1', 'a.txt'), 'UNO año\r\ndos\r\ntres\r\ncuatro\r\nnuevo A\r\ncinco\r\n');
  assert.equal(r.show('HEAD', 'a.txt'), 'UNO año\r\ndos\r\ntres\r\ncuatro\r\nnuevo A\r\nnuevo B\r\ncinco');
  assert.throws(() => r.show('HEAD', 'viejo.txt'));
  assert.equal(r.git('log', '-2', '--format=%s').trim(), 'Segundo\nPrimero');
  // Solo quedan sin confirmar lo excluido y el propio plan.
  assert.equal(r.git('status', '--porcelain').trim().split('\n').map(x => x.trim()).sort().join('|'), '?? plan.txt|M bin.dat');
});

test('no mueve la rama si falta algo por asignar o si no compila', t => {
  const r = changed(t);
  const before = r.git('rev-parse', 'HEAD');
  r.write('plan.txt', '== Solo un bloque\n--\na.txt #0\n');
  const missing = run(r.dir, 'apply', 'plan.txt');
  assert.equal(missing.code, 1);
  assert.match(missing.text, /sin asignar: a\.txt #1/);
  r.write('plan.txt', '== Todo\n--\n**\n');
  const broken = run(r.dir, 'apply', 'plan.txt', '--verify-cmd', 'node -e "process.exit(1)"');
  assert.equal(broken.code, 1, broken.text);
  assert.equal(r.git('rev-parse', 'HEAD'), before);
  assert.equal(r.git('worktree', 'list').trim().split('\n').length, 1);
});

test('una copia fija un estado intermedio y baseline ejecuta sobre la versión anterior', t => {
  const r = changed(t);
  r.write('.gitignore', 'node_modules/\n');
  r.write('node_modules/dep/index.js', 'x');
  r.write('plan.txt', '== Intermedio\n--\na.txt <= medio.tmp\n== Resto\n--\n**\n== excluir\nmedio.tmp\n');
  r.write('medio.tmp', 'a medias\n');
  assert.equal(run(r.dir, 'apply', 'plan.txt').code, 0);
  assert.equal(r.show('HEAD~1', 'a.txt'), 'a medias\n');
  const baseline = run(r.dir, 'baseline', 'HEAD~2', '--', 'git', 'show', 'HEAD:viejo.txt');
  assert.equal(baseline.code, 0, baseline.text);
  assert.match(baseline.text, /fuera/);
  assert.ok(existsSync(path.join(r.dir, 'medio.tmp')));
  // La copia enlaza node_modules: al borrarla no puede vaciar el original.
  assert.ok(existsSync(path.join(r.dir, 'node_modules/dep/index.js')));
});

test('el resumen ocupa una línea por archivo y detalla los bloques a petición', t => {
  const r = changed(t);
  const summary = run(r.dir, 'digest').text;
  assert.match(summary, /^4 archivos/);
  assert.match(summary, /A c\.cs \+2 -0 #1 {2}Sirve para probar\./);
  assert.match(run(r.dir, 'digest', 'a.txt').text, /#1 :5-7 ~5 {2}nuevo A/);
});

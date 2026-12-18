import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { assemblyCSharpSources, checksUnits, firstErrorLine, judgeTap, parseArgs, parseChecksOutput, parseTapOutput, run, selectUnits } from '../run-tests.mjs';

const units = ['cs:economy', 'cs:research-upgrade', 'node:protocol', 'route:editor'].map(name => ({ name }));

test('selects by exact name or prefix and reports unknown tokens', () => {
  assert.deepEqual(selectUnits(units, undefined).selected.map(unit => unit.name), units.map(unit => unit.name));
  assert.deepEqual(selectUnits(units, ['cs:']).selected.map(unit => unit.name), ['cs:economy', 'cs:research-upgrade']);
  assert.deepEqual(selectUnits(units, ['cs:research', 'node:protocol']).selected.map(unit => unit.name), ['cs:research-upgrade', 'node:protocol']);
  assert.deepEqual(selectUnits(units, ['cs:economy', 'nope']).unknown, ['nope']);
});

// 인자 해석만 본다. 실제 폴더를 넘겨 지워지는지 확인하지 않는다.
test('refuses unknown options, missing values and result folders outside outputs/backend-tests', () => {
  assert.deepEqual(parseArgs(['--only', 'cs:economy, node:']).options.only, ['cs:economy', 'node:']);
  assert.equal(path.basename(parseArgs([]).options.out), 'latest');
  assert.equal(path.basename(parseArgs(['--out', 'outputs/backend-tests/try1']).options.out), 'try1');
  for (const argv of [['--onyl', 'cs:economy'], ['extra'], ['--only'], ['--only', ','], ['--out'], ['--out', '--only', 'node:run-tests'],
    ['--out', 'tools/backnd-mcp/test'], ['--out', 'outputs'], ['--out', 'outputs/backend-tests'], ['--out', 'outputs/backend-tests/../dreaming'],
    ['--out', path.resolve('/')]])
    assert.ok(parseArgs(argv).error, argv.join(' '));
});

test('a failed C# build or listing stays as one failing unit that takes every cs: token', async () => {
  const listed = checksUnits({ code: 0 }, { code: 0, output: 'economy\tcommit\nrefund\trevoke\n' }, name => name);
  assert.deepEqual(listed.map(unit => unit.name), ['cs:economy', 'cs:refund']);
  const cases = [
    ['cs:build', checksUnits({ code: 1, output: 'a.cs(1,1): error CS1002: ; expected' }, null)],
    ['cs:list', checksUnits({ code: 0 }, { code: 1, output: '' })],
    ['cs:list', checksUnits({ code: 0 }, { code: 0, output: '' })]
  ];
  for (const [name, broken] of cases) {
    assert.deepEqual(broken.map(unit => unit.name), [name]);
    assert.equal((await broken[0].run()).status, 'FAIL');
    const picked = selectUnits([...broken, { name: 'node:protocol' }], ['cs:economy', 'node:']);
    assert.deepEqual([picked.selected.length, picked.unknown.length], [2, 0]);
  }
});

test('reads check counts and the failed check from C# output', () => {
  const ok = 'PASS 38 research upgrade checks\n[OK] research-upgrade 0.1s\n';
  assert.deepEqual(parseChecksOutput(ok), { checks: 38, failure: undefined });
  assert.equal(parseChecksOutput('Spend batch checks passed: 29\n').checks, 29);
  const failed = '[FAIL] economy: InvalidOperationException: Only one concurrent overspend succeeds\n0 units passed, 1 failed: economy\n';
  assert.equal(parseChecksOutput(failed).failure, 'InvalidOperationException: Only one concurrent overspend succeeds');
});

test('reads pass/fail/skip counts and failing names from TAP output', () => {
  const tap = 'TAP version 13\n# Subtest: a\nok 1 - a\n# Subtest: b\n    not ok 1 - inner case\nnot ok 2 - b\n# tests 2\n# pass 1\n# fail 1\n# skipped 0\n';
  assert.deepEqual(parseTapOutput(tap), { pass: 1, fail: 1, skipped: 0, failures: ['inner case', 'b'] });
});

test('a run without any passed check is not a pass', () => {
  assert.equal(judgeTap(0, { pass: 2, fail: 0, skipped: 1 }), 'PASS');
  assert.equal(judgeTap(0, { pass: 0, fail: 0, skipped: 3 }), 'SKIP');
  assert.equal(judgeTap(0, { pass: 0, fail: 0, skipped: 0 }), 'FAIL');
  assert.equal(judgeTap(1, { pass: 2, fail: 0, skipped: 0 }), 'FAIL');
});

test('picks the runner message, then the first error-looking line, then the last line', () => {
  assert.equal(firstErrorLine('# pass 3\n# fail 0\nUnhandled exception. System.Exception: Chart name mismatch\n'),
    'Unhandled exception. System.Exception: Chart name mismatch');
  assert.equal(firstErrorLine('some error\n[runner] timeout after 1s\n'), '[runner] timeout after 1s');
  assert.equal(firstErrorLine('[runner] spawn dotnet ENOENT\n'), '[runner] spawn dotnet ENOENT');
  assert.equal(firstErrorLine('first\nlast words\n'), 'last words');
  assert.equal(firstErrorLine(''), '');
});

test('a timeout ends grandchildren that keep the output pipe open', async () => {
  const grandchild = 'setTimeout(() => {}, 60000)';
  const child = `require('child_process').spawn(process.execPath, ['-e', ${JSON.stringify(grandchild)}], { stdio: 'inherit' }); setTimeout(() => {}, 60000)`;
  const result = await run(process.execPath, ['-e', child], { timeoutMs: 1000 });
  assert.equal(result.code, 1);
  assert.match(result.output, /\[runner\] timeout after 1s/);
  assert.ok(result.seconds < 20, `took ${result.seconds}s`);
});

test('finds new client sources outside Editor, asmdef and first-pass folders', () => {
  const assets = mkdtempSync(path.join(tmpdir(), 'ggd-sources-'));
  try {
    for (const file of ['Game/New.cs', 'Game/Editor/Tool.cs', 'Lib/Lib.asmdef', 'Lib/Sub/Lib.cs', 'Plugins/Native.cs', 'Game/Plugins/Kept.cs', 'Samples~/Old.cs']) {
      mkdirSync(path.dirname(path.join(assets, file)), { recursive: true });
      writeFileSync(path.join(assets, file), '');
    }
    assert.deepEqual(assemblyCSharpSources(assets).sort(), ['Assets/Game/New.cs', 'Assets/Game/Plugins/Kept.cs']);
  } finally { rmSync(assets, { recursive: true, force: true }); }
});

import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { deployOutcome, sourceBuildId } from '../functions.mjs';

test('deployment is judged only by the build the remote function reports', () => {
  assert.equal(deployOutcome('abc', 'abc'), 'deployed');
  assert.equal(deployOutcome('abc', 'old'), 'not_deployed');
  assert.equal(deployOutcome('abc', ''), 'not_deployed'); // 식별값이 없는 이전 빌드
  assert.equal(deployOutcome('abc', null), 'unknown');
});

test('build ID changes with source, runtime settings and environment, and only then', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'ggd-build-id-'));
  try {
    fs.writeFileSync(path.join(dir, 'A.cs'), 'a');
    fs.writeFileSync(path.join(dir, 'purchase-runtime.DEV.local.json'), '{"couponClaimEnabled":false}');
    const first = sourceBuildId('DEV', dir);
    assert.match(first, /^[0-9a-f]{16}$/);
    fs.writeFileSync(path.join(dir, 'note.txt'), 'x');
    assert.equal(sourceBuildId('DEV', dir), first);
    assert.notEqual(sourceBuildId('LIVE', dir), first);
    fs.writeFileSync(path.join(dir, 'purchase-runtime.DEV.local.json'), '{"couponClaimEnabled":true}');
    const configured = sourceBuildId('DEV', dir);
    assert.notEqual(configured, first);
    fs.writeFileSync(path.join(dir, 'A.cs'), 'b');
    assert.notEqual(sourceBuildId('DEV', dir), configured);
  } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});

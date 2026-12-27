import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { deployOutcome, economySwitchDate, sourceBuildId } from '../functions.mjs';

test('deployment is judged only by the build the remote function reports', () => {
  assert.equal(deployOutcome('abc', 'abc'), 'deployed');
  assert.equal(deployOutcome('abc', 'old'), 'not_deployed');
  assert.equal(deployOutcome('abc', ''), 'not_deployed'); // 식별값이 없는 이전 빌드
  assert.equal(deployOutcome('abc', null), 'unknown');
});

test('build ID changes with source, runtime settings, refund key and environment, and only then', () => {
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
    const edited = sourceBuildId('DEV', dir);
    assert.notEqual(edited, configured);
    // 환불 목록용 서비스 계정 키만 바꿔도 다시 배포해야 반영된다. 다른 환경의 키는 영향이 없다.
    fs.writeFileSync(path.join(dir, 'google-play-refund.LIVE.local.json'), '{"k":1}');
    assert.equal(sourceBuildId('DEV', dir), edited);
    fs.writeFileSync(path.join(dir, 'google-play-refund.DEV.local.json'), '{"k":1}');
    assert.notEqual(sourceBuildId('DEV', dir), edited);
  } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});

test('economyV1Until accepts only ISO times with an offset; the server reads the same cases', () => {
  const cases = JSON.parse(fs.readFileSync(new URL('./switch-date-cases.json', import.meta.url), 'utf8'));
  for (const [value, expected] of cases) assert.equal(economySwitchDate(value)?.toISOString() ?? null, expected, JSON.stringify(value));
});

import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { generateKeyPairSync } from 'node:crypto';
import { deployOutcome, economySwitchDate, refundDeployCheck, refundSource, sourceBuildId } from '../functions.mjs';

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

test('refund source check: google needs a readable key, LIVE refuses the receipt account, backnd needs none', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'ggd-refund-source-'));
  const runtime = (env, extra) => fs.writeFileSync(path.join(dir, `purchase-runtime.${env}.local.json`), JSON.stringify({ environment: env, ...extra }));
  const key = (env, email) => fs.writeFileSync(path.join(dir, `google-play-refund.${env}.local.json`), JSON.stringify({ type: 'service_account', client_email: email,
    private_key: generateKeyPairSync('rsa', { modulusLength: 2048 }).privateKey.export({ type: 'pkcs8', format: 'pem' }) }));
  try {
    runtime('DEV', {});
    runtime('LIVE', {});
    assert.equal(refundSource('DEV', dir), 'google');
    // 키가 없으면 DEV는 경고, LIVE는 막는다.
    assert.deepEqual(refundDeployCheck('DEV', dir).errors, []);
    assert.match(refundDeployCheck('DEV', dir).notes.join(), /경고: google-play-refund\.DEV\.local\.json 없음/);
    assert.match(refundDeployCheck('LIVE', dir).errors.join(), /google-play-refund\.LIVE\.local\.json 없음/);
    fs.writeFileSync(path.join(dir, 'google-play-refund.LIVE.local.json'), JSON.stringify({ type: 'service_account', client_email: 'a@b', private_key: 'broken' }));
    assert.match(refundDeployCheck('LIVE', dir).errors.join(), /형식 오류/);
    // 영수증 검증 계정과 같은 키: LIVE는 막고 DEV는 경고. 전용 계정이면 통과.
    key('LIVE', 'shared@p.iam.gserviceaccount.com');
    key('DEV', 'shared@p.iam.gserviceaccount.com');
    assert.match(refundDeployCheck('LIVE', dir).errors.join(), /receiptServiceAccountEmail 없음/);
    assert.deepEqual(refundDeployCheck('DEV', dir).errors, []);
    runtime('LIVE', { receiptServiceAccountEmail: 'Shared@p.iam.gserviceaccount.com' });
    runtime('DEV', { receiptServiceAccountEmail: 'shared@p.iam.gserviceaccount.com' });
    assert.match(refundDeployCheck('LIVE', dir).errors.join(), /영수증 검증 계정과 같다/);
    assert.deepEqual(refundDeployCheck('DEV', dir).errors, []);
    assert.match(refundDeployCheck('DEV', dir).notes.join(), /경고: 환불 키가 영수증 검증 계정과 같다/);
    key('LIVE', 'refund-reader@p.iam.gserviceaccount.com');
    const dedicated = refundDeployCheck('LIVE', dir);
    assert.deepEqual(dedicated.errors, []);
    assert.match(dedicated.notes.join(), /키 계정 refund-reader@p\.iam\.gserviceaccount\.com/);
    // 뒤끝 소스는 키가 필요 없다. 모르는 값은 막는다.
    runtime('LIVE', { refundSource: 'backnd' });
    fs.rmSync(path.join(dir, 'google-play-refund.LIVE.local.json'));
    assert.equal(refundSource('LIVE', dir), 'backnd');
    assert.deepEqual(refundDeployCheck('LIVE', dir).errors, []);
    // 뒤끝 소스면 DLL에 없는 Google 키를 바꿔도 다시 배포할 필요가 없다.
    const backndBuild = sourceBuildId('LIVE', dir);
    key('LIVE', 'other@p.iam.gserviceaccount.com');
    assert.equal(sourceBuildId('LIVE', dir), backndBuild);
    for (const bad of ['Google', '', null, 1]) {
      runtime('DEV', { refundSource: bad });
      assert.match(refundDeployCheck('DEV', dir).errors.join(), /refundSource 값 오류/, JSON.stringify(bad));
    }
  } finally { fs.rmSync(dir, { recursive: true, force: true }); }
});

test('the Google key is embedded only when the Google source is selected', () => {
  const csproj = fs.readFileSync(new URL('../GgdGooglePurchase/BackendFunction.csproj', import.meta.url), 'utf8');
  assert.match(csproj, /LogicalName="GooglePlayRefund\.json"\s+Condition="Exists\('google-play-refund\.\$\(GGD_PURCHASE_ENVIRONMENT\)\.local\.json'\) And '\$\(GGD_REFUND_SOURCE\)' != 'backnd'"/);
  const functions = fs.readFileSync(new URL('../functions.mjs', import.meta.url), 'utf8');
  assert.match(functions, /GGD_REFUND_SOURCE: environment \? String\(refundSource\(environment\)\) : ''/);
  assert.match(functions, /const refund = refundDeployCheck\(environment\);\s+if \(refund\.errors\.length\) throw new Error\('REFUND_SOURCE_INVALID: '/);
});

import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { isBlocked, judge, probes, summaryMarkdown } from '../qa-remote.mjs';

const source = path.join(path.dirname(fileURLToPath(import.meta.url)), '../GgdGooglePurchase');
const read = name => fs.readFileSync(path.join(source, name), 'utf8');
const serverText = fs.readdirSync(source).filter(name => name.endsWith('.cs')).map(read).join('\n');
const byId = Object.fromEntries(probes('0123456789abcdef0123456789abcdef', 'fedcba9876543210fedcba9876543210').map(probe => [probe.id, probe]));

test('probes stay on paths that never write the database', () => {
  // 2026-12-25 사용자 결정: DEV 원격 검사는 거절·상태 확인만. 아래 경로는 모두 쓰기 전에 끝난다.
  const allowed = {
    status: payload => Object.keys(payload).length === 2,
    qa_status: payload => Object.keys(payload).length === 2,
    qa_grant_all: () => true,
    spend_batch: payload => payload.economyVersion === undefined, // 경제 버전 검사가 환불 확인보다 먼저 거절한다
    entry_reserve: payload => payload.runId === undefined,
    round_reward_claim: payload => payload.rewardKey === undefined,
    battle_settle: payload => /^(v2\.\d{4}-\d{2}-\d{2}\.)?[0-9a-f]{32}$/.test(payload.runId),
    battle_ad_bonus: payload => /^(v2\.\d{4}-\d{2}-\d{2}\.)?[0-9a-f]{32}$/.test(payload.runId),
  };
  for (const probe of Object.values(byId))
    assert.ok(allowed[probe.send.operation]?.(probe.send), `${probe.id}: ${JSON.stringify(probe.send)}`);
  assert.notEqual(byId['settle-foreign-run'].send.runId, byId['ad-bonus-foreign-run'].send.runId, 'settle and ad bonus use separate runIds');
  const settleRunId = () => probes().find(probe => probe.id === 'settle-foreign-run').send.runId;
  assert.notEqual(settleRunId(), settleRunId(), 'every run uses a new runId so no earlier entry can match');
  // 하루 1회 환불 확인(원장 쓰기)을 여는 행동 목록이 바뀌면 위 허용 목록을 다시 검토한다.
  assert.match(read('IapRefund.cs'), /GuardsSpend\(string operation\) => operation is SpendBatch\.Action or ResearchUpgrade\.Action or CharacterUpgrade\.Action\s+or "buy_exchange" or "buy_daily" or BattleRun\.Refill;/);
  assert.match(read('Function.cs'), /RequestId\.AcceptsClient\(\(int\?\)request\["economyVersion"\], requestTime, v1Until\)\) return Status\("client_update_required"\);\s+\/\/[^\n]*\n\s+if \(IapRefund\.GuardsSpend/);
});

test('expected statuses and operations exist in the function source', () => {
  for (const probe of Object.values(byId)) {
    assert.ok(serverText.includes(`"${probe.expect}"`), `${probe.id}: ${probe.expect}`);
    if (probe.send.operation !== 'qa_grant_all') assert.ok(serverText.includes(`"${probe.send.operation}"`), probe.send.operation);
  }
  assert.ok(!serverText.includes('"qa_grant_all"'), 'the unknown operation must stay unknown');
});

test('the function never takes the account from the request body', () => {
  // 계정은 호출자 인증(GetUserInfoV2)에서만 정한다(Function.RunAsync). 요청 값으로 남의 계정을 고를 수 없어야 한다.
  // 요청 본문(request)과 묶음 항목(item)에서 계정 키를 읽지 않는다(대소문자 무시). 인덱서·Value<T>·SelectToken·GetValue·TryGetValue와
  // 키를 문자열 인자로 넘기는 도우미(MailRewards.Text(request, "…"), IsText(item, "…")) 형태를 본다. row(GetUserInfoV2 응답) 읽기는 대상이 아니다.
  const key = '"(owner|inDate|userInDate|gamerId|ownerInDate)"';
  const reads = [new RegExp(`\\b(request|item)\\??\\s*(\\[|\\.(Value<[\\w?]+>|SelectToken|GetValue|TryGetValue)\\()\\s*${key}`, 'i'),
    new RegExp(`\\b(request|item)\\s*,\\s*${key}`, 'i')];
  for (const form of ['request["owner"]', 'request.Value<string>("Owner")', 'item?["gamerId"]', 'request.SelectToken("inDate")',
    'request.GetValue("owner")', 'request.TryGetValue("ownerInDate", out var v)', 'MailRewards.Text(request, "owner")', 'IsText(item, "gamerId")'])
    assert.ok(reads.some(pattern => pattern.test(form)), `pattern catches ${form}`);
  for (const pattern of reads) assert.doesNotMatch(serverText, pattern);
  assert.match(read('Function.cs'), /string owner = ReadAuthenticatedOwner\(user\.GetReturnValuetoJSON\(\)\);/);
});

test('judge: status match and deploy build comparison', () => {
  assert.equal(judge(byId['entry-without-run'], { status: 'invalid_request' }).result, 'PASS');
  assert.equal(judge(byId['entry-without-run'], { status: 'ok' }).result, 'FAIL');
  assert.equal(judge(byId['settle-foreign-run'], {}).result, 'FAIL');
  assert.equal(judge(byId.deploy, { status: 'ready', build: 'abc' }, 'abc').result, 'PASS');
  assert.equal(judge(byId.deploy, { status: 'ready', build: 'abc' }, 'def').result, 'WARN');
  assert.equal(judge(byId.deploy, { status: 'ready' }, 'def').result, 'WARN');
  assert.equal(judge(byId.deploy, { status: 'not_configured' }, 'def').result, 'FAIL');
});

test('login and CLI problems block the run instead of failing a check', () => {
  assert.ok(isBlocked(new Error('AUTH_SESSION_EXPIRED: Configure ...')));
  assert.ok(isBlocked(new Error('BACKEND_CLI_MISSING: Install ...')));
  assert.ok(!isBlocked(new Error('BACKEND_CLI_FAILED: UNKNOWN')));
  const markdown = summaryMarkdown([{ result: 'PASS', title: 't', tc: 'G1', detail: 'd', ms: 10 }, { result: 'FAIL', title: 'u', tc: 'G', detail: 'e', ms: 30 },
    { result: 'FAIL', title: 'v', tc: 'G', detail: 'f' }, { result: 'PASS', title: 'w', tc: 'G', detail: 'g', ms: 20 }], 'now');
  assert.match(markdown, /중앙값 20ms, 최대 30ms, 3회/);
});

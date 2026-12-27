#!/usr/bin/env node
// DEV 원격 QA 검사: 배포된 DEV 펑션을 테스트 계정(backend config --profile ggd-dev)으로 불러 거절·상태 응답만 확인한다.
// 2026-12-25 사용자 결정: 잔액을 바꾸지 않는다. 모든 요청은 DB를 읽기만 하고 쓰지 않는 경로에서 끝난다(환불 확인을 여는 소비 행동은 보내지 않는다).
//   node tools/backnd-mcp/qa-remote.mjs [--out <폴더>]   기본 outputs/qa/latest
// 종료 코드: 0 통과(WARN 포함), 1 실패 있음, 2 실행 불가(CLI 없음·테스트 계정 로그인 만료).
import { randomUUID } from 'node:crypto';
import { mkdirSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { invokeFunction, sourceBuildId } from './functions.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
// 경제 버전 2와 v2 출격 ID(발급 영업일 + GUID): 전환일 C 뒤에도 거절·상태 경로가 같다(원장 보존 2단계).
const economy = operation => ({ operation, economyVersion: 2 });
const kstDay = () => new Date(Date.now() + 4 * 3600_000).toISOString().slice(0, 10);
const newRunId = () => `v2.${kstDay()}.${randomUUID().replaceAll('-', '')}`;

/** 보낼 검사 목록. tc는 수동 TC 문서(docs/qa/manual-tc.md)의 항목 번호. 판 행동은 기록이 없는 새 runId를 판마다 따로 쓴다. */
export function probes(settleRun = newRunId(), adRun = newRunId()) {
  return [
    { id: 'deploy', tc: 'G', title: '펑션 응답·빌드 식별값', send: { operation: 'status', receiptVersion: 2 }, expect: 'ready' },
    { id: 'qa-ready', tc: 'G', title: 'DEV QA 경로 열림', send: { operation: 'qa_status', receiptVersion: 2 }, expect: 'qa_ready' },
    { id: 'old-client', tc: 'G1', title: '경제 버전 없는 구형 요청 거절', send: { operation: 'spend_batch' }, expect: 'client_update_required' },
    { id: 'unknown-operation', tc: 'G1', title: '모르는 행동 거절', send: { operation: 'qa_grant_all', receiptVersion: 2 }, expect: 'invalid_request' },
    { id: 'entry-without-run', tc: 'G1', title: '출격 ID 없는 출격 예약 거절', send: economy('entry_reserve'), expect: 'invalid_request' },
    { id: 'round-claim-without-key', tc: 'G1', title: '보상 키 없는 라운드 보상 수령 거절', send: economy('round_reward_claim'), expect: 'invalid_request' },
    { id: 'settle-foreign-run', tc: 'G1·B5', title: '내 출격 기록이 없는 정산 거절',
      send: { ...economy('battle_settle'), runId: settleRun, mode: 'NORMAL', progress: '1', round: 1 }, expect: 'run_not_found' },
    { id: 'ad-bonus-foreign-run', tc: 'G1·B3', title: '정산 안 된 판의 광고 보너스 거절',
      send: { ...economy('battle_ad_bonus'), runId: adRun }, expect: 'run_not_settled' },
  ];
}

/** 응답 판정. */
export function judge(probe, reply, localBuild = '') {
  const status = reply?.status;
  if (status !== probe.expect) return { result: 'FAIL', detail: `기대 ${probe.expect}, 실제 ${status ?? '응답 없음'}` };
  if (probe.id !== 'deploy') return { result: 'PASS', detail: status };
  const build = reply.build ?? '';
  if (!build) return { result: 'WARN', detail: '빌드 식별값이 없는 이전 펑션' };
  return build === localBuild
    ? { result: 'PASS', detail: `빌드 ${build} (로컬 소스와 같음)` }
    : { result: 'WARN', detail: `빌드 ${build}, 로컬 소스 ${localBuild}: 배포 후 소스가 바뀌었거나 미배포 변경이 있음` };
}

/** 실행 불가로 볼 오류(검사 실패가 아님). */
export const isBlocked = error => /^(BACKEND_CLI_MISSING|AUTH_REQUIRED|AUTH_SESSION_EXPIRED)/.test(error.message);

export function summaryMarkdown(rows, startedAt) {
  const lines = [`# DEV 원격 QA (${startedAt})`, '', '| 결과 | 검사 | TC | 내용 | 응답 ms |', '|---|---|---|---|---|'];
  for (const row of rows) lines.push(`| ${row.result} | ${row.title} | ${row.tc} | ${row.detail} | ${row.ms ?? ''} |`);
  const ms = rows.map(row => row.ms).filter(Number.isFinite).sort((a, b) => a - b);
  if (ms.length) lines.push('', `응답 시간(CLI 실행 포함) 중앙값 ${ms[Math.floor(ms.length / 2)]}ms, 최대 ${ms.at(-1)}ms, ${ms.length}회 호출.`);
  return lines.join('\n') + '\n';
}

async function main(argv) {
  const outIndex = argv.indexOf('--out');
  const out = path.resolve(root, outIndex >= 0 ? argv[outIndex + 1] ?? '' : 'outputs/qa/latest');
  const relative = path.relative(path.join(root, 'outputs'), out);
  if (!relative || relative.startsWith('..') || path.isAbsolute(relative)) {
    console.error('--out must be a folder under outputs/.');
    return 2;
  }
  mkdirSync(out, { recursive: true });
  const startedAt = new Date().toISOString();
  const localBuild = sourceBuildId('DEV');
  const rows = [];
  for (const probe of probes()) {
    const begin = performance.now();
    try {
      const reply = await invokeFunction('DEV', probe.send);
      rows.push({ id: probe.id, tc: probe.tc, title: probe.title, ms: Math.round(performance.now() - begin), ...judge(probe, reply, localBuild) });
    } catch (error) {
      if (isBlocked(error)) {
        // 이전 회차 결과가 남아 옛 빌드 값을 쓰지 않게 이번 결과를 BLOCKED로 남긴다.
        rmSync(path.join(out, 'dev-remote.json'), { force: true });
        writeFileSync(path.join(out, 'dev-remote.md'), `# DEV 원격 QA (${startedAt}): BLOCKED\n\n${error.message}\n`);
        console.error(`BLOCKED: ${error.message}`);
        console.error('테스트 계정 로그인: 로컬 터미널에서 backend config --profile ggd-dev');
        return 2;
      }
      rows.push({ id: probe.id, tc: probe.tc, title: probe.title, result: 'FAIL', detail: error.message });
    }
  }
  const markdown = summaryMarkdown(rows, startedAt);
  writeFileSync(path.join(out, 'dev-remote.md'), markdown);
  writeFileSync(path.join(out, 'dev-remote.json'), JSON.stringify({ startedAt, localBuild, rows }, null, 2) + '\n');
  process.stdout.write(markdown);
  return rows.some(row => row.result === 'FAIL') ? 1 : 0;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url))
  process.exitCode = await main(process.argv.slice(2));

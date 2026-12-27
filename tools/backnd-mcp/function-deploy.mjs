// 결제·경제 펑션 배포 도구. 터미널에서 직접 실행한다(OTP 입력 필요).
//   node tools/backnd-mcp/function-deploy.mjs --env DEV
//   node tools/backnd-mcp/function-deploy.mjs --env LIVE --confirm-live
//   --skip-checks  로컬 검사(run-tests.mjs의 펑션·도구 단위) 생략
// 순서: 로컬 검사 → 런타임 설정 확인 → DB 스키마 대조(콘솔 만료 시 로그인, DEV는 빠진 열 자동 추가) → 빌드 → 배포 계획 → OTP 입력 → 배포 → 원격 반영 확인.
// 업로드 명령이 실패로 끝나도 실제로는 반영된 적이 있어, 성공 여부는 원격 status 응답의 빌드 식별값으로만 판정한다.
// OTP는 화면·파일·로그에 남기지 않고 배포 프로세스의 환경 변수로만 넘긴다.
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { createInterface } from 'node:readline/promises';
import { fileURLToPath } from 'node:url';
import { backendCommand, deployOutcome, economySwitchDate, functionBuild, functionDeployment, functionTarget, remoteBuildId, sourceBuildId } from './functions.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '../..');
const args = process.argv.slice(2);
const flag = name => args.includes(name);
const env = args[args.indexOf('--env') + 1];

function fail(message) {
  console.error('\n[중단] ' + message);
  process.exit(1);
}

function run(title, command, commandArgs, cwd = root) {
  process.stdout.write(`- ${title} ... `);
  const result = spawnSync(command, commandArgs, { cwd, encoding: 'utf8', shell: process.platform === 'win32' });
  if (result.status !== 0) {
    console.log('실패');
    console.log((result.stdout ?? '') + (result.stderr ?? ''));
    fail(title + ' 실패');
  }
  console.log('통과');
  return result.stdout ?? '';
}

// 펑션이 읽는 수동 설정 키. 빠지면 해당 서버 경로가 조용히 꺼진다(12-06 출석 미표시 원인).
function checkRuntime() {
  const file = path.join(here, 'GgdGooglePurchase', `purchase-runtime.${env}.local.json`);
  if (!fs.existsSync(file)) fail(`런타임 설정 없음: ${file} (MCP configure_google_purchase_function으로 생성)`);
  const runtime = JSON.parse(fs.readFileSync(file, 'utf8').replace(/^﻿/, ''));
  for (const key of ['environment', 'databaseId', 'googlePlayPublicKey'])
    if (!runtime[key]) fail(`런타임 설정에 ${key} 없음`);
  if (runtime.environment !== env) fail('런타임 설정 environment 불일치');
  const rewards = runtime.attendanceRewards;
  if (!Array.isArray(rewards) || rewards.length !== 7) {
    if (!flag('--allow-no-attendance')) fail('attendanceRewards(7개) 없음: 출석 보상이 표시되지 않는다. 의도했다면 --allow-no-attendance');
    console.log('- 경고: attendanceRewards 없음, 출석 비활성으로 배포');
  } else console.log('- 출석 보상 7일 확인');
  if (runtime.battleMaxBossProgress === undefined) console.log('- 경고: battleMaxBossProgress 없음');
  if (runtime.economyV1Until !== undefined) {
    const until = economySwitchDate(runtime.economyV1Until);
    if (!until) fail('economyV1Until 형식 오류: 오프셋을 적은 ISO 시각만 받는다(예: 2027-03-01T05:00:00+09:00). 그대로 배포하면 펑션 전체가 not_configured');
    console.log(`- 구형 앱 차단일 C ${until.toISOString()}, v1 요청 기한 ${new Date(until.getTime() + 30 * 86400_000).toISOString()}`);
  }
  if (runtime.battleMaxRound === undefined) console.log('- 경고: battleMaxRound 없음: 서버 최고 라운드 기록·라운드 보상 수령이 닫힌다');
  if (!fs.existsSync(path.join(here, 'GgdGooglePurchase', `google-play-refund.${env}.local.json`)))
    console.log(`- 경고: google-play-refund.${env}.local.json 없음: Google 환불 회수가 꺼진다(서비스 계정 JSON, 재무 데이터 보기 권한)`);
}

function dbTable(command) {
  const result = spawnSync(process.execPath, [path.join(here, 'db-table.mjs'), command, '--env', env], { cwd: root, encoding: 'utf8' });
  const text = (result.stdout ?? '').trim();
  try { return { report: JSON.parse(text.slice(text.indexOf('{'))), text }; } catch { return { report: null, text: text + (result.stderr ?? '') }; }
}

function checkSchema() {
  process.stdout.write(`- ${env} DB 스키마 대조(DB-SCHEMA.md) ... `);
  let { report, text } = dbTable('status');
  // 콘솔 세션이 만료됐으면 로그인 창을 띄우고 다시 대조한다.
  if (report?.code === 'LOGIN_REQUIRED') {
    console.log('콘솔 로그인 필요: 브라우저 창에서 로그인하세요');
    spawnSync(process.execPath, [path.join(here, 'chart-upload.mjs'), 'login'], { cwd: root, stdio: 'inherit' });
    process.stdout.write(`- ${env} DB 스키마 대조(재시도) ... `);
    ({ report, text } = dbTable('status'));
  }
  if (!report?.ok) { console.log('확인 실패'); console.log(text); fail('콘솔 로그인 확인: node tools/backnd-mcp/chart-upload.mjs login'); }
  // DEV는 md에만 있는 열을 바로 추가한다. LIVE는 사람이 직접 추가한다.
  if (!report.matches && env === 'DEV') {
    console.log('불일치 → 빠진 열 추가');
    const added = dbTable('add-columns');
    if (!added.report?.ok) {
      for (const t of added.report?.tables ?? []) if (t.issues?.length || !t.exists) console.log(`  ${t.table}: ${t.exists ? t.issues.join(', ') : '테이블 없음'}`);
      if (!added.report?.tables) console.log(added.text);
      fail('열 추가로 해결되지 않는 차이가 남았다. 위 목록을 콘솔에서 직접 맞춘다');
    }
    process.stdout.write(`- ${env} DB 스키마 대조(열 추가 후) ... `);
    ({ report, text } = dbTable('status'));
    if (!report?.ok) { console.log('확인 실패'); console.log(text); fail('스키마 재확인 실패'); }
  }
  if (!report.matches) {
    console.log('불일치');
    for (const t of report.tables) if (t.issues?.length || !t.exists) console.log(`  ${t.table}: ${t.exists ? t.issues.join(', ') : '테이블 없음'}`);
    fail(`열이 빠진 채 배포하면 모든 커밋이 실패한다. 먼저: node tools/backnd-mcp/db-table.mjs add-columns --env ${env}${env === 'LIVE' ? ' --confirm-live' : ''}`);
  }
  console.log('일치');
}

// 입력을 화면에 표시하지 않는다.
function readHidden(prompt) {
  return new Promise((resolve, reject) => {
    if (!process.stdin.isTTY) return reject(new Error('터미널에서 직접 실행해야 OTP를 입력할 수 있다'));
    process.stdout.write(prompt);
    process.stdin.setRawMode(true);
    process.stdin.resume();
    process.stdin.setEncoding('utf8');
    let value = '';
    const done = result => {
      process.stdin.setRawMode(false);
      process.stdin.pause();
      process.stdin.removeListener('data', onData);
      process.stdout.write('\n');
      result instanceof Error ? reject(result) : resolve(result);
    };
    const onData = chunk => {
      for (const ch of chunk) {
        // 검사 중에 눌린 Enter가 입력 버퍼에 남아 있으면 빈 값으로 끝나므로, 숫자 없이 들어온 줄바꿈은 무시한다.
        if (ch === '\r' || ch === '\n') { if (value) return done(value); continue; }
        if (ch === '\u0003') return done(new Error('취소'));
        if (ch === '\b' || ch === '\u007f') value = value.slice(0, -1);
        else if (/\d/.test(ch)) value += ch;
      }
    };
    process.stdin.on('data', onData);
  });
}

if (env !== 'DEV' && env !== 'LIVE') fail('사용법: node tools/backnd-mcp/function-deploy.mjs --env DEV|LIVE [--confirm-live] [--skip-checks]');
if (env === 'LIVE' && !flag('--confirm-live')) fail('LIVE 배포는 --confirm-live가 필요하다');
const { name, profile } = functionTarget(env);
console.log(`\n${env} 펑션 배포: ${name} (프로필 ${profile})\n`);

if (!flag('--skip-checks')) {
  // 단위별 결과는 outputs/backend-tests/latest/summary.md
  run('백엔드 단위 테스트(펑션 cs:·도구 node:)', 'node', ['tools/backnd-mcp/run-tests.mjs', '--only', 'cs:,node:']);
}
checkRuntime();
checkSchema();

process.stdout.write('- 빌드 ... ');
try { await functionBuild(env); } catch (error) { console.log('실패'); fail(error.message); }
console.log('완료');

const checkPlan = () => functionDeployment(env, false).catch(error => fail('배포 계획 확인 실패: ' + error.message));
const needsLogin = session => session !== 'valid';
let plan = await checkPlan();
console.log(`- 배포 계획 확인: ${plan.function}`);
async function retryLogin() {
  const input = createInterface({ input: process.stdin, output: process.stdout });
  try { await input.question('로그인 실패 또는 시간 초과. Enter를 누르면 다시 시도합니다.'); }
  finally { input.close(); }
}
while (needsLogin(plan.consoleSession)) {
  console.log('- 뒤끝 콘솔 로그인 필요: 브라우저에서 로그인하세요(끝나면 자동으로 이어집니다)');
  const login = spawnSync(backendCommand(), ['login', '--profile', profile], { cwd: root, stdio: 'inherit', timeout: 600_000 });
  if (login.status !== 0) { await retryLogin(); continue; }
  plan = await checkPlan();
  if (needsLogin(plan.consoleSession)) await retryLogin();
}

const otp = await readHidden('\n뒤끝 콘솔 OTP 6자리 (입력은 표시되지 않음): ').catch(error => fail(error.message));
if (!/^\d{6}$/.test(otp)) fail('OTP는 숫자 6자리');
const expectedBuild = sourceBuildId(env);
let uploadError = null;
process.stdout.write('- 업로드 ... ');
process.env.BACKEND_CONSOLE_OTP = otp;
try {
  await functionDeployment(env, true);
  console.log('완료');
} catch (error) {
  console.log('명령 실패: ' + error.message);
  uploadError = error.message;
} finally {
  delete process.env.BACKEND_CONSOLE_OTP;
}
process.stdout.write(`- 원격 반영 확인(빌드 ${expectedBuild}) ... `);
let outcome;
for (let attempt = 0; attempt < 4; attempt++) {
  if (attempt > 0) await new Promise(resolve => setTimeout(resolve, 5000)); // 업로드 직후에는 이전 빌드가 잠시 답한다.
  outcome = deployOutcome(expectedBuild, await remoteBuildId(env));
  if (outcome === 'deployed') break;
}
if (outcome === 'deployed') {
  console.log('반영됨');
  console.log(`\n${env} 배포 완료: ${name}${uploadError ? ' (업로드 명령은 실패로 끝났지만 새 빌드가 응답한다)' : ''}`);
} else if (outcome === 'unknown') {
  console.log('응답 없음');
  fail('반영 여부 미확인. 바로 다시 올리지 말고 FUNCTION-DEPLOY.md 4절의 status 호출로 build를 먼저 비교한다');
} else {
  console.log('이전 빌드가 응답함');
  const hint = /OTP|TWO_STEP|403/i.test(uploadError ?? '') ? ' (코드 만료·재사용이면 새 코드로 다시 실행)' : '';
  fail((uploadError ?? '업로드는 끝났지만 이전 빌드가 응답한다. 잠시 뒤 status를 다시 확인한다') + hint);
}

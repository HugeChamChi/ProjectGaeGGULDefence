import fs from 'node:fs';
import path from 'node:path';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import { z } from 'zod';
import { projectRoot, tableKeys, readJson, localFile, validateProject, checkedTables, exportCharts, verifyBundle, compareRows, parseCsv, records } from './balance.mjs';
import { readLive, unity } from './unity.mjs';
import { readChartXlsx } from './xlsx.mjs';
import { verifyLiveBundle } from './live-bundle.mjs';
import { chartTarget, deploymentPlan } from './deployment.mjs';
import { readResearch, validateResearch, exportResearch } from './research.mjs';
import { functionSetup, configureFunction, functionList, functionBuild, functionDeployment } from './functions.mjs';

const server = new McpServer({ name: 'ggd-backnd', version: '0.1.0' });
const file = z.string().min(1).describe('Unity 프로젝트 기준 상대 파일 경로.');
const table = z.enum(Object.keys(tableKeys));
const environment = z.enum(['DEV', 'LIVE']).default('DEV');
function register(name, description, inputSchema, handler, readOnly = true, openWorld = false, destructive = false) {
  server.registerTool(name, { description, inputSchema, annotations: {
    readOnlyHint: readOnly, destructiveHint: destructive, idempotentHint: readOnly, openWorldHint: openWorld,
  } }, async args => {
    try {
      const result = await handler(args);
      return { content: [{ type: 'text', text: JSON.stringify(result, null, 2) }] };
    } catch (error) {
      return { isError: true, content: [{ type: 'text', text: error.message }] };
    }
  });
}

register('backnd_status', '로컬 MCP 기능 및 Unity Pipeline 연결 상태. 인증정보는 반환하지 않습니다.', {}, async () => {
  let editor;
  try { editor = { available: true, details: await unity(['command', 'editor_status', '--project-path', projectRoot]) }; }
  catch (error) { editor = { available: false, reason: error.message }; }
  return { projectRoot, editor, defaultTarget: chartTarget(), capabilities: { unitBalanceValidation: true, unitChartExport: true, localComparison: true,
    sdkChartRead: 'Unity Pipeline 연결 + 뒤끝 로그인 필요', remoteChartWrite: 'upload_chart (뒤끝 콘솔 로그인 필요)', createTable: 'create_db_tables (DB-SCHEMA.md 기준, 뒤끝 콘솔 로그인 필요)', accountRows: 'db_account_rows / delete_db_account_rows (뒤끝 콘솔 로그인 필요)', gameplayIntegration: false } };
});

register('validate_unit_balance', '기획 작업실 outgame-project.json의 유닛/강화/보너스 키·수치·참조를 검사합니다. 입력을 수정하지 않습니다.', { projectFile: file }, ({ projectFile }) => {
  const result = validateProject(readJson(projectFile));
  return { valid: result.valid, issues: result.issues, charts: result.tables && Object.fromEntries(Object.entries(result.tables).map(([name, rows]) => [name, { rows: rows.length - 1, columns: rows[0] }])) };
});

register('export_unit_charts', '검증한 프로젝트를 차트별 단일 시트 XLSX 4개와 manifest로 생성합니다. format=csv도 선택할 수 있습니다. outputs/backnd-mcp/<releaseKey>에 저장하며 기존 폴더를 덮어쓰지 않습니다.', {
  projectFile: file, releaseKey: z.string().regex(/^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/), format: z.enum(['xlsx','csv']).default('xlsx'),
}, ({ projectFile, releaseKey, format }) => exportCharts(projectFile, releaseKey, projectRoot, format), false);

register('verify_chart_bundle', '생성한 XLSX/CSV 차트의 해시·행·열·중복 키 및 XLSX 단일 시트/수식 없음을 재검증합니다. 서버 적용 확인과는 다릅니다.', { directory: file }, ({ directory }) => verifyBundle(directory));

register('compare_unit_chart', '로컬 프로젝트와 단일 시트 XLSX, 콘솔 CSV 또는 SDK rows JSON을 키 기준으로 비교합니다. 추가/삭제/변경 내역을 반환합니다.', {
  projectFile: file, table, currentFile: file,
}, ({ projectFile, table, currentFile }) => {
  const { tables } = checkedTables(projectFile);
  const current = /\.xlsx$/i.test(currentFile) ? records(readChartXlsx(fs.readFileSync(localFile(currentFile))))
    : /\.csv$/i.test(currentFile) ? records(parseCsv(fs.readFileSync(localFile(currentFile), 'utf8'))) : readJson(currentFile);
  const rows = Array.isArray(current) ? current : current.rows;
  if (!Array.isArray(rows)) throw Error('비교 JSON은 행 배열 또는 {rows:[...]}여야 합니다.');
  return compareRows(table, tables[table], rows);
});

register('list_live_charts', '실행 중인 Unity의 기존 뒤끝 로그인 세션으로 적용된 차트 목록을 읽습니다. 자동 로그인 및 서버 쓰기는 하지 않습니다.', {}, () => readLive('list'), true, true);

register('read_live_chart', '차트 이름으로 현재 적용된 뒤끝 차트를 SDK에서 읽습니다. Unity Pipeline 연결과 기존 뒤끝 로그인이 필요합니다.', {
  chartName: z.string().min(1).max(200), offset: z.number().int().min(0).default(0), limit: z.number().int().min(1).max(200).default(50),
}, async ({ chartName, offset, limit }) => {
  const current = await readLive('read', chartName);
  return { chartName: current.chartName, selectedChartFileId: current.selectedChartFileId, totalRows: current.rows.length, offset, rows: current.rows.slice(offset, offset + limit) };
}, true, true);

register('compare_live_unit_chart', '전체 실서버 차트를 읽어 로컬 유닛 차트와 비교합니다. 차트명은 실제 콘솔 이름을 명시합니다. 서버 데이터는 변경하지 않습니다.', {
  projectFile: file, table, chartName: z.string().min(1).max(200),
}, async ({ projectFile, table, chartName }) => {
  const { tables } = checkedTables(projectFile);
  const current = await readLive('read', chartName);
  return { chartName, selectedChartFileId: current.selectedChartFileId, ...compareRows(table, tables[table], current.rows) };
}, true, true);

register('plan_unit_chart_deployment', '검증한 기존 파일에 DEV(기본)/LIVE 대상 차트명과 해시를 대응시킵니다. 고유 보너스는 제외합니다. 파일 재생성이나 서버 쓰기는 수행하지 않습니다.', {
  directory: file, environment,
}, ({ directory, environment }) => deploymentPlan(directory, environment));

register('verify_live_chart_bundle', 'DEV(기본) 또는 명시한 LIVE의 유닛 차트 3개를 원본과 비교합니다. 후순위 LevelBonuses는 제외하며 누락·조회 실패는 검증 실패입니다.', {
  directory: file, environment,
}, ({ directory, environment }) => verifyLiveBundle(directory, environment), true, true);

register('validate_research_balance', '강화 트리 프로젝트 JSON 또는 ResearchBalance XLSX/JSON을 검사합니다. 아이콘 주소, 선행 조건, 무료 강화 계약을 검사합니다.', {
  sourceFile: file,
}, ({ sourceFile }) => validateResearch(readResearch(sourceFile)));

register('export_research_chart', '강화 트리를 단일 ResearchBalance.xlsx와 런타임 JSON으로 내보냅니다. DEV 기본, LIVE는 명시합니다. 서버 업로드는 하지 않습니다.', {
  sourceFile: file, releaseKey: z.string().regex(/^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/), environment,
}, ({ sourceFile, releaseKey, environment }) => exportResearch(sourceFile, releaseKey, environment), false);

// 콘솔 업로드는 chart-upload.mjs를 별도 프로세스로 실행한다(브라우저 출력이 MCP stdio와 섞이지 않게).
const execUpload = promisify(execFile);
async function chartUpload(args, script = 'chart-upload.mjs') {
  let stdout;
  try { ({ stdout } = await execUpload(process.execPath, [path.join(projectRoot, 'Tools/backnd-mcp', script), ...args], { cwd: projectRoot, windowsHide: true, timeout: 400_000 })); }
  catch (error) { if (!error.stdout) throw error; stdout = error.stdout; }
  const result = JSON.parse(stdout.trim().split('\n').pop());
  const detail = result.tables ?? result.types; // db-table은 tables, game-log check는 types에 원인이 있다.
  if (!result.ok) throw Error(`${result.code}: ${result.message}` + (detail ? '\n' + JSON.stringify(detail, null, 2) : ''));
  return result;
}

register('console_chart_status', '뒤끝 콘솔 로그인 상태와 GaeGGULDefence 차트 목록(폴더 포함). 로그인이 풀렸으면 사용자가 `node Tools/backnd-mcp/chart-upload.mjs login`을 실행해야 합니다.', {},
  () => chartUpload(['status']), true, true);

register('upload_chart', '엑셀/CSV 파일을 뒤끝 콘솔의 DEV_ 또는 LIVE_ 차트에 업로드하고, 서버 저장 내용을 대조한 뒤 적용합니다. LIVE는 출시 앱에 바로 반영되므로 confirmLive=true가 필요합니다. 차트는 콘솔에 미리 있어야 합니다.', {
  environment: z.enum(['DEV', 'LIVE']), chart: z.string().regex(/^[A-Za-z0-9]+$/).describe('접두어 없는 내용 이름. 예: SkillBalance'),
  file, confirmLive: z.boolean().default(false),
}, ({ environment, chart, file, confirmLive }) =>
  chartUpload(['upload', '--env', environment, '--chart', chart, '--file', localFile(file), ...(confirmLive ? ['--confirm-live'] : [])]), false, true, true);

register('db_table_status', '뒤끝 데이터베이스 테이블을 DB-SCHEMA.md와 비교합니다(타입·PK·Nullable·기본값·클라이언트 권한). DEV는 dev_, LIVE는 live_ 접두어 테이블. 읽기 전용. 뒤끝 콘솔 로그인 필요.', {
  environment,
}, ({ environment }) => chartUpload(['status', '--env', environment], 'db-table.mjs'), true, true);

register('create_db_tables', 'DB-SCHEMA.md 기준으로 콘솔에 없는 뒤끝 데이터베이스 테이블(DEV는 dev_, LIVE는 live_ 접두어)을 자유 테이블·클라이언트 접근 해제로 만들고 다시 읽어 대조합니다. 이미 있는 테이블은 바꾸지 않고 차이만 보고합니다. LIVE는 confirmLive=true가 필요합니다. 뒤끝 콘솔 로그인 필요.', {
  environment: z.enum(['DEV', 'LIVE']), confirmLive: z.boolean().default(false),
  table: z.string().regex(/^[a-z][a-z0-9_]{0,31}$/).optional().describe('하나만 만들 때 접두어 없는 md 테이블 이름. 생략하면 md의 전체 테이블.'),
}, ({ environment, confirmLive, table }) => chartUpload(['create', '--env', environment,
  ...(confirmLive ? ['--confirm-live'] : []), ...(table ? ['--table', table] : [])], 'db-table.mjs'), false, true);

register('list_coupon_campaigns', '뒤끝 콘솔의 쿠폰 캠페인 이름·기간·사용 수를 조회합니다. 쿠폰 코드는 반환하지 않습니다. 뒤끝 콘솔 로그인 필요.', {},
  () => chartUpload(['list'], 'coupon-campaign.mjs'), true, true);

const couponAmount = z.number().int().min(1).max(1_000_000).optional();
register('create_coupon_campaign', '뒤끝 콘솔에 공용 쿠폰 캠페인(<환경>_<title>)을 만들고 저장 내용을 대조합니다. 보상은 COMMON_RewardItems의 재화만 됩니다. 펑션 런타임 설정 couponCampaigns에 같은 이름이 있어야 지급됩니다(결과의 serverAllows). LIVE는 confirmLive=true가 필요합니다. 뒤끝 콘솔 로그인 필요.', {
  environment: z.enum(['DEV', 'LIVE']), title: z.string().regex(/^[A-Z0-9][A-Z0-9_]*$/).describe('접두어 없는 이름. 접두어 포함 20자까지.'),
  code: z.string().regex(/^[A-Z0-9]{2,16}$/), count: z.number().int().min(1).max(300_000).default(100), end: z.iso.date().describe('마지막 사용일(한국 시각).'),
  gold: couponAmount, diamond: couponAmount, stamina: couponAmount, confirmLive: z.boolean().default(false),
}, ({ environment, title, code, count, end, gold, diamond, stamina, confirmLive }) => chartUpload(['create', '--env', environment, '--title', title,
  '--code', code, '--count', String(count), '--end', end, ...Object.entries({ gold, diamond, stamina }).flatMap(([key, value]) => value ? ['--' + key, String(value)] : []),
  ...(confirmLive ? ['--confirm-live'] : [])], 'coupon-campaign.mjs'), false, true);

const owner = z.string().regex(/^[0-9A-Za-z:.\-]{1,64}$/).describe('뒤끝 유저 inDate. 예: 2026-04-26T18:49:57.024Z');
const ownerTable = z.string().regex(/^[a-z][a-z0-9_]{0,31}$/).optional().describe('접두어 없는 md 테이블 이름. 생략하면 owner 컬럼이 있는 md의 전체 테이블.');

register('db_account_rows', '뒤끝 데이터베이스에서 한 계정(owner = inDate)의 행을 조회합니다. DEV는 dev_, LIVE는 live_ 접두어 테이블. 읽기 전용. 뒤끝 콘솔 로그인 필요.', {
  environment, owner, table: ownerTable,
}, ({ environment, owner, table }) => chartUpload(['rows', '--env', environment, '--owner', owner, ...(table ? ['--table', table] : [])], 'db-table.mjs'), true, true);

register('delete_db_account_rows', '뒤끝 데이터베이스에서 한 계정(owner = inDate)의 행을 삭제하고 다시 읽어 남은 행이 없는지 확인합니다. 지운 행 내용을 결과로 돌려줍니다. 복구할 수 없습니다. LIVE는 confirmLive=true가 필요합니다. 뒤끝 콘솔 로그인 필요.', {
  environment: z.enum(['DEV', 'LIVE']), owner, table: ownerTable, confirmLive: z.boolean().default(false),
}, ({ environment, owner, table, confirmLive }) => chartUpload(['delete-rows', '--env', environment, '--owner', owner,
  ...(table ? ['--table', table] : []), ...(confirmLive ? ['--confirm-live'] : [])], 'db-table.mjs'), false, true, true);

const logSince = z.number().positive().max(43_200).optional().describe('최근 몇 분의 로그만 볼지. 생략하면 최신 limit건.');
register('game_log_check', '분석용 게임 로그(tools/backnd-mcp/GAME-LOG.md)를 뒤끝 콘솔에서 읽어 명세와 대조합니다: 키 묶음·app_ver·명세 값·정수, require 종류가 기간 안에 있는지(보관 기간은 보고만). 콘솔 반영은 최대 5분 늦습니다. 읽기 전용. 뒤끝 콘솔 로그인 필요.', {
  environment, sinceMinutes: logSince, require: z.string().regex(/^(all|[a-z_]+(,[a-z_]+)*)$/).optional().describe('쉼표로 나눈 종류 또는 all.'),
  limit: z.number().int().min(1).max(100).default(50).describe('종류마다 받을 최신 행 수. 기간 안 행이 이보다 많으면 truncated.'),
}, ({ environment, sinceMinutes, require, limit }) => chartUpload(['check', '--env', environment, '--limit', String(limit),
  ...(sinceMinutes ? ['--since', String(sinceMinutes)] : []), ...(require ? ['--require', require] : [])], 'game-log.mjs'), true, true);

register('game_log_rows', '분석용 게임 로그 한 종류(접두어 없이, 예: battle_end)의 최근 행(시각·필드만)을 뒤끝 콘솔에서 읽습니다. 읽기 전용. 뒤끝 콘솔 로그인 필요.', {
  environment, type: z.string().regex(/^[a-z_]+$/), sinceMinutes: logSince, limit: z.number().int().min(1).max(100).default(20),
}, ({ environment, type, sinceMinutes, limit }) => chartUpload(['rows', '--env', environment, '--type', type, '--limit', String(limit),
  ...(sinceMinutes ? ['--since', String(sinceMinutes)] : [])], 'game-log.mjs'), true, true);

register('backnd_function_setup', '공식 뒤끝펑션 CLI와 지정 환경의 인증 등록 상태를 확인합니다. 인증 값은 반환하지 않습니다.', {
  environment,
}, ({ environment }) => functionSetup(environment));

register('list_backnd_functions', '지정한 뒤끝펑션 프로필의 배포 함수 목록을 확인합니다. 테스트 계정 로그인이 필요합니다.', {
  environment,
}, ({ environment }) => functionList(environment), true, true);

register('configure_google_purchase_function', '뒤끝 데이터베이스 UUID와 Play Billing RSA 공개키, DEV 뒤끝 테스트 계정을 로컬 펑션 빌드에 설정합니다. 서비스 계정 JWT JSON은 뒤끝 콘솔에서 관리합니다.', {
  environment: z.enum(['DEV', 'LIVE']), databaseId: z.uuid(),
  googlePlayPublicKey: z.string().min(1).max(2048), testAccountInDate: z.string().max(128).optional(),
}, ({ environment, databaseId, googlePlayPublicKey, testAccountInDate }) =>
  configureFunction(environment, databaseId, googlePlayPublicKey, testAccountInDate), false);

register('build_google_purchase_function', 'Google Play 결제 펑션 배포 패키지를 로컬에서 빌드합니다.', {
  environment,
}, ({ environment }) => functionBuild(environment), false);

register('deploy_google_purchase_function', '기본값은 배포 계획 조회입니다. confirm=true로 지정한 환경의 결제 펑션을 빌드하고 배포합니다.', {
  environment: z.enum(['DEV', 'LIVE']), confirm: z.boolean().default(false),
}, ({ environment, confirm }) => functionDeployment(environment, confirm), false, true, true);

await server.connect(new StdioServerTransport());

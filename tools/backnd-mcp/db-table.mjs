// 뒤끝 데이터베이스 테이블을 DB-SCHEMA.md 기준으로 조회·비교·생성한다. 공개 API가 없어 콘솔 API를 페이지 안에서 호출한다.
//   node tools/backnd-mcp/db-table.mjs status --env DEV         md와 콘솔 테이블 비교(읽기 전용)
//   node tools/backnd-mcp/db-table.mjs create --env DEV [--table economystate] [--headed]
//   node tools/backnd-mcp/db-table.mjs create --env LIVE --confirm-live
// DB는 프로젝트당 하나라 환경은 접두어로 나눈다: DEV → dev_economystate, LIVE → live_economystate.
// create는 콘솔에 없는 테이블만 만든다. 이미 있는 테이블은 바꾸지 않고 차이만 보고한다(컬럼 삭제·타입 변경은 콘솔에서 직접).
// 결과는 stdout 마지막 줄의 JSON 한 줄이다. 종료 코드 0 성공, 1 실패, 2 로그인 필요.
import { Fail, apiJson, openProject } from './console-browser.mjs';
import { readSchema, createPayload, compareTable, TABLE_PREFIX } from './db-schema.mjs';

const db = projectId => `/${projectId}/project/database/v1`;

async function liveTables(page, projectId) {
  const list = await apiJson(page, 'GET', `${db(projectId)}/table/list`);
  const names = (list ?? []).map(t => typeof t === 'string' ? t : t.tableName ?? t.PK ?? t.name).filter(Boolean);
  return Object.fromEntries(await Promise.all(names.map(async n =>
    [n, await apiJson(page, 'GET', `${db(projectId)}/table/get?name=${encodeURIComponent(n)}`)])));
}

function report(schema, live) {
  return schema.map(t => live[t.name]
    ? { table: t.name, exists: true, issues: compareTable(t, live[t.name]) }
    : { table: t.name, exists: false, issues: ['콘솔에 없음'] });
}

async function status(opts) {
  const schema = readSchema(opts.env);
  const { context, page, projectId } = await openProject({ headless: !opts.headed });
  try {
    const live = await liveTables(page, projectId);
    const tables = report(schema, live);
    const known = new Set(Object.keys(TABLE_PREFIX).flatMap(env => readSchema(env).map(t => t.name)));
    return { ok: true, command: 'status', env: opts.env, matches: tables.every(t => t.issues.length === 0), tables,
      unknownTables: Object.keys(live).filter(n => !known.has(n)) };
  } finally { await context.close(); }
}

async function create(opts) {
  if (opts.env === 'LIVE' && !opts.confirmLive) throw new Fail('LIVE_NOT_CONFIRMED', 'LIVE 테이블은 출시 펑션이 씁니다. --confirm-live를 함께 지정해야 합니다.');
  const schema = readSchema(opts.env).filter(t => !opts.table || t.baseName === opts.table);
  if (opts.table && schema.length === 0) throw new Fail('BAD_ARGS', `DB-SCHEMA.md에 ${opts.table} 테이블이 없습니다.`);
  const { context, page, projectId } = await openProject({ headless: !opts.headed });
  try {
    const before = await liveTables(page, projectId);
    const created = [];
    for (const t of schema) {
      if (before[t.name]) continue;
      await apiJson(page, 'POST', `${db(projectId)}/table/create`, createPayload(t));
      created.push(t.name);
    }
    // 생성은 비동기로 끝날 수 있어 잠시 기다리며 다시 읽는다.
    let tables;
    for (let i = 0; i < 10; i++, await page.waitForTimeout(2000)) {
      tables = report(schema, await liveTables(page, projectId));
      if (tables.every(t => t.exists)) break;
    }
    const ok = tables.every(t => t.issues.length === 0);
    return { ok, command: 'create', env: opts.env, created, skipped: schema.filter(t => before[t.name]).map(t => t.name), tables,
      ...(ok ? {} : { code: 'SCHEMA_MISMATCH', message: '생성 후 md와 다른 점이 있습니다. tables[].issues를 확인하세요.' }) };
  } finally { await context.close(); }
}

const [command, ...rest] = process.argv.slice(2);
try {
  const opts = {};
  for (let i = 0; i < rest.length; i++) {
    if (rest[i] === '--headed') opts.headed = true;
    else if (rest[i] === '--confirm-live') opts.confirmLive = true;
    else if (rest[i] === '--env') opts.env = rest[++i];
    else if (rest[i] === '--table') opts.table = rest[++i];
    else throw new Fail('BAD_ARGS', '알 수 없는 인자: ' + rest[i]);
  }
  const run = { status, create }[command];
  if (!run) throw new Fail('BAD_ARGS', '명령: status | create');
  if (!TABLE_PREFIX[opts.env]) throw new Fail('BAD_ARGS', '--env는 DEV 또는 LIVE여야 합니다.');
  const result = await run(opts);
  console.log(JSON.stringify(result));
  if (!result.ok) process.exit(1);
} catch (e) {
  const code = e instanceof Fail ? e.code : 'ERROR';
  console.log(JSON.stringify({ ok: false, command, code, message: e.message, ...(e.extra ?? {}) }));
  process.exit(code === 'LOGIN_REQUIRED' ? 2 : 1);
}

// 뒤끝 데이터베이스 테이블을 DB-SCHEMA.md 기준으로 조회·비교·생성하고, 계정(owner)별 행을 조회·삭제한다. 공개 API가 없어 콘솔 API를 페이지 안에서 호출한다.
//   node tools/backnd-mcp/db-table.mjs status --env DEV         md와 콘솔 테이블 비교(읽기 전용)
//   node tools/backnd-mcp/db-table.mjs create --env DEV [--table economystate] [--headed]
//   node tools/backnd-mcp/db-table.mjs create --env LIVE --confirm-live
//   node tools/backnd-mcp/db-table.mjs add-columns --env DEV [--table economystate] [--confirm-live]   기존 테이블에 md에만 있는 컬럼 추가
//   node tools/backnd-mcp/db-table.mjs rows --env DEV --owner <inDate> [--table economystate]      계정 행 조회(읽기 전용)
//   node tools/backnd-mcp/db-table.mjs delete-rows --env DEV --owner <inDate> [--table economystate] [--confirm-live]
//   rows·delete-rows에 --table economyoperation --action refund_check 를 주면 그 행동 행만 다룬다(예: DEV 환불 당일 재확인).
//   rows는 --action만 주고 --owner를 빼면 모든 계정의 그 행동 행을 읽는다. delete-rows는 --owner가 꼭 있어야 한다.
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

// 이미 있는 테이블에 md에만 있는 컬럼을 콘솔 "컬럼 삽입"과 같은 본문으로 추가한다. 기존 컬럼은 바꾸거나 지우지 않는다.
async function addColumns(opts) {
  if (opts.env === 'LIVE' && !opts.confirmLive) throw new Fail('LIVE_NOT_CONFIRMED', 'LIVE 테이블은 출시 펑션이 씁니다. --confirm-live를 함께 지정해야 합니다.');
  const schema = readSchema(opts.env).filter(t => !opts.table || t.baseName === opts.table);
  if (opts.table && schema.length === 0) throw new Fail('BAD_ARGS', `DB-SCHEMA.md에 ${opts.table} 테이블이 없습니다.`);
  const { context, page, projectId } = await openProject({ headless: !opts.headed });
  try {
    const before = await liveTables(page, projectId);
    const added = [];
    for (const t of schema) {
      const live = before[t.name];
      if (!live) continue;
      const names = new Set(Object.values(live.schema?.columns ?? {}).map(c => c.name));
      for (const c of t.columns.filter(c => !names.has(c.name))) {
        const r = await apiJson(page, 'POST', `${db(projectId)}/data/column/insert`,
          { name: t.name, column: c.name, type: c.type, defaultValue: c.defaultValue, nullable: c.nullable });
        if (r?.success === false || r?.result?.success === false) throw new Fail('API_ERROR', `${t.name}.${c.name} 추가 실패: ${r.error || r.result?.message}`);
        added.push(`${t.name}.${c.name}`);
      }
    }
    const tables = report(schema, await liveTables(page, projectId));
    const ok = tables.every(t => t.issues.length === 0);
    return { ok, command: 'add-columns', env: opts.env, added, tables,
      ...(ok ? {} : { code: 'SCHEMA_MISMATCH', message: '추가 후 md와 다른 점이 있습니다. tables[].issues를 확인하세요.' }) };
  } finally { await context.close(); }
}

// md에 없는 컬럼만 콘솔 "컬럼 삭제"와 같은 경로로 지운다(이름을 바꾼 열 정리용). md에 있는 컬럼은 지우지 않는다.
// 컬럼 삭제는 값도 함께 사라지므로, 값이 들어 있는 행이 있으면 지우지 않는다.
async function dropColumns(opts) {
  if (opts.env === 'LIVE' && !opts.confirmLive) throw new Fail('LIVE_NOT_CONFIRMED', 'LIVE 테이블은 출시 펑션이 씁니다. --confirm-live를 함께 지정해야 합니다.');
  if (!opts.column) throw new Fail('BAD_ARGS', '--column에 지울 컬럼 이름을 지정해야 합니다.');
  const schema = readSchema(opts.env).filter(t => !opts.table || t.baseName === opts.table);
  if (schema.length !== 1) throw new Fail('BAD_ARGS', '--table에 DB-SCHEMA.md의 테이블 하나를 지정해야 합니다.');
  const [t] = schema;
  if (t.columns.some(c => c.name === opts.column)) throw new Fail('BAD_ARGS', `${opts.column}은 DB-SCHEMA.md에 있는 컬럼이라 지우지 않습니다.`);
  const { context, page, projectId } = await openProject({ headless: !opts.headed });
  try {
    const live = (await liveTables(page, projectId))[t.name];
    if (!live || !Object.values(live.schema?.columns ?? {}).some(c => c.name === opts.column))
      throw new Fail('NOT_FOUND', `${t.name}.${opts.column} 컬럼이 콘솔에 없습니다.`);
    const filled = await readRows(page, projectId, t.name, `${opts.column} IS NOT NULL`);
    if (filled.length) throw new Fail('COLUMN_HAS_DATA', `${t.name}.${opts.column}에 값이 있는 행이 ${filled.length}개 있어 지우지 않습니다.`);
    const r = await apiJson(page, 'POST', `${db(projectId)}/data/column/delete`, { name: t.name, column: opts.column });
    if (r?.success === false || r?.result?.success === false) throw new Fail('API_ERROR', `${t.name}.${opts.column} 삭제 실패: ${r.error || r.result?.message}`);
    const tables = report(schema, await liveTables(page, projectId));
    const ok = tables.every(x => x.issues.length === 0);
    return { ok, command: 'drop-column', env: opts.env, dropped: `${t.name}.${opts.column}`, tables,
      ...(ok ? {} : { code: 'SCHEMA_MISMATCH', message: '삭제 후 md와 다른 점이 있습니다. tables[].issues를 확인하세요.' }) };
  } finally { await context.close(); }
}

// 콘솔 API는 where를 SQL 문자열로 받는다. inDate 형식만 허용해 따옴표·연산자 주입을 막는다.
function ownerWhere(owner, action, table, readOnly = false) {
  if (readOnly && owner == null && action != null) return actionWhere(action, table);
  if (!/^[0-9A-Za-z:._\-]{1,64}$/.test(owner ?? '')) throw new Fail('BAD_ARGS', '--owner는 뒤끝 유저 inDate(또는 system:google_void_sync 같은 시스템 owner)여야 합니다. 예: 2026-04-26T18:49:57.024Z');
  if (action == null) return `owner = "${owner}"`;
  return `owner = "${owner}" AND ${actionWhere(action, table)}`;
}

function actionWhere(action, table) {
  if (table !== 'economyoperation') throw new Fail('BAD_ARGS', '--action은 --table economyoperation과 함께만 쓴다.');
  if (!/^[a-z_]{1,40}$/.test(action)) throw new Fail('BAD_ARGS', '--action은 소문자·밑줄 행동 이름이어야 합니다. 예: refund_check');
  return `action = "${action}"`;
}

function ownerTables(opts) {
  const schema = readSchema(opts.env).filter(t => !opts.table || t.baseName === opts.table);
  if (opts.table && schema.length === 0) throw new Fail('BAD_ARGS', `DB-SCHEMA.md에 ${opts.table} 테이블이 없습니다.`);
  return schema.filter(t => t.columns.some(c => c.name === 'owner')).map(t => t.name);
}

async function readRows(page, projectId, name, where) {
  const rows = [];
  for (let offset = 0; ; offset += 100) {
    const r = await apiJson(page, 'GET', `${db(projectId)}/data/get?name=${encodeURIComponent(name)}&limit=100&offset=${offset}&where=${encodeURIComponent(where)}`);
    if (r?.success === false || r?.result?.success === false) throw new Fail('API_ERROR', `${name} 조회 실패: ${r.error || r.result?.message}`);
    rows.push(...(r.result.data ?? []));
    if (rows.length >= (r.result.totalCount ?? 0) || !(r.result.data ?? []).length) return rows;
  }
}

async function rows(opts) {
  const where = ownerWhere(opts.owner, opts.action, opts.table, true), names = ownerTables(opts);
  const { context, page, projectId } = await openProject({ headless: !opts.headed });
  try {
    const tables = [];
    for (const name of names) { const data = await readRows(page, projectId, name, where); tables.push({ table: name, count: data.length, rows: data }); }
    return { ok: true, command: 'rows', env: opts.env, owner: opts.owner, tables };
  } finally { await context.close(); }
}

// 지운 행 내용을 결과에 남긴다. 콘솔 삭제는 복구할 수 없다.
async function deleteRows(opts) {
  if (opts.env === 'LIVE' && !opts.confirmLive) throw new Fail('LIVE_NOT_CONFIRMED', 'LIVE 행은 실제 유저 데이터입니다. --confirm-live를 함께 지정해야 합니다.');
  const where = ownerWhere(opts.owner, opts.action, opts.table), names = ownerTables(opts);
  const { context, page, projectId } = await openProject({ headless: !opts.headed });
  try {
    const tables = [];
    for (const name of names) {
      const deleted = await readRows(page, projectId, name, where);
      // 콘솔 삭제는 두 컬럼 조건(owner AND action)을 거절한다. --action이면 읽은 행을 기본 키로 하나씩 지운다.
      const selections = opts.action == null ? (deleted.length ? [where] : []) : deleted.map(row => {
        if (!/^[0-9A-Za-z:._\-]{1,128}$/.test(row.operation_key ?? '')) throw new Fail('API_ERROR', `${name} 행 키 형식이 예상과 다릅니다.`);
        return `operation_key = "${row.operation_key}"`;
      });
      for (const selection of selections) {
        // 삭제 응답은 [{ success, result: { affected_rows } }] 배열이다.
        const r = [].concat(await apiJson(page, 'POST', `${db(projectId)}/data/delete`, { name, where: selection }))[0];
        if (r?.success === false || r?.result?.success === false) throw new Fail('API_ERROR', `${name} 삭제 실패: ${r.error || r.result?.message}`);
      }
      const remaining = deleted.length ? (await readRows(page, projectId, name, where)).length : 0;
      tables.push({ table: name, deletedCount: deleted.length - remaining, remaining, deleted });
    }
    const ok = tables.every(t => t.remaining === 0);
    return { ok, command: 'delete-rows', env: opts.env, owner: opts.owner, tables,
      ...(ok ? {} : { code: 'ROWS_REMAIN', message: '삭제 후에도 남은 행이 있습니다. tables[].remaining을 확인하세요.' }) };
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
    else if (rest[i] === '--owner') opts.owner = rest[++i];
    else if (rest[i] === '--action') opts.action = rest[++i];
    else if (rest[i] === '--column') opts.column = rest[++i];
    else throw new Fail('BAD_ARGS', '알 수 없는 인자: ' + rest[i]);
  }
  const run = { status, create, 'add-columns': addColumns, 'drop-column': dropColumns, rows, 'delete-rows': deleteRows }[command];
  if (!run) throw new Fail('BAD_ARGS', '명령: status | create | add-columns | drop-column | rows | delete-rows');
  if (!TABLE_PREFIX[opts.env]) throw new Fail('BAD_ARGS', '--env는 DEV 또는 LIVE여야 합니다.');
  const result = await run(opts);
  console.log(JSON.stringify(result));
  if (!result.ok) process.exit(1);
} catch (e) {
  const code = e instanceof Fail ? e.code : 'ERROR';
  console.log(JSON.stringify({ ok: false, command, code, message: e.message, ...(e.extra ?? {}) }));
  process.exit(code === 'LOGIN_REQUIRED' ? 2 : 1);
}

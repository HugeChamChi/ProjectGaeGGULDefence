// 분석용 게임 로그(GAME-LOG.md)를 뒤끝 콘솔에서 읽고 명세와 대조한다. 공개 API가 없어 콘솔 API를 페이지 안에서 부른다. 읽기 전용.
//   node tools/backnd-mcp/game-log.mjs types --env DEV                                   명세 종류의 콘솔 존재 여부·콘솔 표시 보관 기간
//   node tools/backnd-mcp/game-log.mjs rows --env DEV --type battle_end [--limit 20] [--since 60]
//   node tools/backnd-mcp/game-log.mjs check --env DEV [--since 120] [--require battle_start,battle_end|all] [--limit 100]
// check: 최근 --since분 로그의 키 묶음·app_ver·명세 값·정수, --require 종류가 기간 안에 있는지. 보관 기간은 콘솔 표시값과 보낸 값을 함께 보고만 한다.
// 로그는 콘솔 반영까지 최대 5분 걸린다. 결과는 stdout 마지막 줄의 JSON 한 줄. 종료 코드 0 통과, 1 실패, 2 로그인 필요.
import { Fail, api, apiJson, openProject } from './console-browser.mjs';
import { PREFIX, readSpec, readRetention, checkLogs, recentRows, rowFields } from './game-log-spec.mjs';

const MAX_LIMIT = 100;

async function schemas(page, projectId) {
  const out = [], seen = new Set();
  let key = null;
  do {
    const r = await apiJson(page, 'GET', `/${projectId}/project/gameLog/schema?limit=50${key ? '&LastEvaluatedKey=' + encodeURIComponent(JSON.stringify(key)) : ''}`);
    out.push(...(r?.rows ?? []));
    key = r?.LastEvaluatedKey ?? null;
    if (key && seen.has(JSON.stringify(key))) throw new Fail('API_ERROR', '로그 종류 목록이 같은 페이지를 되풀이합니다.');
    if (key) seen.add(JSON.stringify(key));
  } while (key);
  return out;
}

// 로그가 한 번도 없던 종류는 404다(빈 목록). 종류가 콘솔에 있는데 404면 null: 호출한 쪽이 그 종류만 실패로 본다.
async function logRows(page, projectId, logType, limit, exists) {
  const r = await api(page, 'GET', `/${projectId}/project/gameLog/v2.5?action=${encodeURIComponent(logType)}&limit=${limit}`);
  if (r.status === 404) return exists ? null : [];
  if (r.status < 200 || r.status >= 300) throw new Fail('API_ERROR', `${logType} 조회 → ${r.status} ${r.body.slice(0, 300)}`);
  return JSON.parse(r.body)?.rows ?? [];
}

async function withConsole(opts, run) {
  const { context, page, projectId } = await openProject({ headless: !opts.headed });
  try { return await run(page, projectId); } finally { await context.close(); }
}

async function types(opts) {
  const spec = readSpec(), prefix = PREFIX[opts.env];
  return withConsole(opts, async (page, projectId) => {
    const all = await schemas(page, projectId);
    return { ok: true, command: 'types', env: opts.env, retention: readRetention(),
      types: [...spec.keys()].map(type => { const s = all.find(x => x.logType === prefix + type); return { type, logType: prefix + type, exists: !!s, expirationDays: s?.expirationDays ?? null, createdAt: s?.createdAt ?? null }; }) };
  });
}

// 행은 시각과 필드만 낸다(계정 식별자·닉네임은 대화로 내보내지 않는다).
async function rows(opts) {
  if (!readSpec().has(opts.type)) throw new Fail('BAD_ARGS', '--type은 GAME-LOG.md 표의 종류여야 합니다(접두어 없이).');
  return withConsole(opts, async (page, projectId) => {
    const logType = PREFIX[opts.env] + opts.type, exists = (await schemas(page, projectId)).some(s => s.logType === logType);
    const fetched = await logRows(page, projectId, logType, opts.limit, exists);
    if (!fetched) throw new Fail('API_ERROR', `${logType}는 콘솔 목록에 있는데 조회가 404입니다.`);
    const { rows: list, truncated } = recentRows(fetched, opts.since, Date.now(), opts.limit);
    return { ok: true, command: 'rows', env: opts.env, type: opts.type, count: list.length, truncated, rows: list.map(row => ({ inDate: row.inDate, fields: rowFields(row) })) };
  });
}

async function check(opts) {
  const spec = readSpec(), prefix = PREFIX[opts.env], required = opts.required;
  return withConsole(opts, async (page, projectId) => {
    const all = await schemas(page, projectId), found = {}, truncated = {}, notFound = [];
    let existing = 0;
    for (const type of spec.keys()) {
      const exists = all.some(s => s.logType === prefix + type);
      const fetched = await logRows(page, projectId, prefix + type, opts.limit, exists);
      existing += exists;
      if (!fetched) { notFound.push(type); continue; }
      ({ rows: found[type], truncated: truncated[type] } = recentRows(fetched, opts.since, Date.now(), opts.limit));
    }
    // 목록에 있는 종류가 전부 404면 조회 API가 바뀐 것이다. 일부만이면 그 종류만 실패로 남긴다(보관 기간이 지나 비었을 수 있다).
    if (existing && notFound.length === existing) throw new Fail('API_ERROR', '콘솔 목록에 있는 로그 종류의 조회가 모두 404입니다.');
    const result = checkLogs({ spec, retention: readRetention(), prefix, schemas: all, rows: found, truncated, notFound, required });
    return { ok: result.ok, command: 'check', env: opts.env, sinceMinutes: opts.since ?? null, required, types: result.types,
      ...(result.ok ? {} : { code: 'CHECK_FAILED', message: result.empty ? '기간 안에 로그가 하나도 없습니다.' : 'types[].issues를 확인하세요.' }) };
  });
}

const [command, ...rest] = process.argv.slice(2);
try {
  const opts = { limit: 50 };
  for (let i = 0; i < rest.length; i++) {
    if (rest[i] === '--headed') opts.headed = true;
    else if (rest[i] === '--env') opts.env = rest[++i];
    else if (rest[i] === '--type') opts.type = rest[++i];
    else if (rest[i] === '--require') opts.require = rest[++i];
    else if (rest[i] === '--since') opts.since = Number(rest[++i]);
    else if (rest[i] === '--limit') opts.limit = Number(rest[++i]);
    else throw new Fail('BAD_ARGS', '알 수 없는 인자: ' + rest[i]);
  }
  const commands = { types, rows, check };
  if (!Object.hasOwn(commands, command)) throw new Fail('BAD_ARGS', '명령: types | rows | check');
  const run = commands[command];
  if (!Object.hasOwn(PREFIX, opts.env ?? '')) throw new Fail('BAD_ARGS', '--env는 DEV 또는 LIVE여야 합니다.');
  const spec = readSpec();
  opts.required = opts.require === 'all' ? [...spec.keys()] : (opts.require ? opts.require.split(',').filter(Boolean) : []);
  const unknown = opts.required.filter(type => !spec.has(type));
  if (unknown.length) throw new Fail('BAD_ARGS', '--require에 명세에 없는 종류: ' + unknown.join(','));
  if (!Number.isInteger(opts.limit) || opts.limit < 1 || opts.limit > MAX_LIMIT) throw new Fail('BAD_ARGS', `--limit은 1~${MAX_LIMIT}입니다.`);
  if (opts.since !== undefined && !(opts.since > 0)) throw new Fail('BAD_ARGS', '--since는 0보다 큰 분 단위 숫자입니다.');
  const result = await run(opts);
  console.log(JSON.stringify(result));
  if (!result.ok) process.exit(1);
} catch (e) {
  const code = e instanceof Fail ? e.code : 'ERROR';
  console.log(JSON.stringify({ ok: false, command, code, message: e.message, ...(e.extra ?? {}) }));
  process.exit(code === 'LOGIN_REQUIRED' ? 2 : 1);
}

import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { readSpec, readRetention, checkLogs, recentRows, rowFields } from '../game-log-spec.mjs';

// 분석용 게임 로그(tools/backnd-mcp/GAME-LOG.md): 전송은 GameLog.Send 한 곳, 로그 종류·키는 문서 표와 코드가 같아야 한다.
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../..');
const gameLogFile = path.join(root, 'Assets/WorkSpace/HSD/Scripts/CoreSystem/GameLog.cs');

function csFiles(dir) {
  return fs.readdirSync(dir, { withFileTypes: true }).flatMap(entry => {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) return csFiles(full);
    return entry.name.endsWith('.cs') ? [full] : [];
  });
}

const sources = csFiles(path.join(root, 'Assets')).map(file => ({ file, code: fs.readFileSync(file, 'utf8') }));

function sends() {
  const found = [];
  for (const { file, code } of sources) {
    for (const match of code.matchAll(/GameLog\.Send\(\s*"([^"]+)"\s*,\s*new Param\s*\{([\s\S]*?)\}\s*\);/g))
      found.push({ file: path.relative(root, file), type: match[1], keys: [...match[2].matchAll(/\{\s*"([^"]+)"\s*,/g)].map(key => key[1]) });
  }
  return found;
}

test('only GameLog calls the BACKND game log, once, with retention and environment prefix', () => {
  const callers = sources.filter(({ code }) => /Backend\.GameLog\./.test(code)).map(({ file }) => file);
  assert.deepEqual(callers, [gameLogFile]);
  const code = fs.readFileSync(gameLogFile, 'utf8');
  // 보관 기간을 빼면 뒤끝 기본 90일이 되고, 종류별 첫 로그에서 고정되어 바꿀 수 없다.
  assert.match(code, /Backend\.GameLog\.InsertLogV2\(ChartEnvironment\.Prefix \+ type, param, ExpirationDays, /);
  assert.match(code, /const int ExpirationDays = \d+;/);
  assert.match(code, /if \(!Backend\.IsLogin\) return;/);
  assert.match(code, /param\.Add\("app_ver", Application\.version\);/);
  // 한 번만 보내고 실패는 버린다(요금 규칙 R3). 재시도 루프나 동기 호출을 두지 않는다.
  assert.equal((code.match(/InsertLogV2\(/g) ?? []).length, 1);
  assert.doesNotMatch(code, /\b(?:while|for|goto)\b/);
});

test('every GameLog.Send call is checked: literal type and inline Param', () => {
  const calls = sources.reduce((count, { code }) => count + (code.match(/GameLog\.Send\(/g) ?? []).length, 0);
  assert.ok(calls > 0, 'no GameLog.Send calls found');
  assert.equal(sends().length, calls, 'GameLog.Send must be called as GameLog.Send("type", new Param { ... });');
});

test('log types and keys match the spec table', () => {
  const documented = readSpec();
  const used = new Set();
  for (const send of sends()) {
    used.add(send.type);
    assert.ok(documented.has(send.type), `${send.file}: ${send.type} is not in GAME-LOG.md`);
    // 키 묶음이 바뀌면 뒤끝이 새 스키마를 만들고 CSV는 최근 묶음만 받는다. 종류마다 고정한다.
    assert.deepEqual([...send.keys].sort(), documented.get(send.type).keys, `${send.file} ${send.type}`);
  }
  assert.deepEqual([...used].sort(), [...documented.keys()].sort());
});

test('log types and keys follow BACKND naming rules', () => {
  for (const send of sends()) {
    assert.match(send.type, /^[a-z][a-z0-9_]*$/, send.file);
    assert.ok(send.keys.length > 0 && send.keys.length < 100, `${send.file} ${send.type}`);
    assert.equal(new Set(send.keys.map(key => key.toLowerCase())).size, send.keys.length, `${send.file} ${send.type} duplicate key`);
    for (const key of send.keys) {
      // 뒤끝: _나 숫자로 시작 금지, 예약 키(문서 game_id, SDK gamer_id, nickname, inDate)는 대소문자 무시. app_ver는 GameLog가 붙인다.
      assert.match(key, /^[a-z][a-z0-9_]*$/, `${send.file} ${send.type}.${key}`);
      assert.ok(!['nickname', 'game_id', 'gamer_id', 'indate', 'app_ver'].includes(key.toLowerCase()), `${send.file} ${send.type}.${key}`);
    }
  }
});

// 콘솔에서 읽은 로그를 명세와 대조하는 game-log.mjs check의 판정(네트워크 없음).
const fixtureSpec = readSpec([
  '| 종류 | 때 | 키 | 곳 |', '|---|---|---|---|',
  '| `battle_end` | 끝 | `run`, `result`(win/lose/quit), `round`(int) | x |',
  '| `ad_show` | 광고 | `placement`(shop_daily/battle_bonus), `result`(rewarded/closed) | x |',
].join('\n'));
const row = (fields, inDate = '2026-12-27T06:00:00.000Z') => ({ inDate, data: { unknown_fields: fields } });

test('spec parser reads keys, allowed values and integer keys from the key column', () => {
  const def = fixtureSpec.get('battle_end');
  assert.deepEqual(def.keys, ['result', 'round', 'run']);
  assert.deepEqual(def.enums.get('result'), ['win', 'lose', 'quit']);
  assert.deepEqual(def.ints, ['round']);
  // 실제 명세의 값 검사 대상을 고정한다: 괄호 문법이 어긋나 검사가 빠지면 여기서 잡힌다.
  const real = readSpec();
  assert.deepEqual([...real.keys()], ['tutorial_step', 'battle_start', 'battle_end', 'ad_show', 'iap_flow', 'client_error']);
  const summary = Object.fromEntries([...real].map(([type, d]) => [type, { enums: [...d.enums.keys()].sort(), ints: [...d.ints].sort() }]));
  assert.deepEqual(summary, {
    tutorial_step: { enums: [], ints: ['step'] },
    battle_start: { enums: ['mode'], ints: ['chief', 'deck'] },
    battle_end: { enums: ['mode', 'result'], ints: ['boss_kills', 'round', 'sec'] },
    ad_show: { enums: ['placement', 'result'], ints: [] },
    iap_flow: { enums: ['step'], ints: [] },
    client_error: { enums: ['code'], ints: [] },
  });
  // 설명에 /가 있는데 허용값 꼴이 아니면(공백 등) 조용히 넘어가지 않는다. 백틱과 괄호 사이 공백은 허용.
  assert.throws(() => readSpec('| `a` | x | `k`(win / lose) | y |'), /a\.k의 허용값/);
  assert.deepEqual(readSpec('| `a` | x | `k` (v1/v_2) | y |').get('a').enums.get('k'), ['v1', 'v_2']);
  assert.ok(readRetention() > 0);
  assert.equal(readRetention('private const int ExpirationDays = 45;'), 45);
});

test('check passes matching rows and reports key, value, integer and app_ver problems', () => {
  const ok = checkLogs({ spec: fixtureSpec, retention: 60, prefix: 'DEV_', required: ['battle_end'],
    schemas: [{ logType: 'DEV_battle_end', expirationDays: 60 }],
    rows: { battle_end: [row({ run: 'r1', result: 'lose', round: 3, app_ver: '1.0' })] } });
  assert.equal(ok.ok, true, JSON.stringify(ok.types));
  assert.deepEqual(ok.types.find(t => t.type === 'battle_end').counts, { 'result=lose': 1 });

  const bad = checkLogs({ spec: fixtureSpec, retention: 60, prefix: 'DEV_', required: ['battle_end', 'ad_show'],
    schemas: [{ logType: 'DEV_battle_end', expirationDays: 90 }],
    rows: { battle_end: [row({ run: 'r1', result: 'draw', round: 'x' }), row({ run: 'r2', result: 'win', round: 1, extra: 1, app_ver: '1' })] } });
  const issues = bad.types.find(t => t.type === 'battle_end').issues.join('\n');
  assert.equal(bad.ok, false);
  // 콘솔 표시 보관 기간은 보낸 값과 무관하게 90이라 실패로 보지 않고 둘 다 보고한다.
  assert.doesNotMatch(issues, /보관/);
  assert.deepEqual([bad.types[0].consoleExpirationDays, bad.types[0].sentExpirationDays], [90, 60]);
  assert.match(issues, /#1.*app_ver 없음/);
  assert.match(issues, /result=draw/);
  assert.match(issues, /round="x"는 정수가 아님/);
  assert.match(issues, /#2.*키 \[extra,result,round,run\]/);
  assert.match(bad.types.find(t => t.type === 'ad_show').issues.join(), /기간 안에 로그가 없음/);
  assert.throws(() => checkLogs({ spec: fixtureSpec, retention: 60, prefix: 'DEV_', required: ['nope'] }), /명세에 없는 종류/);

  // 정수 키에 빈 값·null·지수 표기는 정수가 아니다(값이 없을 때 빈 문자열을 보내는 규칙 때문에 특히).
  const ints = checkLogs({ spec: fixtureSpec, retention: 60, prefix: 'DEV_',
    rows: { battle_end: ['', null, '1e3', true, ' ', '-1', 7].map(round => row({ run: 'r', result: 'win', round, app_ver: '1' })) } });
  const intIssues = ints.types.find(t => t.type === 'battle_end').issues;
  assert.equal(intIssues.length, 5, intIssues.join('\n'));
  assert.ok(!intIssues.some(i => /round=("-1"|7)/.test(i)));
});

test('check fails when no type has any log in the window, and carries truncation', () => {
  const none = checkLogs({ spec: fixtureSpec, retention: 60, prefix: 'DEV_' });
  assert.equal(none.ok, false);
  assert.equal(none.empty, true);
  const one = checkLogs({ spec: fixtureSpec, retention: 60, prefix: 'DEV_', truncated: { ad_show: true },
    rows: { ad_show: [row({ placement: 'shop_daily', result: 'closed', app_ver: '1' })] } });
  assert.equal(one.ok, true);
  assert.equal(one.types.find(t => t.type === 'ad_show').truncated, true);
  // 목록에 있는데 조회가 404인 종류는 그 종류만 실패하고 다른 종류 결과는 남는다.
  const lost = checkLogs({ spec: fixtureSpec, retention: 60, prefix: 'DEV_', notFound: ['battle_end'],
    rows: { ad_show: [row({ placement: 'shop_daily', result: 'closed', app_ver: '1' })] } });
  assert.equal(lost.ok, false);
  assert.match(lost.types.find(t => t.type === 'battle_end').issues.join(), /조회 404/);
  assert.deepEqual(lost.types.find(t => t.type === 'ad_show').issues, []);
});

test('rows: fields merge top-level data with unknown_fields; --since filters and reports truncation', () => {
  assert.deepEqual(rowFields({ data: { unknown_fields: { a: 1 } } }), { a: 1 });
  assert.deepEqual(rowFields({ data: { a: 1 } }), { a: 1 });
  assert.deepEqual(rowFields({ data: { step: 1, unknown_fields: { app_ver: '1' } } }), { step: 1, app_ver: '1' });
  assert.deepEqual(rowFields({}), {});
  const now = Date.parse('2026-12-27T06:00:00.000Z');
  const list = [row({}, '2026-12-27T05:50:00.000Z'), row({}, '2026-12-27T04:00:00.000Z')];
  assert.deepEqual(recentRows(list, 30, now, 2), { rows: [list[0]], truncated: false });
  assert.deepEqual(recentRows(list, undefined, now), { rows: list, truncated: false });
  // limit만큼 받았고 전부 기간 안이면 더 있을 수 있다.
  assert.equal(recentRows(list, 600, now, 2).truncated, true);
  // 시각을 못 읽은 행은 버리지 않는다.
  assert.equal(recentRows([{ data: {} }], 30, now).rows.length, 1);
});

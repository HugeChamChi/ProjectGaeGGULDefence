import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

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

// 종류 → 키 목록. 표의 키 칸(셋째 칸)에서 백틱으로 쓴 이름만 읽는다.
function spec() {
  const text = fs.readFileSync(path.join(root, 'tools/backnd-mcp/GAME-LOG.md'), 'utf8');
  const types = new Map();
  for (const line of text.split('\n')) {
    const match = line.match(/^\| `([a-z_]+)` \|[^|]*\|([^|]*)\|/);
    if (match) types.set(match[1], [...match[2].matchAll(/`([^`]+)`/g)].map(key => key[1]).sort());
  }
  return types;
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
  const documented = spec();
  const used = new Set();
  for (const send of sends()) {
    used.add(send.type);
    assert.ok(documented.has(send.type), `${send.file}: ${send.type} is not in GAME-LOG.md`);
    // 키 묶음이 바뀌면 뒤끝이 새 스키마를 만들고 CSV는 최근 묶음만 받는다. 종류마다 고정한다.
    assert.deepEqual([...send.keys].sort(), documented.get(send.type), `${send.file} ${send.type}`);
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

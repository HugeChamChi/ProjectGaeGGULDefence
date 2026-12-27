// 분석용 게임 로그 명세(GAME-LOG.md)를 읽고, 콘솔에서 받은 로그가 명세와 맞는지 판정한다. 네트워크 없이 검사할 수 있게 분리했다.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
export const specFile = path.join(root, 'tools/backnd-mcp/GAME-LOG.md');
export const gameLogFile = path.join(root, 'Assets/WorkSpace/HSD/Scripts/CoreSystem/GameLog.cs');
export const PREFIX = { DEV: 'DEV_', LIVE: 'LIVE_' };

// 종류 → { keys, enums: Map(키 → 허용값), ints }. 키 칸의 `키`(설명)에서 설명이 a/b/c 꼴이면 허용값, int로 시작하면 정수.
// 설명에 /가 있는데 허용값 꼴이 아니면 오류: 띄어쓰기 하나로 값 검사가 조용히 빠지지 않게 한다.
export function readSpec(text = fs.readFileSync(specFile, 'utf8')) {
  const spec = new Map();
  for (const line of text.split('\n')) {
    const row = line.match(/^\| `([a-z_]+)` \|[^|]*\|([^|]*)\|/);
    if (!row) continue;
    const def = { keys: [], enums: new Map(), ints: [] };
    for (const [, key, note] of row[2].matchAll(/`([^`]+)`(?:\s*\(([^)]*)\))?/g)) {
      def.keys.push(key);
      if (note && /^[A-Za-z0-9_]+(?:\/[A-Za-z0-9_]+)+$/.test(note)) def.enums.set(key, note.split('/'));
      else if (note?.includes('/')) throw new Error(`${row[1]}.${key}의 허용값은 a/b/c 꼴(공백 없이)이어야 합니다: (${note})`);
      else if (note && /^int\b/.test(note)) def.ints.push(key);
    }
    def.keys.sort();
    spec.set(row[1], def);
  }
  return spec;
}

// GameLog.cs의 보관 일수. 콘솔 종류 목록의 expirationDays는 보낸 값과 무관하게 90으로 보여(2026-12-27: 클라 60·펑션 30 모두 90) 판정에 쓰지 않고 함께 보고만 한다.
export function readRetention(code = fs.readFileSync(gameLogFile, 'utf8')) {
  const match = code.match(/const int ExpirationDays = (\d+);/);
  if (!match) throw new Error('GameLog.cs에서 ExpirationDays를 찾지 못했습니다.');
  return Number(match[1]);
}

// 콘솔 행의 필드. 스키마가 없으면 data.unknown_fields 아래에 온다. 콘솔에 스키마를 등록하면 최상위와 섞일 수 있어 합친다.
export function rowFields(row) {
  const { unknown_fields, ...rest } = row?.data ?? {};
  return { ...rest, ...unknown_fields };
}

// 정수 키: 숫자는 정수, 문자열은 정수 표기만. ''·null·'1e3'은 아니다.
const isInteger = value => typeof value === 'number' ? Number.isInteger(value) : typeof value === 'string' && /^-?\d+$/.test(value);

// schemas: 콘솔 schema 목록 [{ logType, expirationDays }], rows: { 종류: [행] }(최신순), truncated: { 종류: 더 있을 수 있음 },
// notFound: 콘솔 목록에 있는데 조회가 404인 종류, required: 기간 안에 꼭 있어야 하는 종류.
export function checkLogs({ spec, retention, prefix, schemas = [], rows = {}, truncated = {}, notFound = [], required = [] }) {
  for (const type of required) if (!spec.has(type)) throw new Error(`명세에 없는 종류: ${type}`);
  const types = [...spec].map(([type, def]) => {
    const logType = prefix + type, schema = schemas.find(s => s.logType === logType), list = rows[type] ?? [], issues = [];
    if (notFound.includes(type)) issues.push('조회 404(종류는 콘솔 목록에 있음)');
    else if (required.includes(type) && list.length === 0) issues.push('기간 안에 로그가 없음');
    list.forEach((row, index) => {
      const fields = rowFields(row), at = `#${index + 1}(${row.inDate ?? '?'})`;
      if (!('app_ver' in fields)) issues.push(`${at} app_ver 없음`);
      const keys = Object.keys(fields).filter(key => key !== 'app_ver').sort();
      if (keys.join() !== def.keys.join()) issues.push(`${at} 키 [${keys}] ≠ 명세 [${def.keys}]`);
      for (const [key, values] of def.enums) if (key in fields && !values.includes(String(fields[key]))) issues.push(`${at} ${key}=${fields[key]}는 명세 값(${values.join('/')})이 아님`);
      for (const key of def.ints) if (key in fields && !isInteger(fields[key])) issues.push(`${at} ${key}=${JSON.stringify(fields[key])}는 정수가 아님`);
    });
    const counts = {};
    for (const [key] of def.enums) for (const row of list) { const value = `${key}=${rowFields(row)[key]}`; counts[value] = (counts[value] ?? 0) + 1; }
    return { type, logType, exists: !!schema, consoleExpirationDays: schema?.expirationDays ?? null, sentExpirationDays: retention, count: list.length, truncated: !!truncated[type], latest: list[0]?.inDate ?? null, counts, issues };
  });
  // 아무 종류도 기간 안에 없으면 실패: 전송이나 조회가 끊겨도 통과로 보이지 않게 한다.
  const empty = types.every(t => t.count === 0);
  return { ok: !empty && types.every(t => t.issues.length === 0), empty, types };
}

// 최근 sinceMinutes분 안의 행만 남긴다(콘솔은 최신순). 받은 수가 limit이고 가장 오래된 행도 기간 안이면 더 있을 수 있다(truncated).
export function recentRows(list, sinceMinutes, now = Date.now(), limit = Infinity) {
  const from = sinceMinutes ? now - sinceMinutes * 60_000 : -Infinity;
  const rows = list.filter(row => !(Date.parse(row.inDate) < from)); // 시각을 못 읽은 행은 남겨 검사에 보이게 한다
  return { rows, truncated: list.length >= limit && rows.length === list.length };
}

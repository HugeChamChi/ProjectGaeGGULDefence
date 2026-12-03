// DB-SCHEMA.md의 테이블 표를 읽어 콘솔 테이블 생성 요청과 비교에 쓴다. md가 유일한 기준이다.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const schemaFile = path.join(path.dirname(fileURLToPath(import.meta.url)), 'DB-SCHEMA.md');
const TYPES = ['int32', 'uint32', 'int64', 'uint64', 'float', 'bool', 'json', 'string', 'datetime', 'uuid'];

// "## 1. `economystate` — ..." 다음의 | # | 컬럼 | 타입 | Nullable | 기본값 | 설명 | 표.
export function parseSchemaMd(text) {
  const tables = [];
  let current = null;
  for (const line of text.split(/\r?\n/)) {
    const heading = line.match(/^##\s+\d+\.\s+`([a-z][a-z0-9_]*)`/);
    if (heading) { current = { name: heading[1], columns: [] }; tables.push(current); continue; }
    if (/^##\s/.test(line)) { current = null; continue; }
    if (!current) continue;
    const cells = line.split('|').slice(1, -1).map(c => c.trim());
    if (cells.length < 5 || !/^\d+$/.test(cells[0])) continue;
    const name = cells[1].replace(/🔑/g, '').replace(/`/g, '').trim();
    const type = cells[2].replace(/\*/g, '').trim();
    if (!TYPES.includes(type)) throw Error(`${current.name}.${name}: 알 수 없는 타입 ${type}`);
    const nullable = cells[3].includes('✅');
    if (!nullable && !cells[3].includes('❌')) throw Error(`${current.name}.${name}: Nullable 칸은 ✅ 또는 ❌여야 합니다.`);
    const raw = cells[4].replace(/`/g, '').trim();
    current.columns.push({ name, type, nullable, primary: cells[1].includes('🔑'), defaultValue: raw === '—' ? '' : raw });
  }
  for (const t of tables) {
    if (!t.columns.some(c => c.primary)) throw Error(`${t.name}: PK(🔑) 컬럼이 없습니다.`);
    if (new Set(t.columns.map(c => c.name)).size !== t.columns.length) throw Error(`${t.name}: 컬럼 이름이 중복됩니다.`);
  }
  return tables;
}

// DB는 프로젝트당 하나라 환경은 테이블 접두어로 나눈다. 펑션 DbTables.cs의 #if GGD_LIVE와 같은 규칙.
export const TABLE_PREFIX = { DEV: 'dev_', LIVE: 'live_' };

// env를 주면 md의 기본 이름에 환경 접두어를 붙인 이름(name)과 기본 이름(baseName)을 함께 돌려준다.
export function readSchema(env) {
  const tables = parseSchemaMd(fs.readFileSync(schemaFile, 'utf8'));
  if (!env) return tables;
  if (!TABLE_PREFIX[env]) throw Error('env는 DEV 또는 LIVE여야 합니다.');
  return tables.map(t => ({ ...t, baseName: t.name, name: TABLE_PREFIX[env] + t.name }));
}

// 콘솔 "테이블 생성하기" 화면이 보내는 본문과 같은 모양. 자유 테이블(type 2), 클라이언트 읽기·쓰기 전부 해제.
export function createPayload(table) {
  const off = { self: false, others: false };
  return {
    name: table.name, description: '', type: 2,
    column: table.columns.map(({ name, type, defaultValue, primary, nullable }) => ({ name, type, defaultValue, primary, nullable })),
    clientAccessPermission: { read: off, write: off }, client: false,
  };
}

// 콘솔 table/get 응답(schema.columns)과 md 표를 비교한다. 다른 점만 문자열로 돌려준다.
export function compareTable(expected, live) {
  const issues = [];
  if (Number(live.type) !== 2) issues.push(`테이블 유형 ${live.type} (자유 테이블 2여야 함)`);
  const perm = live.clientAccessPermission ?? {};
  if (['read', 'write'].some(k => perm[k]?.self || perm[k]?.others)) issues.push('클라이언트 접근 권한이 열려 있음');
  const liveCols = Object.values(live.schema?.columns ?? {});
  const byName = new Map(liveCols.map(c => [c.name, c]));
  for (const col of expected.columns) {
    const l = byName.get(col.name);
    if (!l) { issues.push(`${col.name}: 없음`); continue; }
    if (l.type !== col.type) issues.push(`${col.name}: 타입 ${l.type} → ${col.type}`);
    if (!!l.primary_key !== col.primary) issues.push(`${col.name}: PK ${!!l.primary_key} → ${col.primary}`);
    if (!l.not_null !== col.nullable) issues.push(`${col.name}: Nullable ${!l.not_null} → ${col.nullable}`);
    const liveDefault = String(l.default_value ?? '').replace(/^'(.*)'(::\w+)?$/, '$1');
    if (liveDefault !== col.defaultValue) issues.push(`${col.name}: 기본값 ${JSON.stringify(l.default_value ?? '')} → ${JSON.stringify(col.defaultValue)}`);
  }
  for (const l of liveCols) if (!expected.columns.some(c => c.name === l.name)) issues.push(`${l.name}: md에 없는 컬럼`);
  return issues;
}

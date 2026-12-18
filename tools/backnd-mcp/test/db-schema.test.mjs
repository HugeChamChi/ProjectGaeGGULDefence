import test from 'node:test';
import assert from 'node:assert/strict';
import { readSchema, parseSchemaMd, createPayload, compareTable, TABLE_PREFIX } from '../db-schema.mjs';

test('DB-SCHEMA.md 보호 테이블과 컬럼 수', () => {
  const schema = readSchema();
  assert.deepEqual(schema.map(t => [t.name, t.columns.length]), [['economystate', 20], ['iap_purchase', 12], ['economyoperation', 9], ['adminmail', 7]]);
  assert.deepEqual(schema[2].columns.find(c => c.name === 'expiresat'), { name: 'expiresat', type: 'int64', nullable: false, primary: false, defaultValue: '0' });
  const items = schema[0].columns.find(c => c.name === 'items');
  assert.deepEqual(items, { name: 'items', type: 'json', nullable: false, primary: false, defaultValue: '' });
  assert.deepEqual(schema[0].columns.find(c => c.name === 'owner'), { name: 'owner', type: 'string', nullable: false, primary: true, defaultValue: '' });
  assert.equal(schema[0].columns.find(c => c.name === 'dailyshopday').nullable, true);
  const mail = createPayload(readSchema('DEV').find(t => t.baseName === 'adminmail'));
  assert.equal(mail.name, 'dev_adminmail');
  assert.equal(mail.client, false);
  assert.deepEqual(mail.clientAccessPermission, { read: { self: false, others: false }, write: { self: false, others: false } });
  assert.deepEqual(mail.column.map(c => [c.name, c.type, c.primary, c.nullable]), [
    ['postid', 'string', true, false], ['owner', 'string', false, false], ['sentat', 'int64', false, false],
    ['expiresat', 'int64', false, false], ['title', 'string', false, false], ['content', 'string', false, true],
    ['rewards', 'string', false, false],
  ]);
});

test('생성 본문은 자유 테이블, 클라이언트 접근 해제', () => {
  const p = createPayload(readSchema()[2]);
  assert.equal(p.type, 2);
  assert.equal(p.client, false);
  assert.deepEqual(p.clientAccessPermission, { read: { self: false, others: false }, write: { self: false, others: false } });
  assert.deepEqual(p.column[0], { name: 'operation_key', type: 'string', defaultValue: '', primary: true, nullable: false });
});

test('PK 없는 표와 모르는 타입은 거절', () => {
  assert.throws(() => parseSchemaMd('## 1. `t` — x\n| 1 | `a` | string | ❌ | — | x |\n'), /PK/);
  assert.throws(() => parseSchemaMd('## 1. `t` — x\n| 1 | `a` 🔑 | text | ❌ | — | x |\n'), /타입/);
});

test('콘솔 스키마 비교', () => {
  const t = { name: 't', columns: [
    { name: 'k', type: 'string', nullable: false, primary: true, defaultValue: '' },
    { name: 'n', type: 'int32', nullable: false, primary: false, defaultValue: '0' },
    { name: 'd', type: 'string', nullable: true, primary: false, defaultValue: '' },
  ] };
  const live = cols => ({ type: 2, clientAccessPermission: { read: { self: false, others: false }, write: { self: false, others: false } }, schema: { columns: cols } });
  const ok = { k: { name: 'k', type: 'string', primary_key: true, not_null: true }, n: { name: 'n', type: 'int32', not_null: true, default_value: '0' }, d: { name: 'd', type: 'string', not_null: false } };
  assert.deepEqual(compareTable(t, live(ok)), []);
  assert.deepEqual(compareTable(t, live({ ...ok, d: { ...ok.d, not_null: true }, x: { name: 'x', type: 'bool' } })), ['d: Nullable false → true', 'x: md에 없는 컬럼']);
});

test('환경 접두어는 펑션 DbTables.cs와 같다', async () => {
  const fs = await import('node:fs');
  const cs = fs.readFileSync(new URL('../GgdGooglePurchase/DbTables.cs', import.meta.url), 'utf8');
  const [, live, dev] = cs.match(/#if GGD_LIVE\s+public const string Prefix = "([a-z_]+)";\s+#else\s+public const string Prefix = "([a-z_]+)";/);
  assert.deepEqual(TABLE_PREFIX, { DEV: dev, LIVE: live });
  const names = [...cs.matchAll(/= Prefix \+ "([a-z_]+)"/g)].map(m => m[1]).sort();
  assert.deepEqual(names, readSchema().map(t => t.name).sort());
  assert.deepEqual(readSchema('LIVE').map(t => t.name), ['live_economystate', 'live_iap_purchase', 'live_economyoperation', 'live_adminmail']);
});

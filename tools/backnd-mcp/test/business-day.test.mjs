import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../../', import.meta.url));

function sources(dir, out = []) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) sources(full, out);
    else if (entry.name.endsWith('.cs')) out.push(full);
  }
  return out;
}

test('the KST 05:00 business day is computed only in BusinessDay', () => {
  // 서버 Attendance.Day와 다르게 고치면 상점·출석·미션·요청 ID가 서로 다른 날을 보게 된다. 같은 계산을 다시 만들지 않는다.
  // 설정 값으로 받는 곳(AttendanceConfig의 UtcOffsetHours·ResetHour, EventDataRuntime의 resetHourKst)은 제외한다.
  const copies = /AddHours\(\s*9\s*-|FromHours\(\s*9\s*\)\)\s*\.AddHours\(\s*-\s*(?:DailyManager|BusinessDay)|\.AddHours\(\s*-?4\s*\)|DailyManager\.ResetHourKst/;
  const found = ['Assets/WorkSpace', 'Assets/Tests'].flatMap(dir => sources(path.join(root, dir)))
    .filter(file => !file.endsWith(`${path.sep}BusinessDay.cs`) && copies.test(fs.readFileSync(file, 'utf8')))
    .map(file => path.relative(root, file));
  assert.deepEqual(found, []);
});

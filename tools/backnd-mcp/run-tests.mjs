#!/usr/bin/env node
// 백엔드 테스트 단위 실행기. 단위마다 별도 프로세스로 실행하고, 실패해도 나머지를 계속 돌린 뒤 결과를 모은다.
//   node tools/backnd-mcp/run-tests.mjs                 전체
//   node tools/backnd-mcp/run-tests.mjs --list          단위 목록
//   node tools/backnd-mcp/run-tests.mjs --only cs:economy,node:   이름 또는 접두어(쉼표 구분)
//   --out <디렉터리>  결과 위치(기본 outputs/backend-tests/latest). 실행마다 비우므로 outputs/backend-tests/ 아래 폴더만 받는다.
// 종료 코드: 0 전부 통과, 1 실패 있음, 2 사용법 오류. SKIP(실행 환경 없음)은 실패로 세지 않는다. 집계는 summary.json의 totals.
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '../..');
const testDir = path.join(here, 'test');
const checksProject = path.join(testDir, 'GooglePurchaseChecks.csproj');
const checksDll = path.join(testDir, 'bin', 'Debug', 'net8.0', 'GooglePurchaseChecks.dll');
const routeProject = path.join(testDir, 'RouteCompile.csproj');
const bridgeProject = path.join(testDir, 'BridgeCompile.csproj');
const resultsRoot = path.join(root, 'outputs', 'backend-tests');
const unitTimeoutMs = 10 * 60 * 1000;
const listTimeoutMs = 60 * 1000;

/** 인자 해석. 모르는 옵션, 값 없는 옵션, 결과 폴더가 아닌 --out은 error로 돌려준다(종료 코드 2). */
export function parseArgs(argv) {
  const options = { list: false, only: undefined, out: path.join(resultsRoot, 'latest') };
  for (let i = 0; i < argv.length; i++) {
    const flag = argv[i];
    if (flag === '--list') { options.list = true; continue; }
    if (flag !== '--only' && flag !== '--out') return { error: `Unknown option: ${flag}` };
    const value = argv[++i];
    if (!value || value.startsWith('--')) return { error: `${flag} needs a value.` };
    if (flag === '--only') {
      options.only = value.split(',').map(token => token.trim()).filter(Boolean);
      if (options.only.length === 0) return { error: '--only needs unit names. Use --list.' };
    } else {
      // 실행마다 통째로 지우는 폴더다. 결과 폴더 바깥이면 소스나 다른 산출물을 지울 수 있다.
      options.out = path.resolve(root, value);
      const relative = path.relative(resultsRoot, options.out);
      if (!relative || relative.startsWith('..') || path.isAbsolute(relative))
        return { error: '--out must be a folder under outputs/backend-tests/.' };
    }
  }
  return { options };
}

/** 이름이 토큰과 같거나 토큰으로 시작하는 단위. catchAll 단위(목록을 못 얻은 묶음)는 그 접두어의 토큰을 모두 받는다.
 * 아무 단위에도 맞지 않는 토큰은 unknown으로 돌려준다. */
export function selectUnits(units, tokens) {
  if (!tokens || tokens.length === 0) return { selected: units, unknown: [] };
  const matches = (unit, token) => unit.name.startsWith(token) || (unit.catchAll !== undefined && token.startsWith(unit.catchAll));
  const unknown = tokens.filter(token => !units.some(unit => matches(unit, token)));
  const selected = units.filter(unit => tokens.some(token => matches(unit, token)));
  return { selected, unknown };
}

/** C# 검사 출력: 묶음의 "PASS n ..."/"... passed: n" 합계와 실행기의 [FAIL] 사유. */
export function parseChecksOutput(output) {
  let checks = 0;
  for (const match of output.matchAll(/^PASS (\d+) /gm)) checks += Number(match[1]);
  for (const match of output.matchAll(/checks passed: (\d+)/g)) checks += Number(match[1]);
  const failure = output.match(/^\[FAIL\] [^:]+: (.+)$/m)?.[1];
  return { checks, failure };
}

/** node --test TAP 출력: 통과·실패·건너뜀 수와 실패한 테스트 이름. */
export function parseTapOutput(output) {
  const pass = Number(output.match(/^# pass (\d+)/m)?.[1] ?? 0);
  const fail = Number(output.match(/^# fail (\d+)/m)?.[1] ?? 0);
  const skipped = Number(output.match(/^# skipped (\d+)/m)?.[1] ?? 0);
  const failures = [...output.matchAll(/^\s*not ok \d+ - (.+)$/gm)].map(match => match[1].trim());
  return { pass, fail, skipped, failures };
}

/** 통과한 검사가 하나도 없으면 PASS가 아니다: 전부 건너뛰었으면 SKIP, 아무것도 안 돌았으면 FAIL. */
export function judgeTap(code, { pass, fail, skipped }) {
  if (code !== 0 || fail > 0) return 'FAIL';
  return pass > 0 ? 'PASS' : skipped > 0 ? 'SKIP' : 'FAIL';
}

/** 실패한 명령 출력에서 원인으로 보이는 줄. 실행기 메시지(제한 시간·실행 불가)가 먼저고, 못 찾으면 마지막 줄. */
export function firstErrorLine(output) {
  const lines = output.split(/\r?\n/).map(line => line.trim()).filter(Boolean);
  return lines.find(line => line.startsWith('[runner] '))
    ?? lines.find(line => /error|exception|fail|not ok|mismatch/i.test(line) && !/^# fail 0$/.test(line))
    ?? lines.at(-1) ?? '';
}

// 손자 프로세스까지 끝낸다. 직접 자식만 끝내면 손자가 출력 파이프를 잡고 있어 close가 오지 않는다.
function killTree(child) {
  if (process.platform === 'win32') spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { windowsHide: true, timeout: 10_000 });
  else child.kill('SIGKILL');
}

export function run(command, args, { cwd = here, timeoutMs = unitTimeoutMs } = {}) {
  return new Promise(resolve => {
    const started = Date.now();
    const child = spawn(command, args, { cwd, windowsHide: true, env: { ...process.env, DOTNET_CLI_UI_LANGUAGE: 'en' } });
    let output = '', timedOut = false, forced;
    // 청크 경계에서 한글이 깨지지 않게 스트림이 UTF-8을 이어 붙인다.
    child.stdout.setEncoding('utf8').on('data', chunk => { output += chunk; });
    child.stderr.setEncoding('utf8').on('data', chunk => { output += chunk; });
    const finish = code => {
      clearTimeout(timer);
      clearTimeout(forced);
      resolve({ code: timedOut ? 1 : code ?? 1, output, seconds: (Date.now() - started) / 1000 });
    };
    const timer = setTimeout(() => {
      timedOut = true;
      output += `\n[runner] timeout after ${timeoutMs / 1000}s\n`;
      killTree(child);
      forced = setTimeout(() => { child.stdout.destroy(); child.stderr.destroy(); finish(1); }, 5_000);
    }, timeoutMs);
    child.on('error', error => { output += `\n[runner] ${error.message}\n`; });
    child.on('close', finish);
  });
}

// Unity가 마지막으로 컴파일할 때 남긴 Assembly-CSharp.rsp와 현재 Assembly-CSharp.csproj 소스 목록으로
// Unity 내장 컴파일러를 돌린다. 에디터를 열지 않고 클라이언트 컴파일 오류를 잡는 용도다(실행 검증 아님).
// 다른 asmdef의 참조 DLL은 마지막 Unity 빌드 시점이라 그 뒤 바뀐 API 불일치는 잡지 못한다.
function findUnityResponse(kind) {
  const artifacts = path.join(root, 'Library', 'Bee', 'artifacts');
  if (!existsSync(artifacts)) return null;
  const candidates = readdirSync(artifacts)
    .map(dir => path.join(artifacts, dir, 'Assembly-CSharp.rsp'))
    .filter(file => existsSync(file))
    .map(file => ({ file, text: readFileSync(file, 'utf8'), time: statSync(file).mtimeMs }))
    .filter(({ text }) => kind === 'editor'
      ? /^-define:UNITY_EDITOR$/m.test(text)
      : /^-define:GGD_SERVER_ECONOMY$/m.test(text) && /^-define:UNITY_ANDROID$/m.test(text) && !/^-define:UNITY_EDITOR$/m.test(text))
    .sort((a, b) => b.time - a.time);
  return candidates[0] ?? null;
}

/** Assembly-CSharp에 들어가는 소스. csproj는 Unity를 열 때만 갱신되므로 그 뒤 추가한 파일을 찾는 데 쓴다.
 * Editor 폴더, asmdef·asmref가 있는 폴더 아래, 먼저 컴파일되는 최상위 폴더, Unity가 무시하는 폴더는 뺀다. */
export function assemblyCSharpSources(assets, prefix = 'Assets') {
  const firstPass = new Set(['Plugins', 'Standard Assets', 'Pro Standard Assets']);
  const found = [];
  const walk = (dir, relative, top) => {
    const entries = readdirSync(dir, { withFileTypes: true });
    if (entries.some(entry => /\.(asmdef|asmref)$/i.test(entry.name))) return;
    for (const entry of entries) {
      if (entry.name.startsWith('.') || entry.name.endsWith('~')) continue;
      if (entry.isDirectory()) {
        if (entry.name !== 'Editor' && !(top && firstPass.has(entry.name))) walk(path.join(dir, entry.name), `${relative}/${entry.name}`, false);
      } else if (entry.name.endsWith('.cs')) found.push(`${relative}/${entry.name}`);
    }
  };
  walk(assets, prefix, true);
  return found;
}

async function runUnityCompile(kind, out) {
  const response = findUnityResponse(kind);
  const csproj = path.join(root, 'Assembly-CSharp.csproj');
  if (!response || !existsSync(csproj)) return { status: 'SKIP', detail: 'Unity 컴파일 기록(Library/Bee) 또는 Assembly-CSharp.csproj 없음' };
  const editorData = response.text.match(/-r:"([^"]+?\/Editor\/Data)\//)?.[1];
  const dotnet = editorData && path.join(editorData, 'NetCoreRuntime', process.platform === 'win32' ? 'dotnet.exe' : 'dotnet');
  const csc = editorData && path.join(editorData, 'DotNetSdkRoslyn', 'csc.dll');
  if (!dotnet || !existsSync(dotnet) || !existsSync(csc)) return { status: 'SKIP', detail: 'Unity 설치의 컴파일러를 찾지 못함' };
  const work = path.join(out, `unity-${kind}`);
  mkdirSync(work, { recursive: true });
  const options = response.text.split(/\r?\n/).filter(line => line && !/^"(Assets|Packages)\//.test(line)
    && !line.startsWith('-refout:') && !line.startsWith('/additionalfile:'))
    .map(line => line.startsWith('-out:') ? `-out:"${path.join(work, 'Assembly-CSharp.dll').replaceAll('\\', '/')}"` : line);
  const sources = [...readFileSync(csproj, 'utf8').matchAll(/<Compile Include="([^"]+)"/g)]
    .map(match => match[1].replaceAll('\\', '/')).filter(file => existsSync(path.join(root, file)));
  const known = new Set(sources.map(file => file.toLowerCase()));
  const added = assemblyCSharpSources(path.join(root, 'Assets')).filter(file => !known.has(file.toLowerCase()));
  sources.push(...added);
  const rsp = path.join(work, 'Assembly-CSharp.rsp');
  writeFileSync(rsp, [...options, ...sources.map(file => `"${file}"`)].join('\n') + '\n');
  const result = await run(dotnet, ['exec', csc, '-noconfig', `@${rsp}`], { cwd: root });
  const errors = [...result.output.matchAll(/error CS\d+/g)].length;
  return {
    status: result.code === 0 ? 'PASS' : 'FAIL', output: result.output, seconds: result.seconds,
    detail: result.code === 0
      ? `소스 ${sources.length}개${added.length ? `(csproj에 없는 새 파일 ${added.length}개 포함)` : ''}, 참조는 ${new Date(response.time).toISOString().slice(0, 10)} Unity 빌드 기준`
      : `오류 ${errors}개: ${firstErrorLine(result.output)}`
  };
}

let buildResult;
async function buildChecks(out) {
  buildResult ??= await run('dotnet', ['build', checksProject, '--nologo', '-v', 'quiet']);
  if (out) writeFileSync(path.join(out, '_build-checks.log'), buildResult.output);
  return buildResult;
}

async function runChecksUnit(name) {
  const build = await buildChecks();
  if (build.code !== 0) return { status: 'FAIL', output: build.output, detail: 'GooglePurchaseChecks 빌드 실패: ' + firstErrorLine(build.output) };
  const result = await run('dotnet', [checksDll, '--only', name]);
  const parsed = parseChecksOutput(result.output);
  return {
    status: result.code === 0 ? 'PASS' : 'FAIL', output: result.output, seconds: result.seconds, checks: parsed.checks || undefined,
    detail: result.code === 0 ? '' : parsed.failure ?? firstErrorLine(result.output)
  };
}

async function runNodeUnit(file) {
  const result = await run(process.execPath, ['--test', '--test-reporter=tap', file]);
  const parsed = parseTapOutput(result.output);
  const status = judgeTap(result.code, parsed);
  return {
    status, output: result.output, seconds: result.seconds, checks: parsed.pass,
    detail: parsed.failures.join('; ') || (status === 'PASS' ? '' : status === 'SKIP' ? `검사 ${parsed.skipped}건 모두 건너뜀`
      : result.code === 0 ? '실행된 검사 없음' : firstErrorLine(result.output))
  };
}

async function runCommandUnit(command, args) {
  const result = await run(command, args);
  return {
    status: result.code === 0 ? 'PASS' : 'FAIL', output: result.output, seconds: result.seconds,
    checks: [...result.output.matchAll(/^PASS /gm)].length || undefined,
    detail: result.code === 0 ? '' : firstErrorLine(result.output)
  };
}

/** C# 단위 목록. 빌드나 목록 조회가 실패하면 빠뜨리지 않고 cs: 토큰을 모두 받는 FAIL 단위 하나로 남긴다. */
export function checksUnits(build, listed, runUnit) {
  const broken = (name, summary, result) => [{ name, summary, catchAll: 'cs:',
    run: async () => ({ status: 'FAIL', output: result.output, detail: summary + ' 실패: ' + (firstErrorLine(result.output) || '출력 없음') }) }];
  if (build.code !== 0) return broken('cs:build', '뒤끝 펑션 검사 빌드', build);
  const rows = listed.output.split(/\r?\n/).map(line => line.split('\t')).filter(row => row.length === 2 && row[0]);
  if (listed.code !== 0 || rows.length === 0) return broken('cs:list', '뒤끝 펑션 검사 목록 조회', listed);
  return rows.map(([name, summary]) => ({ name: 'cs:' + name, summary, run: () => runUnit(name) }));
}

async function discoverUnits() {
  const build = await buildChecks();
  const listed = build.code === 0 ? await run('dotnet', [checksDll, '--list'], { timeoutMs: listTimeoutMs }) : null;
  const units = checksUnits(build, listed, runChecksUnit);
  for (const file of readdirSync(testDir).filter(file => file.endsWith('.test.mjs')).sort())
    units.push({ name: 'node:' + file.replace(/\.test\.mjs$/, ''), summary: `backnd-mcp 도구 ${file}`, run: () => runNodeUnit(path.join('test', file)) });
  // 서버 배포 검사(cs:,node:)에는 들어가지 않는다. 화면 문구 문제로 펑션 배포가 막히면 안 된다.
  units.push({ name: 'client:localization', summary: '화면 문구 키·번역표·코드에 박힌 한글', run: () => runNodeUnit('../localization/localization.test.mjs') });
  for (const [name, symbols, environment] of [['route:editor', 'UNITY_EDITOR', 'DEV'], ['route:development', 'DEVELOPMENT_BUILD', 'DEV'], ['route:release', '', 'LIVE']])
    units.push({
      name, summary: `UnitBalanceChartRoute ${symbols || '출시 빌드'} → ${environment}`,
      run: () => runCommandUnit('dotnet', ['run', '--project', routeProject, ...(symbols ? [`-p:RouteSymbols=${symbols}`] : []), '--', environment])
    });
  units.push({ name: 'build:chart-reader-bridge', summary: '차트 조회 브리지(backend-chart-reader.cs) 컴파일', run: () => runCommandUnit('dotnet', ['build', bridgeProject, '--nologo', '-v', 'quiet']) });
  units.push({ name: 'unity:economy-android', summary: 'Assembly-CSharp 컴파일(서버 경제 Android 정의)', run: out => runUnityCompile('economy', out) });
  units.push({ name: 'unity:editor', summary: 'Assembly-CSharp 컴파일(에디터 정의)', run: out => runUnityCompile('editor', out) });
  return units;
}

function gitState() {
  const head = spawnSync('git', ['rev-parse', '--short', 'HEAD'], { cwd: root, encoding: 'utf8' }).stdout.trim();
  const dirty = spawnSync('git', ['status', '--porcelain'], { cwd: root, encoding: 'utf8' }).stdout.split(/\r?\n/).filter(Boolean).length;
  return `${head || 'unknown'}${dirty ? ` + 미커밋 ${dirty}개 파일` : ''}`;
}

function summaryMarkdown(results, startedAt, state) {
  const count = status => results.filter(result => result.status === status).length;
  const lines = [
    `# 백엔드 테스트 결과`, '',
    `- 시작: ${startedAt}`, `- 기준: ${state}`,
    `- 단위: 통과 ${count('PASS')}, 실패 ${count('FAIL')}, 건너뜀 ${count('SKIP')} (전체 ${results.length})`, '',
    '| 단위 | 결과 | 검사 수 | 초 | 내용 |', '|---|---|---|---|---|',
    ...results.map(result => `| ${result.name} | ${result.status} | ${result.checks ?? ''} | ${result.seconds?.toFixed(1) ?? ''} | ${(result.detail ?? '').replaceAll('|', '\\|')} |`),
    '', '단위별 출력은 같은 폴더의 `<단위>.log`.'
  ];
  return lines.join('\n') + '\n';
}

async function main(argv) {
  const { options, error } = parseArgs(argv);
  if (error) { console.error(error); return 2; }
  const out = options.out;
  const units = await discoverUnits();
  if (options.list) {
    for (const unit of units) console.log(`${unit.name.padEnd(28)} ${unit.summary}`);
    return units.some(unit => unit.catchAll) ? 1 : 0;
  }
  const { selected, unknown } = selectUnits(units, options.only);
  if (unknown.length > 0) { console.error(`Unknown unit: ${unknown.join(', ')}. Use --list.`); return 2; }

  rmSync(out, { recursive: true, force: true });
  mkdirSync(out, { recursive: true });
  if (buildResult) writeFileSync(path.join(out, '_build-checks.log'), buildResult.output);
  const startedAt = new Date().toISOString();
  const results = [];
  for (const unit of selected) {
    let result;
    try { result = await unit.run(out); }
    catch (error) { result = { status: 'FAIL', output: String(error?.stack ?? error), detail: String(error?.message ?? error) }; }
    result.name = unit.name;
    results.push(result);
    writeFileSync(path.join(out, unit.name.replace(/[:\\/]/g, '_') + '.log'), result.output ?? '');
    const checks = result.checks !== undefined ? ` ${result.checks} checks` : '';
    console.log(`${result.status.padEnd(4)} ${unit.name}${checks}${result.seconds !== undefined ? ` ${result.seconds.toFixed(1)}s` : ''}${result.detail ? ` — ${result.detail}` : ''}`);
  }
  const markdown = summaryMarkdown(results, startedAt, gitState());
  writeFileSync(path.join(out, 'summary.md'), markdown);
  const count = status => results.filter(result => result.status === status).length;
  const totals = { passed: count('PASS'), failed: count('FAIL'), skipped: count('SKIP'), units: results.length };
  const exitCode = totals.failed === 0 ? 0 : 1;
  writeFileSync(path.join(out, 'summary.json'), JSON.stringify({ startedAt, exitCode, totals, results: results.map(({ output, ...rest }) => rest) }, null, 2));
  console.log(`\n통과 ${totals.passed}, 실패 ${totals.failed}, 건너뜀 ${totals.skipped} (전체 ${totals.units}). 결과: ${path.relative(root, path.join(out, 'summary.md'))}`);
  return exitCode;
}

if (process.argv[1] && pathToFileURL(path.resolve(process.argv[1])).href === import.meta.url)
  main(process.argv.slice(2)).then(code => { process.exitCode = code; }, error => { console.error(error); process.exitCode = 2; });

import fs from 'node:fs';
import path from 'node:path';
import { createHash, createPublicKey } from 'node:crypto';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { projectRoot } from './balance.mjs';
import { readSchema } from './db-schema.mjs';

const exec = promisify(execFile);
const project = path.join(projectRoot, 'tools/backnd-mcp/GgdGooglePurchase');
const runtimePath = environment => path.join(project, `purchase-runtime.${environment}.local.json`);
let building = false;

/** 배포할 소스·설정의 식별값. 펑션 어셈블리에 넣고 status 응답의 build와 비교한다. 설정 값 자체는 드러나지 않는다. */
export function sourceBuildId(environment, directory = project) {
  const hash = createHash('sha256').update(environment);
  const sources = fs.readdirSync(directory).filter(name => /\.(cs|csproj)$/.test(name) || name === 'backend-sdk.json').sort();
  for (const file of [...sources.map(name => path.join(directory, name)), path.join(directory, `purchase-runtime.${environment}.local.json`),
    path.join(directory, `google-play-refund.${environment}.local.json`), path.join(projectRoot, 'Assets/Resources/IAPProductCatalog.json')])
    hash.update('\0' + path.basename(file) + '\0').update(fs.existsSync(file) ? fs.readFileSync(file) : '');
  return hash.digest('hex').slice(0, 16);
}

/** 업로드 명령의 성공·실패와 원격 식별값으로 실제 반영 여부를 판정한다. 확인하지 못하면 성공으로 보지 않는다. */
export function deployOutcome(expected, remote) {
  return remote === expected ? 'deployed' : remote === null ? 'unknown' : 'not_deployed';
}

// DEV와 LIVE는 같은 뒤끝 프로젝트(테이블 dev_/live_ 접두어)라 같은 인증 프로필에 펑션 이름으로 나눈다(2026-12-04 결정).
// 원장 보존 2단계 전환일 C(런타임 economyV1Until). 서버 RequestId.TryParseSwitch와 같은 규칙: 오프셋을 적은 ISO 시각만, 없는 날짜는 거절.
export function economySwitchDate(value) {
  const m = typeof value === 'string' && /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})(?::(\d{2}))?(?:Z|([+-])(\d{2}):(\d{2}))$/.exec(value);
  if (!m) return null;
  const [y, mo, d, h, mi, s = 0, , oh = 0, om = 0] = m.slice(1).map(v => (v === '+' || v === '-' ? v : v && +v));
  const wall = new Date(Date.UTC(y, mo - 1, d, h, mi, s));
  if (y < 2026 || y >= 9000 || oh * 60 + om > 14 * 60 || om > 59 || wall.getUTCMonth() !== mo - 1 || wall.getUTCDate() !== d || wall.getUTCHours() !== h || wall.getUTCMinutes() !== mi) return null;
  return new Date(wall.getTime() - (m[7] === '-' ? -1 : 1) * (oh * 60 + om) * 60_000);
}

export const functionTarget = environment => ({
  profile: 'ggd-dev',
  name: environment === 'LIVE' ? 'GgdGooglePurchaseLive' : 'GgdGooglePurchase'
});

export function backendCommand() {
  const installed = process.env.LOCALAPPDATA
    && path.join(process.env.LOCALAPPDATA, 'AFI/Function/bin/backend.exe');
  return installed && fs.existsSync(installed) ? installed : 'backend';
}

async function backend(args, environment = '', input = null) {
  const command = backendCommand();
  let stdout;
  try {
    const call = exec(command, [...args, '--json', '--non-interactive'], {
      cwd: projectRoot, windowsHide: true, timeout: 240_000,
      env: { ...process.env, GGD_PURCHASE_ENVIRONMENT: environment, GGD_FUNCTION_BUILD: environment ? sourceBuildId(environment) : '' },
    });
    if (input !== null) call.child.stdin.end(input);
    ({ stdout } = await call);
  } catch (error) {
    if (error.code === 'ENOENT') throw new Error('BACKEND_CLI_MISSING: Install the official BACKND Function CLI.');
    if (!error.stdout) throw new Error('BACKEND_CLI_FAILED: Check the command in the local terminal.');
    stdout = error.stdout;
  }
  // Some CLI versions prepend a Target line even in JSON mode.
  const json = stdout.slice(stdout.indexOf('{'));
  let result;
  try { result = JSON.parse(json); }
  catch { throw new Error('BACKEND_CLI_RESPONSE: Could not read the CLI result.'); }
  if (!result.ok) {
    const code = result.error?.code ?? '';
    if (code === 'AUTH_REQUIRED' || code === 'AUTH_SESSION_EXPIRED')
      throw new Error(`${code}: Configure the named profile in a local terminal with backend config --profile <profile>.`);
    throw new Error(`BACKEND_CLI_FAILED: ${/^[A-Z_]+$/.test(code) ? code : 'UNKNOWN'}`);
  }
  return result.data;
}

export async function functionSetup(environment) {
  const target = functionTarget(environment);
  const doctor = await backend(['doctor']);
  const setupCommand = `backend config --profile ${target.profile}`;
  const runtimeFile = runtimePath(environment);
  const runtime = fs.existsSync(runtimeFile) ? JSON.parse(fs.readFileSync(runtimeFile, 'utf8')) : null;
  const runtimeConfigured = runtime?.environment === environment
    && Boolean(runtime.databaseId && runtime.googlePlayPublicKey && runtime.qaPurchasesFromUtc);
  const result = { ...target, setupCommand, runtimeConfigured, cliVersion: doctor.version, dotnetReady: doctor.dotnet?.ready === true };
  try {
    const configuration = await backend(['config', 'show', '--profile', target.profile]);
    return { ...result, deployConfigured: configuration.deployConfigured === true,
      sdkIdentityConfigured: configuration.sdkIdentityConfigured === true,
      sdkSessionConfigured: configuration.sdkSessionConfigured === true };
  } catch (error) {
    if (!error.message.startsWith('AUTH_REQUIRED:')) throw error;
    return { ...result, deployConfigured: false, sdkIdentityConfigured: false, sdkSessionConfigured: false };
  }
}

export function configureFunction(environment, databaseId, googlePlayPublicKey, testAccountInDate = '') {
  if (building) throw new Error('FUNCTION_BUILD_BUSY: Wait for the current function build or deployment.');
  if (!['DEV', 'LIVE'].includes(environment) || !/^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/i.test(databaseId))
    throw new Error('FUNCTION_SETTINGS_INVALID: Select DEV or LIVE and provide a valid database UUID.');
  testAccountInDate = testAccountInDate.trim();
  googlePlayPublicKey = googlePlayPublicKey.replace(/\s/g, '');
  try {
    const der = Buffer.from(googlePlayPublicKey, 'base64');
    const key = createPublicKey({ key: der, format: 'der', type: 'spki' });
    if (key.asymmetricKeyType !== 'rsa' || key.asymmetricKeyDetails.modulusLength < 2048
        || key.export({ format: 'der', type: 'spki' }).toString('base64') !== googlePlayPublicKey)
      throw new Error();
  } catch {
    throw new Error('FUNCTION_SETTINGS_INVALID: Provide the base64 Google Play Billing RSA public key.');
  }
  const file = runtimePath(environment);
  const previous = fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, 'utf8')) : null;
  const qaPurchasesFromUtc = previous?.databaseId === databaseId && previous.testAccountInDate === testAccountInDate
    && previous.qaPurchasesFromUtc ? previous.qaPurchasesFromUtc : new Date().toISOString();
  // Keep hand-set keys (attendanceRewards, battleMaxBossProgress, battleMaxRound, economyV1Until); dropping them disables those server paths.
  fs.writeFileSync(file, JSON.stringify({ ...previous, environment, databaseId, googlePlayPublicKey, testAccountInDate, qaPurchasesFromUtc }) + '\n');
  return { environment, configured: true,
    tables: readSchema(environment).map(t => t.name) };
}

export async function functionList(environment) {
  const { profile } = functionTarget(environment);
  const result = await backend(['list', '--profile', profile]);
  return { profile, functions: result.functions };
}

async function withBuild(run) {
  if (building) throw new Error('FUNCTION_BUILD_BUSY: Wait for the current function build or deployment.');
  building = true;
  try { return await run(); }
  finally { building = false; }
}

async function ensureSdk() {
  const manifest = JSON.parse(fs.readFileSync(path.join(project, 'backend-sdk.json'), 'utf8'));
  const entries = Object.entries(manifest.files);
  const destination = path.join(project, 'dll');
  const hash = file => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
  const missing = [];
  for (const [name, expected] of entries) {
    const file = path.join(destination, name);
    if (!fs.existsSync(file)) missing.push(name);
    else if (hash(file) !== expected) throw new Error('FUNCTION_SDK_MISMATCH: The local SDK does not match the pinned snapshot.');
  }
  if (missing.length === 0) return;

  const cache = path.join(project, '.backend');
  fs.mkdirSync(cache, { recursive: true });
  const staging = fs.mkdtempSync(path.join(cache, 'sdk-bootstrap-'));
  try {
    await backend(['new', 'GgdSdkBootstrap', '--output', staging, '--template', 'empty']);
    const source = path.join(staging, 'GgdSdkBootstrap', 'dll');
    for (const [name, expected] of entries)
      if (hash(path.join(source, name)) !== expected)
        throw new Error('FUNCTION_SDK_MISMATCH: Install the CLI that provides the pinned SDK snapshot.');
    fs.mkdirSync(destination, { recursive: true });
    for (const name of missing) fs.copyFileSync(path.join(source, name), path.join(destination, name), fs.constants.COPYFILE_EXCL);
  } finally {
    if (path.dirname(fs.realpathSync(staging)) === fs.realpathSync(cache))
      fs.rmSync(staging, { recursive: true, force: true });
  }
}

export const functionBuild = environment => withBuild(async () => {
  await ensureSdk();
  await backend(['build', '--project', project], environment);
  return { built: true, project, environment };
});

/** 테스트 계정(backend config 세션)으로 원격 펑션을 한 번 부르고 응답 JSON을 돌려준다. 실패하면 예외. */
export async function invokeFunction(environment, payload) {
  const { profile, name } = functionTarget(environment);
  const data = await backend(['invoke', name, '--project', project, '--profile', profile, '--data', '-', '--yes'], '',
    JSON.stringify(payload));
  return JSON.parse(data.functionResult);
}

/** 지금 원격 펑션이 답하는 식별값. 응답이 없으면 null, 식별값이 없는 이전 빌드면 "". */
export async function remoteBuildId(environment) {
  try {
    const reply = await invokeFunction(environment, { operation: 'status', receiptVersion: 2 });
    return reply.status === 'ready' ? reply.build ?? '' : null;
  } catch { return null; }
}

export async function functionDeployment(environment, confirm) {
  const { profile, name } = functionTarget(environment);
  const args = ['deploy', name, '--project', project, '--profile', profile];
  if (!confirm) {
    const plan = await backend([...args, '--dry-run']);
    return { dryRun: true, profile, function: name, buildRequired: plan.buildRequired === true, consoleSession: plan.consoleSession };
  }
  return withBuild(async () => {
    const result = await functionSetup(environment);
    if (!result.deployConfigured) throw new Error(`AUTH_REQUIRED: ${result.setupCommand}`);
    if (!result.runtimeConfigured) throw new Error('FUNCTION_SETTINGS_REQUIRED: Configure the receipt verification runtime for the selected environment.');
    await ensureSdk();
    await backend([...args, '--yes'], environment);
    return { deployed: true, profile, function: name };
  });
}

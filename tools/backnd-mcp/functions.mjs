import fs from 'node:fs';
import path from 'node:path';
import { createHash, createPublicKey } from 'node:crypto';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { projectRoot } from './balance.mjs';

const exec = promisify(execFile);
const project = path.join(projectRoot, 'tools/backnd-mcp/GgdGooglePurchase');
const runtimePath = environment => path.join(project, `purchase-runtime.${environment}.local.json`);
let building = false;

export const functionTarget = environment => ({
  profile: environment === 'LIVE' ? 'ggd-live' : 'ggd-dev',
  name: 'GgdGooglePurchase'
});

async function backend(args, environment = '') {
  const installed = process.env.LOCALAPPDATA
    && path.join(process.env.LOCALAPPDATA, 'AFI/Function/bin/backend.exe');
  const command = installed && fs.existsSync(installed) ? installed : 'backend';
  let stdout;
  try {
    ({ stdout } = await exec(command, [...args, '--json', '--non-interactive'], {
      cwd: projectRoot, windowsHide: true, timeout: 240_000,
      env: { ...process.env, GGD_PURCHASE_ENVIRONMENT: environment },
    }));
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
  const runtimeConfigured = runtime?.environment === environment && Boolean(runtime.databaseId && runtime.googlePlayPublicKey
    && (environment !== 'DEV' || (runtime.testAccountInDate && runtime.qaPurchasesFromUtc)));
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
  if (environment === 'DEV' && !testAccountInDate)
    throw new Error('FUNCTION_SETTINGS_INVALID: Provide the designated DEV BACKND user inDate.');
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
  fs.writeFileSync(file, JSON.stringify({ environment, databaseId, googlePlayPublicKey, testAccountInDate, qaPurchasesFromUtc }) + '\n');
  return { environment, configured: true,
    tables: ['EconomyState', 'EconomyOperation', 'GooglePurchaseVerification', 'GooglePurchaseGrant'] };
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

export async function functionDeployment(environment, confirm) {
  const { profile, name } = functionTarget(environment);
  const args = ['deploy', name, '--project', project, '--profile', profile];
  if (!confirm) {
    const plan = await backend([...args, '--dry-run']);
    return { dryRun: true, profile, function: name, buildRequired: plan.buildRequired === true };
  }
  if (environment === 'LIVE') throw new Error('FUNCTION_LIVE_BLOCKED: The protected economy release checks have not passed.');
  return withBuild(async () => {
    const result = await functionSetup(environment);
    if (!result.deployConfigured) throw new Error(`AUTH_REQUIRED: ${result.setupCommand}`);
    if (!result.runtimeConfigured) throw new Error('FUNCTION_SETTINGS_REQUIRED: Configure the receipt verification runtime for the selected environment.');
    await ensureSdk();
    await backend([...args, '--yes'], environment);
    return { deployed: true, profile, function: name };
  });
}

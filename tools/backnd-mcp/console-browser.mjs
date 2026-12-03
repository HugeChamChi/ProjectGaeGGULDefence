// 뒤끝 콘솔용 브라우저. 로그인 세션은 PC 로컬 프로필에만 남는다(저장소 밖).
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';

export const projectRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
export const profileDir = path.join(process.env.LOCALAPPDATA ?? os.homedir(), 'GGD', 'backnd-console-profile');

export async function openConsole({ headless = false } = {}) {
  fs.mkdirSync(profileDir, { recursive: true });
  return chromium.launchPersistentContext(profileDir, {
    channel: 'chrome', headless, viewport: null, acceptDownloads: false,
  });
}

export const CONSOLE = 'https://console.thebackend.io';
export const API = 'https://consoleapi.thebackend.io';
export const PROJECT_NAME = 'GaeGGULDefence';

export class Fail extends Error { constructor(code, message, extra) { super(message); this.code = code; this.extra = extra; } }

// 콘솔 페이지의 로그인 쿠키로 콘솔 API를 호출한다. 토큰은 브라우저 밖으로 나오지 않는다.
export const api = (page, method, apiPath, body) => page.evaluate(async ([base, m, p, b]) => {
  const auth = decodeURIComponent((document.cookie.match(/(?:^|; )authorization=([^;]*)/) || [])[1] || '');
  const headers = b === undefined ? { Authorization: auth } : { Authorization: auth, 'Content-Type': 'application/json' };
  const r = await fetch(base + p, { method: m, headers, body: b === undefined ? undefined : JSON.stringify(b), signal: AbortSignal.timeout(30_000) });
  const text = await r.text();
  return { status: r.status, body: text };
}, [API, method, apiPath, body]);

export async function apiJson(page, method, apiPath, body) {
  const r = await api(page, method, apiPath, body);
  if (r.status < 200 || r.status >= 300) throw new Fail('API_ERROR', `${method} ${apiPath.replace(/^\/[0-9a-f]{40,}/, '/{project}')} → ${r.status} ${r.body.slice(0, 300)}`);
  return r.body ? JSON.parse(r.body) : null;
}

// 콘솔을 열고 GaeGGULDefence 프로젝트 페이지까지 간다. 로그인이 풀려 있으면 LOGIN_REQUIRED.
export async function openProject({ headless }) {
  const context = await openConsole({ headless });
  try {
    const page = context.pages()[0] ?? await context.newPage();
    await page.goto(CONSOLE + '/ko/');
    await page.waitForURL(u => /\/project\/[0-9a-f]+|\/login/.test(u.pathname), { timeout: 30_000 }).catch(() => {});
    if (!/\/project\/[0-9a-f]+/.test(new URL(page.url()).pathname)) throw new Fail('LOGIN_REQUIRED', '뒤끝 콘솔 로그인이 필요합니다. `chart-upload.mjs login`을 실행하세요.');
    const projectId = await findProjectId(page);
    return { context, page, projectId };
  } catch (e) { await context.close(); throw e; }
}

async function findProjectId(page) {
  const all = await apiJson(page, 'GET', '/project/v4.3');
  const rows = Object.values(all ?? {}).flatMap(region => region?.rows ?? []);
  const project = rows.find(r => r.title === PROJECT_NAME);
  if (!project) throw new Fail('PROJECT_NOT_FOUND', `콘솔에서 ${PROJECT_NAME} 프로젝트를 찾지 못했습니다.`);
  return project.clientAppId;
}

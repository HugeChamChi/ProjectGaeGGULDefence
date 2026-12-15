// 뒤끝 콘솔 공용 쿠폰 캠페인 생성·조회 명령어. 공개 API가 없어 콘솔이 쓰는 API를 페이지 안에서 호출한다.
//   node tools/backnd-mcp/coupon-campaign.mjs list
//   node tools/backnd-mcp/coupon-campaign.mjs create --env DEV --title ECONOMY_TEST_01 --code DEVECONOMY01 --count 100 --end 2027-01-31 --gold 100 --diamond 10 --stamina 5
//   LIVE는 --confirm-live를 함께 지정한다.
// 펑션은 이름이 런타임 설정 couponCampaigns에 있는 캠페인만 지급한다. 결과는 stdout 마지막 줄의 JSON 한 줄.
import fs from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { openProject, projectRoot, Fail, apiJson } from './console-browser.mjs';

const REWARD_CHART = 'COMMON_RewardItems'; // CouponClaim.RewardChart
const CURRENCIES = { gold: 'Gold', diamond: 'Diamond', stamina: 'Stamina' };
const OPTIONS = ['env', 'title', 'code', 'count', 'end', ...Object.keys(CURRENCIES)];

export function parseArgs(argv) {
  const opts = {};
  for (let i = 0; i < argv.length; i++) {
    const key = argv[i].replace(/^--/, '');
    if (argv[i] === '--confirm-live') opts.confirmLive = true;
    else if (argv[i].startsWith('--') && OPTIONS.includes(key) && argv[i + 1] !== undefined && !argv[i + 1].startsWith('--')) opts[key] = argv[++i];
    else throw new Fail('BAD_ARGS', '알 수 없거나 값이 없는 인자: ' + argv[i]);
  }
  return opts;
}

function positive(value, name, max) {
  const number = Number(value);
  if (!/^\d+$/.test(String(value)) || number < 1 || number > max) throw new Fail('BAD_ARGS', `--${name}은 1~${max} 정수여야 합니다.`);
  return number;
}

/** 콘솔 쿠폰 생성 본문. rows는 콘솔이 돌려준 보상 차트 행(일반 객체). */
export function campaignPayload(opts, chartId, rows, now = new Date()) {
  if (!['DEV', 'LIVE'].includes(opts.env)) throw new Fail('BAD_ARGS', '--env는 DEV 또는 LIVE여야 합니다.');
  if (opts.env === 'LIVE' && !opts.confirmLive) throw new Fail('LIVE_NOT_CONFIRMED', 'LIVE 쿠폰은 --confirm-live를 함께 지정해야 합니다.');
  if (!/^[A-Z0-9][A-Z0-9_]*$/.test(opts.title ?? '') || /^(DEV|LIVE)_/.test(opts.title)) throw new Fail('BAD_ARGS', '--title은 접두어 없는 대문자·숫자·밑줄이어야 합니다.');
  const couponName = `${opts.env}_${opts.title}`;
  if (couponName.length > 20) throw new Fail('BAD_ARGS', `쿠폰 이름은 접두어 포함 20자까지입니다: ${couponName}`);
  if (!/^(?=.*[A-Z])[A-Z0-9]{2,16}$/.test(opts.code ?? '')) throw new Fail('BAD_ARGS', '--code는 영문 대문자를 포함한 영문·숫자 2~16자여야 합니다.');
  const endDate = /^\d{4}-\d{2}-\d{2}$/.test(opts.end ?? '') ? new Date(opts.end + 'T14:59:00.000Z') : null; // 한국 시각 23:59
  if (!endDate || Number.isNaN(endDate.getTime()) || !endDate.toISOString().startsWith(opts.end) || endDate <= now) throw new Fail('BAD_ARGS', '--end는 오늘 이후의 YYYY-MM-DD여야 합니다.');
  const rewardDetail = Object.entries(CURRENCIES).filter(([key]) => opts[key] !== undefined).map(([key, itemID]) => {
    const row = rows.find(r => r.itemID === itemID);
    if (!row) throw new Fail('REWARD_NOT_FOUND', `${REWARD_CHART}에 ${itemID} 행이 없습니다.`);
    return { chartName: REWARD_CHART, item: JSON.stringify(row), itemCount: positive(opts[key], key, 1_000_000), chartId };
  });
  if (!rewardDetail.length) throw new Fail('BAD_ARGS', '--gold, --diamond, --stamina 중 하나 이상 필요합니다.');
  return {
    couponName, couponPeriod: { startDate: new Date(Math.floor(now / 60_000) * 60_000).toISOString(), endDate: endDate.toISOString() },
    couponType: 'single', couponCode: opts.code, generateCode: false, reusable: false,
    count: positive(opts.count ?? 100, 'count', 300_000), rewardType: 0, rewardDetail,
  };
}

/** 저장된 쿠폰이 보낸 내용과 다르면 그 항목 이름을 돌려준다. */
export function campaignDifferences(sent, stored) {
  const rewards = list => JSON.stringify(list.map(r => [r.chartName, JSON.parse(r.item).itemID, Number(r.itemCount)]));
  const detail = typeof stored.rewardDetail === 'string' ? JSON.parse(stored.rewardDetail) : stored.rewardDetail ?? [];
  return [
    ['couponName', stored.couponName === sent.couponName], ['couponCode', stored.couponCode === sent.couponCode],
    ['couponType', stored.couponType === sent.couponType], ['count', stored.status?.total === sent.count],
    ['startDate', Date.parse(stored.validityStartDate) === Date.parse(sent.couponPeriod.startDate)],
    ['endDate', Date.parse(stored.validityEndDate) === Date.parse(sent.couponPeriod.endDate)],
    ['rewardDetail', rewards(detail) === rewards(sent.rewardDetail)],
  ].filter(([, same]) => !same).map(([name]) => name);
}

const plain = row => Object.fromEntries(Object.entries(row).map(([key, value]) => [key, value && typeof value === 'object' ? value.S ?? value.N ?? null : value]));
const listCampaigns = async (page, projectId, name = '') =>
  (await apiJson(page, 'GET', `/${projectId}/project/coupon/v4?limit=100${name && '&couponName=' + encodeURIComponent(name)}`)).rows;
const summary = row => ({ id: row.id, name: row.couponName, type: row.couponType, start: row.validityStartDate, end: row.validityEndDate, used: row.status?.used, total: row.status?.total });

function serverAllows(env, name) {
  const file = path.join(projectRoot, 'tools/backnd-mcp/GgdGooglePurchase', `purchase-runtime.${env}.local.json`);
  if (!fs.existsSync(file)) return false;
  const runtime = JSON.parse(fs.readFileSync(file, 'utf8').replace(/^﻿/, ''));
  return runtime.couponClaimEnabled === true && Object.hasOwn(runtime.couponCampaigns ?? {}, name);
}

async function list() {
  const { context, page, projectId } = await openProject({ headless: true });
  try { return { ok: true, command: 'list', campaigns: (await listCampaigns(page, projectId)).map(summary) }; }
  finally { await context.close(); }
}

async function create(opts) {
  const { context, page, projectId } = await openProject({ headless: true });
  try {
    const chart = (await apiJson(page, 'GET', `/${projectId}/project/coupon/v2.2/chart/check`)).map(plain).find(c => c.chartName === REWARD_CHART);
    if (!chart?.selectedChartFileId) throw new Fail('REWARD_CHART_NOT_FOUND', `${REWARD_CHART} 차트가 '우편 사용'으로 적용돼 있지 않습니다.`);
    const rows = (await apiJson(page, 'GET', `/${projectId}/project/coupon/v2.2/chart/check/${chart.selectedChartFileId}`)).rows.map(plain);
    const payload = campaignPayload(opts, Number(chart.selectedChartFileId), rows);
    if ((await listCampaigns(page, projectId, payload.couponName)).some(row => row.couponName === payload.couponName))
      throw new Fail('ALREADY_EXISTS', `${payload.couponName} 캠페인이 이미 있습니다. 같은 이름은 다시 쓰지 않습니다.`);

    await apiJson(page, 'POST', `/${projectId}/project/coupon/v4`, payload);
    let created;
    for (let i = 0; i < 20 && created?.isCreating !== 'n'; i++) {
      if (i) await page.waitForTimeout(1500);
      created = (await listCampaigns(page, projectId, payload.couponName)).find(row => row.couponName === payload.couponName);
    }
    if (created?.isCreating !== 'n') throw new Fail('CREATE_NOT_CONFIRMED', '생성 요청은 보냈지만 완료를 확인하지 못했습니다. 다시 만들지 말고 list로 확인하세요.');
    const stored = await apiJson(page, 'GET', `/${projectId}/project/coupon/v4/${created.id}`);
    const differences = campaignDifferences(payload, stored);
    if (differences.length) throw new Fail('STORED_MISMATCH', `저장된 쿠폰이 보낸 내용과 다릅니다: ${differences.join(', ')}. 콘솔에서 확인하세요.`, { id: created.id });
    return { ok: true, command: 'create', ...summary(created), code: payload.couponCode,
      rewards: payload.rewardDetail.map(r => `${JSON.parse(r.item).itemID} ${r.itemCount}`), serverAllows: serverAllows(opts.env, payload.couponName) };
  } finally { await context.close(); }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const command = process.argv[2];
  try {
    const run = { list, create }[command];
    if (!run) throw new Fail('BAD_ARGS', '명령: list | create');
    console.log(JSON.stringify(await run(parseArgs(process.argv.slice(3)))));
  } catch (e) {
    const code = e instanceof Fail ? e.code : 'ERROR';
    console.log(JSON.stringify({ ok: false, command, code, message: e.message, ...(e.extra ?? {}) }));
    process.exitCode = code === 'LOGIN_REQUIRED' ? 2 : 1;
  }
}

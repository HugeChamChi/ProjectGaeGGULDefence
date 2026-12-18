import test from 'node:test';
import assert from 'node:assert/strict';
import { campaignPayload, campaignDifferences, parseArgs } from '../coupon-campaign.mjs';

const rows = [{ itemID: 'Gold', itemName: '골드' }, { itemID: 'Diamond', itemName: '다이아' }, { itemID: 'Stamina', itemName: '스태미나' }];
const now = new Date('2026-12-15T10:20:30.500Z');
const base = { env: 'DEV', title: 'ECONOMY_TEST_01', code: 'SAMPLECODE01', count: '100', end: '2027-01-31', gold: '100', stamina: '5' };
const build = change => campaignPayload({ ...base, ...change }, 7, rows, now);

test('campaign body uses the environment name and the chart rows the function accepts', () => {
  const body = build({});
  assert.equal(body.couponName, 'DEV_ECONOMY_TEST_01');
  assert.deepEqual(body.couponPeriod, { startDate: '2026-12-15T10:20:00.000Z', endDate: '2027-01-31T14:59:00.000Z' });
  assert.deepEqual(body.rewardDetail.map(r => [r.chartName, JSON.parse(r.item).itemID, r.itemCount, r.chartId]),
    [['COMMON_RewardItems', 'Gold', 100, 7], ['COMMON_RewardItems', 'Stamina', 5, 7]]);
  assert.equal(body.count, 100);
});

test('invalid campaigns are rejected before anything is sent', () => {
  for (const change of [{ env: 'TEST' }, { env: 'LIVE' }, { title: 'DEV_X' }, { title: 'TOO_LONG_TITLE_0001' }, { code: '123456' }, { code: 'lower1' },
    { count: '0' }, { count: '1.5' }, { end: '2026-12-01' }, { end: 'soon' }, { end: '2027-02-30' }, { gold: '-1' }, { gold: undefined, stamina: undefined }])
    assert.throws(() => build(change), undefined, JSON.stringify(change));
  assert.equal(build({ env: 'LIVE', confirmLive: true }).couponName, 'LIVE_ECONOMY_TEST_01');
  assert.throws(() => campaignPayload(base, 7, [], now));
  assert.throws(() => parseArgs(['--gold', '--code']));
  assert.throws(() => parseArgs(['--unknown', '1']));
  assert.deepEqual(parseArgs(['--env', 'DEV', '--confirm-live']), { env: 'DEV', confirmLive: true });
});

test('stored campaign must match what was sent', () => {
  const sent = build({});
  const stored = { couponName: sent.couponName, couponCode: sent.couponCode, couponType: 'single', status: { used: 0, total: 100 },
    validityStartDate: sent.couponPeriod.startDate, validityEndDate: sent.couponPeriod.endDate, rewardDetail: JSON.stringify(sent.rewardDetail) };
  assert.deepEqual(campaignDifferences(sent, stored), []);
  assert.deepEqual(campaignDifferences(sent, { ...stored, rewardDetail: '[]', status: { used: 0, total: 1 } }), ['count', 'rewardDetail']);
});

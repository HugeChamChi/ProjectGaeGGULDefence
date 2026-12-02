import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { dryRun } from '../migration/dry-run.mjs';

const sample = () => JSON.parse(readFileSync(new URL('../migration/sample.json', import.meta.url), 'utf8'));

test('migration emits protected rows only for reconciled accounts and is repeatable', () => {
  const input = sample();
  const result = dryRun(input);
  assert.deepEqual(result, dryRun(sample()));
  for (const rows of Object.values(input)) rows.reverse();
  assert.deepEqual(result, dryRun(input));
  assert.deepEqual(result.heldAccounts, ['sample-hold', 'sample-missing']);
  assert.deepEqual(result.openingBalances, [{
    Owner: 'sample-clean', Version: 1, Diamond: 125, Gold: 500, Essence: 8, Stamina: 12, RemoveAds: false,
    Items: '{"chief:3":1,"unit:42":1}', PackageCounts: '{"package_first_adventure:account":1}'
  }]);
  assert.equal(result.importedPurchases.length, 1);
  assert.equal(result.importedPurchases[0].Owner, 'sample-clean');
  assert.deepEqual(new Set(result.issues.map(issue => issue.category)), new Set(['duplicate', 'missing', 'mismatch']));
});

test('migration holds both owners of a duplicate receipt and all mismatched order owners', () => {
  const input = sample();
  input.verifiedOrders.push({ ...input.verifiedOrders[0], Owner: 'sample-hold' });
  assert.deepEqual(dryRun(input).openingBalances, []);
  assert.equal(dryRun(input).importedPurchases.length, 0);
  input.verifiedOrders.shift();
  const result = dryRun(input);
  assert.deepEqual(result.issues.filter(issue => issue.reason === 'order_differs').map(issue => issue.owner), ['sample-clean', 'sample-hold']);
  assert.deepEqual(result.openingBalances, []);
});

test('migration holds every account implicated by a receipt or order hash on malformed rows', () => {
  const input = sample();
  input.legacyOrderHistory.push({ ...input.legacyOrderHistory[0], Owner: 'sample-hold', ProductId: 'unknown' });
  assert.equal(dryRun(input).importedPurchases.length, 0);

  const another = sample();
  another.verifiedOrders.push({ ...another.verifiedOrders[0], Owner: 'sample-hold', ReceiptId: 'malformed' });
  assert.equal(dryRun(another).openingBalances.length, 0);

  const orphan = sample();
  orphan.legacyOwnership.push({ Type: 'unit', TargetId: 42, Count: 1 });
  assert.equal(dryRun(orphan).openingBalances.length, 0);
});

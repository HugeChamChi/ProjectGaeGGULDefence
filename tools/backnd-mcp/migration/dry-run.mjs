import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const catalog = JSON.parse(readFileSync(new URL('../../../Assets/Resources/IAPProductCatalog.json', import.meta.url), 'utf8'));
const products = new Set(catalog.products.map(product => product.id));
const amounts = ['Diamond', 'Gold', 'Essence', 'Stamina'];
const int32 = value => Number.isInteger(value) && value >= 0 && value <= 2147483647;
const text = value => typeof value === 'string' && value.trim().length > 0 && value === value.trim();
const receiptId = value => typeof value === 'string' && /^GooglePlay:[\da-f]{64}$/.test(value);
const hash = value => typeof value === 'string' && /^[\da-f]{64}$/.test(value);
const itemKey = row => `${row.Type}:${row.TargetId}`;
const validItemKey = row => ['unit', 'chief', 'deck'].includes(row.Type) && int32(row.TargetId) && row.TargetId > 0;
const fields = ['accounts', 'approvedBalances', 'legacyBalances', 'approvedOwnership', 'legacyOwnership',
  'verifiedOrders', 'legacyOrderHistory'];
const orderByText = (left, right) => left < right ? -1 : left > right ? 1 : 0;
const sorted = values => [...values].sort(orderByText);

export function dryRun(input) {
  if (!input || fields.some(field => !Array.isArray(input[field]))) {
    throw new TypeError('Provide an array for each migration input collection.');
  }
  const issues = new Map();
  const held = new Set();
  let batchBlocked = false;
  function report(category, source, owner, key, reason) {
    owner = text(owner) ? owner : '';
    const issue = { category, source, owner, key, reason };
    issues.set(JSON.stringify(issue), issue);
    if (owner) held.add(owner);
    else batchBlocked = true;
  }
  const accounts = new Set();
  for (const owner of input.accounts) {
    if (!text(owner)) report('invalid', 'accounts', '', '', 'invalid_owner');
    else {
      if (accounts.has(owner)) report('duplicate', 'accounts', owner, owner, 'duplicate_account');
      accounts.add(owner);
    }
  }

  function index(source, keyOf, valid) {
    const rows = new Map();
    const identities = new Map();
    for (const row of input[source]) {
      const owner = row?.Owner;
      const key = row == null ? null : keyOf(row);
      if (key) {
        if (!identities.has(key)) identities.set(key, []);
        identities.get(key).push(owner);
      }
      if (row == null || !text(owner) || !valid(row)) {
        report('invalid', source, owner, key ?? '', 'invalid_row');
        continue;
      }
      if (!accounts.has(owner)) report('missing', source, owner, key, 'account_not_in_roster');
      if (!rows.has(key)) rows.set(key, []);
      rows.get(key).push(row);
    }
    for (const [key, duplicates] of identities) {
      if (duplicates.length > 1) {
        for (const owner of duplicates) report('duplicate', source, owner, key, 'duplicate_key');
      }
    }
    return rows;
  }

  const validBalance = row => amounts.every(name => int32(row[name])) && typeof row.RemoveAds === 'boolean';
  const validItem = row => validItemKey(row) && int32(row.Count) && row.Count > 0;
  const ownerItemKey = row => text(row.Owner) && validItemKey(row) ? JSON.stringify([row.Owner, itemKey(row)]) : null;
  const validHistory = row => receiptId(row.ReceiptId) && products.has(row.ProductId);
  const validOrder = row => validHistory(row) && hash(row.OrderHash) && ['granted', 'unresolved', 'refunded'].includes(row.Status)
    && (row.ProductId === 'package_first_adventure' ? row.Period === 'account'
      : row.ProductId === 'package_weekly_growth' ? monday(row.Period) : row.Period == null);
  const balances = index('approvedBalances', row => row.Owner, validBalance);
  const legacyBalance = index('legacyBalances', row => row.Owner, validBalance);
  const owned = index('approvedOwnership', ownerItemKey, validItem);
  const legacyOwned = index('legacyOwnership', ownerItemKey, validItem);
  const byReceipt = row => receiptId(row.ReceiptId) ? row.ReceiptId : null;
  const orders = index('verifiedOrders', byReceipt, validOrder);
  const orderHashes = index('verifiedOrders', row => hash(row.OrderHash) ? row.OrderHash : null, validOrder);
  const legacyOrders = index('legacyOrderHistory', byReceipt, validHistory);
  const approvedItems = new Map();
  const approvedOrders = new Map();

  for (const owner of accounts) {
    const approved = balances.get(owner)?.[0];
    const legacy = legacyBalance.get(owner)?.[0];
    if (!approved) report('missing', 'approvedBalances', owner, owner, 'missing_balance');
    if (!legacy) report('missing', 'legacyBalances', owner, owner, 'missing_balance');
    if (approved && legacy) {
      for (const field of [...amounts, 'RemoveAds']) {
        if (approved[field] !== legacy[field]) report('mismatch', 'balances', owner, field, 'balance_differs');
      }
    }
  }
  for (const key of new Set([...owned.keys(), ...legacyOwned.keys()])) {
    const approved = owned.get(key)?.[0];
    const legacy = legacyOwned.get(key)?.[0];
    const row = approved ?? legacy;
    if (!approved) report('missing', 'approvedOwnership', row.Owner, itemKey(row), 'missing_entitlement');
    if (!legacy) report('missing', 'legacyOwnership', row.Owner, itemKey(row), 'missing_entitlement');
    if (approved && legacy && approved.Count !== legacy.Count) {
      report('mismatch', 'ownership', row.Owner, itemKey(row), 'ownership_count_differs');
    }
    if (approved) {
      if (!approvedItems.has(row.Owner)) approvedItems.set(row.Owner, new Map());
      approvedItems.get(row.Owner).set(itemKey(approved), approved.Count);
    }
  }
  for (const key of new Set([...orders.keys(), ...legacyOrders.keys()])) {
    const approved = orders.get(key)?.[0];
    const legacy = legacyOrders.get(key)?.[0];
    if (!approved) report('missing', 'verifiedOrders', legacy.Owner, key, 'missing_order_evidence');
    if (approved && approved.Status !== 'granted') {
      report('mismatch', 'verifiedOrders', approved.Owner, key, 'order_' + approved.Status);
    }
    if (approved?.Status === 'granted' && !legacy) {
      report('missing', 'legacyOrderHistory', approved.Owner, key, 'missing_grant_record');
    }
    if (approved && legacy && (approved.Owner !== legacy.Owner || approved.ProductId !== legacy.ProductId || approved.Status !== 'granted')) {
      for (const owner of [approved.Owner, legacy.Owner]) report('mismatch', 'orders', owner, key, 'order_differs');
    }
    if (approved?.Status === 'granted' && orderHashes.get(approved.OrderHash).length === 1) {
      if (!approvedOrders.has(approved.Owner)) approvedOrders.set(approved.Owner, new Map());
      approvedOrders.get(approved.Owner).set(approved.ReceiptId, approved);
    }
  }

  const openingBalances = [];
  const importedPurchases = [];
  if (batchBlocked) for (const owner of accounts) held.add(owner);
  for (const owner of sorted(accounts)) {
    if (held.has(owner)) continue;
    const balance = balances.get(owner)[0];
    const items = approvedItems.get(owner) ?? new Map();
    const accountOrders = approvedOrders.get(owner) ?? new Map();
    const packageCounts = {};
    for (const order of accountOrders.values()) {
      if (order.Period) {
        const key = `${order.ProductId}:${order.Period}`;
        packageCounts[key] = (packageCounts[key] ?? 0) + 1;
      }
    }
    if (accountOrders.size && [...accountOrders.values()].some(order => order.ProductId === 'remove_ads') && !balance.RemoveAds) {
      report('mismatch', 'verifiedOrders', owner, 'remove_ads', 'missing_permanent_purchase_right');
    }
    const Items = JSON.stringify(Object.fromEntries(sorted(items.keys()).map(key => [key, items.get(key)])));
    if (Buffer.byteLength(Items) > 4000 || Object.keys(packageCounts).length > 8) {
      report('invalid', 'openingBalances', owner, owner, 'opening_transaction_limits');
    }
    if (held.has(owner)) continue;
    const PackageCounts = JSON.stringify(Object.fromEntries(sorted(Object.keys(packageCounts)).map(key => [key, packageCounts[key]])));
    openingBalances.push({ Owner: owner, Version: 1, Diamond: balance.Diamond, Gold: balance.Gold,
      Essence: balance.Essence, Stamina: balance.Stamina, RemoveAds: balance.RemoveAds, Items, PackageCounts });
    for (const key of sorted(accountOrders.keys())) {
      const { ReceiptId, Owner, ProductId, OrderHash } = accountOrders.get(key);
      importedPurchases.push({ ReceiptId, Owner, ProductId, OrderHash });
    }
  }
  return { mode: 'dry-run', openingBalances, importedPurchases, heldAccounts: sorted(held),
    issues: sorted(issues.keys()).map(key => issues.get(key)) };
}

function monday(value) {
  if (typeof value !== 'string' || !/^[1-9]\d{3}-\d{2}-\d{2}$/.test(value)) return false;
  const date = new Date(value + 'T00:00:00Z');
  return !Number.isNaN(date.getTime()) && date.toISOString().slice(0, 10) === value && date.getUTCDay() === 1;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    if (process.argv.length !== 3) throw new Error('Usage: node dry-run.mjs <input.json>');
    const input = JSON.parse(readFileSync(process.argv[2], 'utf8'));
    process.stdout.write(JSON.stringify(dryRun(input), null, 2) + '\n');
  } catch (error) {
    process.stderr.write(error.message + '\n');
    process.exitCode = 1;
  }
}

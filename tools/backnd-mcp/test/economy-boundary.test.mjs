import assert from 'node:assert/strict';
import fs from 'node:fs';
import { test } from 'node:test';

const functionDir = new URL('../GgdGooglePurchase/', import.meta.url);
const read = relative => fs.readFileSync(new URL(relative, functionDir), 'utf8');

test('protected balance, operation and grant writes use the common transaction', () => {
  for (const file of fs.readdirSync(functionDir).filter(name => name.endsWith('.cs') && name !== 'EconomyService.cs')) {
    const code = read(file);
    assert.doesNotMatch(code, /\.From<(?:EconomyState|EconomyOperation)>\(\)[^;]*\.(?:Insert|Update|Delete|Inc|Dec)\(/s, file);
    // Reservation and verification are written outside, but only the shared transaction may grant or revoke.
    assert.doesNotMatch(code, /PurchaseState\s*(?:,|=)\s*"(?:granted|revoked)"/, file);
    assert.doesNotMatch(code, /\.From<IapPurchase>\(\)[^;]*\.Delete\(/s, file);
  }
  const core = read('EconomyService.cs');
  assert.match(core, /x\.Owner == owner && x\.Revision == revision/);
  assert.match(core, /transaction\.From<IapPurchase>\(\)\s*\.Where\(x => x\.ReceiptId == receiptId && x\.Owner == purchaseOwner && x\.PurchaseState == "verified"\)\s*\.Set\(x => x\.PurchaseState, "granted"\)/);
  assert.match(core, /\.Set\(x => x\.PackageCounts, next\.PackageCounts\)\.Set\(x => x\.Upgrades, next\.Upgrades\)\s*\.Set\(x => x\.StaminaAt, next\.StaminaAt\)\.Set\(x => x\.Characters, next\.Characters\)\s*\.Set\(x => x\.AccountProgress, next\.AccountProgress\)\.Set\(x => x\.MissionProgress, next\.MissionProgress\)\.Update\(\)/);
  assert.match(core, /return await CommitAsync\(transaction\.From<EconomyOperation>\(\)\.Insert\(operation\)\);/);
});

test('protected Unity save is an explicit non-economy allowlist', () => {
  const code = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/BackendGameData.cs');
  const body = code.match(/PlayerDataToParam\(PlayerData data\)\s*\{\s*if \(EconomyGateway\.Enabled\)\s*\{([\s\S]*?)return settings;/)?.[1];
  assert.ok(body);
  assert.deepEqual([...body.matchAll(/settings\.Add\(([^,]+),/g)].map(match => match[1].trim()).sort(),
    ['SaveIdColumn', 'COLUMN_PLAYER_NAME', '"CompletedTutorials"', '"SelectedChiefId"', '"SelectedFrameId"', '"SelectedIconId"',
      'COLUMN_SHOW_DAMAGE_NUMBERS', 'COLUMN_VIBRATION_ENABLED'].sort());
  assert.match(code, /EconomyGateway\.Enabled \? "EconomySettingsSaveId" : "PlayerSaveId"/);
  const journal = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/PlayerDataController.cs');
  assert.match(journal, /EconomyGateway\.Enabled \? "EconomySettings\." : ""/);
  assert.match(journal, /JsonUtility\.ToJson\(new EconomySettingsJournal/);
});

test('protected character initialization and selection do not write legacy ownership', () => {
  const player = read('../../../Assets/WorkSpace/HSD/Scripts/Data/Global/Player.cs');
  assert.match(player, /EconomyGateway\.Enabled \? UniTask\.CompletedTask : Characters\.InitializeAsync\(\)/);
  const chief = read('../../../Assets/WorkSpace/HSD/Scripts/Chief/PlayerChiefManager.cs');
  assert.match(chief, /if \(EconomyGateway\.Enabled\)[\s\S]*?GetChiefCount\(id\)[\s\S]*?return;[\s\S]*?AddChief\(SelectedChiefId\)/);
  const characters = read('../../../Assets/WorkSpace/HSD/Scripts/Gacha/PlayerCharacterManager.cs');
  assert.match(characters, /private void AddRecord[\s\S]*?if \(EconomyGateway\.Enabled \|\|/);
});

test('public Android preflight prevents using the legacy wallet', () => {
  const code = read('../../../Assets/WorkSpace/HSD/Scripts/Build/Editor/AndroidBuildPipeline.cs');
  assert.match(code, /IPreprocessBuildWithReport/);
  // 앱 호출용 Function Auth Key는 빌드에 포함한다(배포·삭제는 콘솔 로그인 + 2단계 인증 필요, 2026-12-03 결정).
  assert.doesNotMatch(code, /field\.name == "functionAuthKey"/);
  // 서버 경제 빌드 메뉴(GGD_SERVER_IAP·GGD_SERVER_ECONOMY)만 차단에서 빠진다.
  assert.match(code, /if \(android && !AndroidBuildPipeline\.IsInternalShopBuild && !AndroidBuildPipeline\.IsServerEconomyBuild\s*&& \(report\.summary\.options & BuildOptions\.Development\) == 0\)\s*RequirePublicReleaseReady\(\)/);
  assert.match(code, /bool serverEconomy = defines == ServerEconomyDefines;\s*if \(!development && !serverEconomy\) AndroidReleasePreflight\.RequirePublicReleaseReady\(\);/);
  const login = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/LoginSceneManager.cs');
  assert.doesNotMatch(login, /Custom(?:Login|SignUp)\(\s*"/);
});

test('protected mail only uses the authenticated economy gateway', () => {
  const code = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/MailManager.cs');
  assert.match(code, /ClaimCoreAsync\(Post post, string owner, int generation\)\s*\{\s*if \(EconomyGateway\.Enabled\) return await ClaimProtectedMailAsync/);
  assert.match(code, /if \(!post\.IsProtectedMail \|\| \(post\.Type != PostType\.Admin && post\.Type != PostType\.Coupon\)\) return false;/);
  assert.match(code, /await EconomyGateway\.ClaimAdminMailAsync[^\n]*\n\s*:\s*await EconomyGateway\.ClaimCouponMailAsync/);
  assert.match(code, /await EconomyGateway\.LoadAdminMailAsync[^\n]*\n\s*:\s*await EconomyGateway\.LoadCouponMailAsync/);
  const gateway = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/EconomyGateway.cs');
  const claim = gateway.slice(gateway.indexOf('private static async UniTask<(string Status, bool CleanupPending)> ClaimMailAsync'),
    gateway.indexOf('internal static async UniTask RefreshAsync'));
  assert.deepEqual([...claim.matchAll(/request\.Add\("([^"]+)"/g)].map(match => match[1]), ['postId', 'requestId']);
  assert.match(claim, /balances\.ApplyEconomySnapshot/);
  const admin = read('AdminMail.cs');
  assert.match(admin, /\[Table\(DbTables\.AdminMail,\s*TableType\.FlexibleTable,\s*ClientAccess = false,\s*ReadPermissions = new TablePermission\[0\], WritePermissions = new TablePermission\[0\]\)\]/);
  assert.doesNotMatch(admin, /Backend\.UPost/);
  const server = read('Function.cs');
  assert.match(server, /row => row\.PostId == id && row\.Owner == owner/);
  assert.match(server, /MailRewards\.Enabled\(runtime, AdminMail\.EnabledKey\)/);
  assert.match(server, /MailRewards\.Enabled\(runtime, CouponClaim\.EnabledKey\)/);
  assert.match(read('MailRewards.cs'), /runtime\[key\]\?\.Type == JTokenType\.Boolean && \(bool\)runtime\[key\]/);
});

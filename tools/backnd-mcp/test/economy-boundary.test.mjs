import assert from 'node:assert/strict';
import fs from 'node:fs';
import { test } from 'node:test';

const functionDir = new URL('../GgdGooglePurchase/', import.meta.url);
const read = relative => fs.readFileSync(new URL(relative, functionDir), 'utf8');

test('protected balance, operation and grant writes use the common transaction', () => {
  for (const file of fs.readdirSync(functionDir).filter(name => name.endsWith('.cs') && name !== 'EconomyService.cs')) {
    const code = read(file);
    assert.doesNotMatch(code, /\.From<(?:EconomyState|EconomyOperation|GooglePurchaseGrant)>\(\)[^;]*\.(?:Insert|Update|Delete|Inc|Dec)\(/s, file);
  }
  const core = read('EconomyService.cs');
  assert.match(core, /x\.Owner == owner && x\.Revision == revision/);
  assert.match(core, /transaction\.From<GooglePurchaseGrant>\(\)\.Insert\(purchase\)/);
  assert.match(core, /transaction\.From<EconomyOperation>\(\)\.Insert\(operation\)\.Commit\(\)/);
});

test('protected Unity save is an explicit non-economy allowlist', () => {
  const code = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/BackendGameData.cs');
  const body = code.match(/PlayerDataToParam\(PlayerData data\)\s*\{\s*if \(EconomyGateway\.Enabled\)\s*\{([\s\S]*?)return settings;/)?.[1];
  assert.ok(body);
  assert.deepEqual([...body.matchAll(/settings\.Add\(([^,]+),/g)].map(match => match[1].trim()).sort(),
    ['SaveIdColumn', '"CompletedTutorials"', '"SelectedChiefId"', '"SelectedFrameId"', '"SelectedIconId"',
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

test('public Android preflight prevents packaging the deploy key or using the legacy wallet', () => {
  const code = read('../../../Assets/WorkSpace/HSD/Scripts/Build/Editor/AndroidBuildPipeline.cs');
  assert.match(code, /IPreprocessBuildWithReport/);
  assert.match(code, /field\.name == "functionAuthKey"[\s\S]*?throw new BuildFailedException/);
  assert.match(code, /if \(android && !AndroidBuildPipeline\.IsInternalShopBuild && \(report\.summary\.options & BuildOptions\.Development\) == 0\)\s*RequirePublicReleaseReady\(\)/);
  const login = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/LoginSceneManager.cs');
  assert.doesNotMatch(login, /Custom(?:Login|SignUp)\(\s*"/);
});

test('mail claims are blocked before the provider can consume the reward in a protected build', () => {
  const code = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/MailManager.cs');
  assert.match(code, /ClaimCoreAsync\(Post post, string owner, int generation\)\s*\{\s*if \(EconomyGateway\.Enabled\) return false;/);
});

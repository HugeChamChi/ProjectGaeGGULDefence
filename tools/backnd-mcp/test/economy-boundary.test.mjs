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

test('refund check and remove-ads restore are wired in the function entry', () => {
  const code = read('Function.cs');
  // 환불 확인은 서버가 하루 1회 연다: 다이아 차감 행동 앞과 스냅샷. 앱의 refundCheck 값은 쓰지 않는다.
  assert.match(code, /if \(IapRefund\.GuardsSpend\(operation\)\) await DailyRefundCheckAsync\(/);
  assert.match(code, /\(string\)snapshot\["status"\] == "ready" && await DailyRefundCheckAsync\(/);
  assert.doesNotMatch(code, /request\["refundCheck"\]/);
  // 뒤끝 환불 관리(PRO) 목록은 refundSource: "backnd"를 고른 소스만 부른다. 기본값은 google(요금제 없이 매 계정 하루 1회 실패 호출만 늘린다).
  assert.doesNotMatch(code, /Backend\.Refund\./);
  const sources = read('RefundSource.cs');
  assert.match(sources, /Parse\(JToken value\) => value == null \? Google/);
  assert.equal((sources.match(/Backend\.Refund\./g) ?? []).length, 2);
  assert.ok(sources.indexOf('Backend.Refund.') > sources.indexOf('class BackndRefundSource'));
  assert.match(code, /string refundSource = RefundSources\.Parse\(runtime\["refundSource"\]\);/);
  // 확인 실패는 본 행동을 막지 않는다.
  assert.match(code, /Task<bool> DailyRefundCheckAsync\([\s\S]*?catch \(Exception\) \{ LogPurchaseError\(null, "refund_gate_failed"\); return false; \}/);
  // 지난 날짜 표시 행 정리는 그날 문을 연 호출만, 환불 확인 뒤에 한다(정리 실패는 서비스 안에서 삼킨다).
  // 실패 기록은 원격 게임 로그를 쓰지 않는다(InsertLogV2는 동기 호출이라 3초 상한을 다시 늘린다).
  // 고른 환불 소스로 먼저 회수하고(이 계정의 결제도 회수된 뒤 복구분을 본다), 그다음 복구분 회수와 정리. 모르는 소스면 외부 대조만 건너뛴다.
  // 대조와 정리를 합친 시간 상한(4초) 안에서 정리 상한을 줄인다.
  assert.match(code, /if \(state == null\) return false;\s*(?:\/\/[^\n]*\s*)?var started = DateTimeOffset\.UtcNow;\s*var source = RefundSources\.Create\(refundSource\);\s*if \(source != null\) await source\.RunAsync\(new RefundContext\(db, economy, owner, environment\)\);\s*else Console\.WriteLine\("Refund sync: unknown refundSource"\);\s*await SyncRefundsAsync\([^;]*;\s*(?:\/\/[^\n]*\s*)?int cleanupMs = 4000 - \(int\)\(DateTimeOffset\.UtcNow - started\)\.TotalMilliseconds;\s*int cleaned = cleanupMs < 500 \? -2 : await economy\.DeleteExpiredOperationsAsync\(owner, now, Math\.Min\(3000, cleanupMs\)\);\s*(?:\/\/[^\n]*\s*)?if \(cleaned < 0\) Console\.WriteLine\("Economy cleanup: " \+ \(cleaned == -2 \? "timeout" : "failed"\)\);\s*return true;/);
  // 복구 순서: 환불 거절 → 결제 근거 → 지갑 → 이미 열림 → 자리 → 커밋. 구매 계정은 서명된 계정 해시나 결제 행 소유자로만 판단한다.
  const restore = code.match(/RestoreRemoveAdsAsync\(Client db[\s\S]*?\n    \}/)?.[0];
  assert.ok(restore);
  const at = ['Status("refunded")', 'RemoveAdsRestore.IsPaid(', 'ReadStateAsync(owner)', 'state.RemoveAds', 'RemoveAdsRestore.ClaimSlotAsync(', 'economy.CommitAsync(']
    .map(text => restore.indexOf(text));
  assert.ok(at.every(index => index >= 0), String(at));
  assert.deepEqual([...at].sort((a, b) => a - b), at);
  assert.match(restore, /bool buyer = receipt\.AccountHash == GoogleReceipt\.Hash\(owner\) \|\| purchase\?\.Owner == owner;/);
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

test('login reads accept a slow response while purchases, claims and ordinary saves keep the short limit', () => {
  const unity = relative => read('../../../Assets/WorkSpace/' + relative);
  const boot = unity('HSD/Scripts/CoreSystem/AppInitialization.cs');
  assert.ok(Number(boot.match(/internal const int SlowResponseSeconds = (\d+);/)?.[1]) > 15);

  const service = unity('HSD/Scripts/IAP/DiamondPurchaseService.cs');
  assert.match(service, /InvokeServerAsync\(Param request, int timeoutSeconds = 15\)/);
  // 결제 재확인은 기본 한도의 시간 초과 사유를 문자열로 비교한다.
  assert.match(service, /"timeout_" \+ timeoutSeconds \+ "s"/);
  assert.match(unity('HSD/Scripts/IAP/IAPManager.cs'), /"no_response: timeout_15s"/);

  const gateway = unity('USW/Scripts/OutGame/EconomyGateway.cs');
  assert.match(gateway, /InvokeServerAsync\(request, first \? AppInitialization\.SlowResponseSeconds : 15\)/);
  // 로그인 첫 스냅샷은 멈춘 대기열이 없을 때 한 번만 더 보낸다(반복문 금지, 뒤끝 요금 규칙 R3).
  assert.match(gateway, /if \(first && EconomyRetryGate\.CanRepeatRead\([^\n]*!Retry\.Halted[^\n]*OwnsSession\(generation\)\)\s*\{[^}]*InvokeServerAsync\(Request\("economy_snapshot"\), AppInitialization\.SlowResponseSeconds\);\s*\}/);
  assert.match(gateway, /InvokeServerAsync\(Request\("round_reward_status"\), AppInitialization\.SlowResponseSeconds\)/);
  assert.equal(gateway.match(/SlowResponseSeconds/g).length, 3);

  for (const file of ['USW/Scripts/OutGame/AccountDocument.cs', 'USW/Scripts/PeriodData/PeriodDataManager.cs', 'USW/Scripts/OutGame/PlayerDataController.cs'])
    assert.match(unity(file), /CancelAfterSlim\(TimeSpan\.FromSeconds\(AppInitialization\.SlowResponseSeconds\)/, file);
  // 신규 계정은 조회·생성·재조회가 이어진다. 요청마다 같은 제한을 새로 받는다.
  const rows = unity('USW/Scripts/OutGame/BackendGameData.cs');
  assert.equal(rows.match(/owner != Backend\.UserInDate\) \{ onComplete\?\.Invoke\(null\); return; \}\s*OnLoadResponse\?\.Invoke\(\);/g)?.length, 2);
  const account = unity('USW/Scripts/OutGame/PlayerDataController.cs');
  const load = account.slice(account.indexOf('private async UniTaskVoid LoadAsync'), account.indexOf('public bool AcceptServerAfterConflict'));
  assert.match(load, /_backendData\.OnLoadResponse = RestartLimit;/);
  // 행을 받으면 바로 해제한다. 스냅샷을 기다리던 이전 시도가 끝나며 새 시도의 콜백을 지우면 안 된다.
  const release = load.indexOf('finally { _backendData.OnLoadResponse = null; timer.Dispose(); }');
  assert.ok(release > 0 && release < load.indexOf('AcceptLoadedRow') && release < load.indexOf('EconomyGateway.RefreshAsync'));
  // 서버 시간을 못 받으면 로그인이 실패한다. 앱 복귀 때의 재동기화는 짧은 기본값을 쓴다.
  assert.match(unity('HSD/Scripts/Data/DailyManager.cs'), /SyncAsync\(CancellationToken\.None, AppInitialization\.SlowResponseSeconds\)/);

  // 로그인 중 첫 저장만 길게 기다리고 평소 저장은 화면을 오래 붙잡지 않는다.
  const period = unity('USW/Scripts/PeriodData/PeriodDataManager.cs');
  assert.match(period, /public UniTask SaveAsync\(\) => SaveAsync\(15\);/);
  assert.match(period, /if \(IsDirty\) await SaveAsync\(AppInitialization\.SlowResponseSeconds\);/);
});

test('boot reveals the lobby before preloading research and avoids repeating the Play update check after login choice', () => {
  const unity = relative => read('../../../Assets/WorkSpace/' + relative);
  const presenter = unity('HSD/Scripts/UI/Boot/AppStartupPresenter.cs');
  const startup = presenter.slice(presenter.indexOf('private async UniTask LoadStartupAsync'), presenter.indexOf('private async UniTask PreloadResearchAsync'));
  const lobby = startup.slice(startup.indexOf('if (_view.IsShopTest || _tutorialProgress.IsCompleted)'), startup.indexOf('boot_tutorial'));
  assert.doesNotMatch(lobby, /beforeLoad:/);
  assert.match(lobby, /await _scenes\.TransitionToSceneAsync\(_view\.LobbyScene, afterLoad:.*Debug\.Log\(\$"\[BootTiming\] lobby shown[^;]*;\s*if \(!_view\.IsShopTest\)\s*PreloadResearchAsync\([^;]*\.Forget\(\);/s);
  assert.match(startup, /if \(!_view\.IsShopTest\s*&& _startLogin == AppInitialization\.StartLogin\.Remembered\s*&& SceneManager\.GetActiveScene\(\)\.name == AppLoadingScreen\.BootSceneName\)\s*\{\s*var updateAvailable = await HasPlayUpdateAsync\(token\);/);
  assert.ok(startup.indexOf('await HasPlayUpdateAsync(token)') < startup.indexOf('_initialization.NeedsLoginChoice()'));

  const research = unity('USW/Scripts/OutGame/Research/ResearchSaveService.cs');
  const preload = research.slice(research.indexOf('UniTask PreloadAsync'), research.indexOf('public ResearchSaveSession GetSession'));
  assert.match(preload, /var generation = _account\.Generation;\s*await UniTask\.NextFrame\(cancellationToken: token\);\s*if \(generation != _account\.Generation\) return;/);
  assert.match(preload, /foreach \(var tree in _charts\.Trees\)\s*\{\s*if \(generation != _account\.Generation\) return;\s*await GetSession\(accountKey, tree, null\)\.LoadAsync\(token\);/);
});

test('the login limit counts silence, so slow answers in a row still finish', () => {
  const unity = relative => read('../../../Assets/WorkSpace/' + relative);
  const boot = unity('HSD/Scripts/CoreSystem/AppInitialization.cs');
  const player = unity('HSD/Scripts/Data/Global/Player.cs');
  const core = boot.slice(boot.indexOf('private async UniTask InitializeCoreAsync'), boot.indexOf('private static async UniTask CaptureAsync'));
  // 인증은 요청별 제한이 없어 짧게 두고, 로그인 뒤에는 요청별 제한이 먼저 걸리도록 넉넉히 둔다.
  assert.match(core, /var limit = TimeSpan\.FromSeconds\(2 \* SlowResponseSeconds\);/);
  assert.match(core, /limit = TimeSpan\.FromSeconds\(4 \* SlowResponseSeconds\);[^\n]*\n\s*RestartLimit\(\);/);
  // 끝난 시도가 해제된 타이머를 다시 만들지 않는다.
  assert.match(core, /void RestartLimit\(\)\s*\{\s*if \(timeout\.IsCancellationRequested\) return;\s*timer\.Dispose\(\);/);
  assert.match(core, /finally \{ timer\.Dispose\(\); _operation = null; \}/);
  // 인증 응답, 로그인 완료, 계정 데이터 단계, 서버 펑션 응답이 각각 다시 세게 한다.
  assert.equal(core.match(/RestartLimit\(\);/g).length, 7);
  assert.match(core, /var found = await exists\.Task[^\n]*\n\s*RestartLimit\(\);/);
  assert.match(core, /var response = await login\.Task\.AttachExternalCancellation\(token\);\s*RestartLimit\(\);/);
  // 계정을 비운 뒤 도착한 응답이 끝난 시도의 해제된 제한을 건드리지 않는다.
  assert.match(player.slice(player.indexOf('public static void ClearAll')), /_initializingOwner = null; _onInitializationStep = null;/);
  assert.match(core, /Player\.InitializeAsync\(tables\.Task, RestartLimit\)/);
  assert.match(player, /throw new OperationCanceledException\(\);\s*ReportInitializationProgress\(\);/);
  assert.match(unity('HSD/Scripts/IAP/DiamondPurchaseService.cs'), /await done\.Task\.AttachExternalCancellation\(timeout\.Token\);\s*Player\.ReportInitializationProgress\(\);/);
  // 로그인에서 기다리는 응답에 더 짧은 제한이 남아 있으면 늦은 응답이 다시 실패가 된다.
  const login = player.slice(player.indexOf('public static UniTask InitializeAsync'), player.indexOf('public static void ClearAll'));
  assert.doesNotMatch(login + core, /FromSeconds\(\d+\)/);
});

test('a remembered Google login that cannot be restored silently asks for the account', () => {
  const boot = read('../../../Assets/WorkSpace/HSD/Scripts/CoreSystem/AppInitialization.cs');
  const remembered = boot.slice(boot.indexOf('else if (identityLogin)'), boot.indexOf('else if (GoogleAccountAuth.PrefersGoogleLogin)'));
  // 화면 없는 인증은 NoCredential로 끝나면 재시도해도 같다. 실패하거나 게임 계정이 없으면 계정 선택창으로 한 번만 더 받는다.
  assert.match(remembered, /for \(bool pick = recoveringSwitch \|\| restoredSession \|\| start == StartLogin\.Google; ; pick = true\)/);
  assert.match(remembered, /RequestIdTokenAsync\(pick, token\)/);
  assert.match(remembered, /if \(linked \|\| pick\) break;/);
  // 다른 계정의 세션이 남아 있으면 그대로 쓰지 않는다. 그대로 쓰면 재시도가 계속 계정 불일치로 끝난다.
  assert.match(remembered, /if \(restoredSession && IsRememberedOwner\) login\.TrySetResult\(restored\);/);
  assert.match(boot, /IsRememberedOwner =>\s*string\.IsNullOrEmpty\(GoogleAccountAuth\.IdentityOwner\) \|\| GoogleAccountAuth\.IdentityOwner == Backend\.UserInDate;/);
  // 통신·서버·점검 오류는 계정 문제가 아니다. 선택창을 띄우지 않고 응답 사유로 끝낸다(요금 규칙 R3).
  assert.match(boot, /IsSessionGone\(BackendReturnObject response\) =>\s*response\.StatusCode == 410\s*\|\| response\.StatusCode == 401 && !response\.IsMaintenanceError\(\)\s*\|\| response\.StatusCode == 400 && !response\.IsClientRequestFailError\(\);/);
  assert.ok(remembered.indexOf('if (!IsSessionGone(restored)) throw') > 0 && remembered.indexOf('if (!IsSessionGone(restored)) throw') < remembered.indexOf('RequestIdTokenAsync'));
  assert.match(remembered, /linked = found\.StatusCode == 200;\s*if \(!linked && found\.StatusCode != 204\) throw/);
  // 계정 확인 없이 로그인하거나 새 게스트를 만들지 않는다.
  assert.ok(remembered.indexOf('if (!linked) throw') > 0 && remembered.indexOf('if (!linked) throw') < remembered.indexOf('AuthorizeFederation'));
  assert.doesNotMatch(remembered, /GuestLogin/);
  assert.match(boot, /if \(!recoveringSwitch && !IsRememberedOwner\)\s*throw/);
});

test('boot failure offers login selection without clearing the remembered account', () => {
  const boot = read('../../../Assets/WorkSpace/HSD/Scripts/CoreSystem/AppInitialization.cs');
  const screen = read('../../../Assets/WorkSpace/HSD/Scripts/CoreSystem/AppLoadingScreen.cs');
  const presenter = read('../../../Assets/WorkSpace/HSD/Scripts/UI/Boot/AppStartupPresenter.cs');
  assert.match(presenter, /if \(!_view\.IsShopTest && SceneManager\.GetActiveScene\(\)\.name == AppLoadingScreen\.BootSceneName\s*&& \(_initialization\.CanUseGoogle \|\| _initialization\.CanUseGuest\)\)\s*_view\.ShowLoginReturn\(\)/);
  assert.match(presenter, /_initialization\.RequireReload\(\);\s*ShowLoginChoice\(\);/);
  assert.match(screen, /ShowSecondaryButton\("boot_btn_login", _presenter\.PressLoginReturn\)/);
  assert.match(screen, /ShowSecondaryButton\("boot_btn_guest", _presenter\.PressGuest\)/);
  assert.match(boot, /if \(!recoveringSwitch && start != StartLogin\.Google\)/);
  assert.match(boot, /if \(!recoveringSwitch && !IsRememberedOwner\)/);
  const firstGoogle = boot.slice(boot.indexOf('if (firstGoogle)'), boot.indexOf('else if (identityLogin)'));
  assert.match(firstGoogle, /if \(!string\.IsNullOrEmpty\(Backend\.BMember\.GetGuestID\(\)\)\)\s*throw new InvalidOperationException\(L10n\.Get\("account_logout_need_link"\)\)/);
  assert.ok(firstGoogle.indexOf('GetGuestID()') < firstGoogle.indexOf('RequestIdTokenAsync'));
  assert.doesNotMatch(presenter, /ForgetLogin\(|DeleteGuestInfo\(|ForgetGoogleLogin\(/);
});

test('a cancelled round reward load cannot overwrite the newer result', () => {
  const presenter = read('../../../Assets/WorkSpace/HSD/Scripts/UI/Lobby/LobbyBattlePresenter.cs');
  const load = presenter.slice(presenter.indexOf('private async UniTaskVoid LoadRewardsAsync'), presenter.indexOf('private async UniTaskVoid ClaimRewardAsync'));
  assert.match(load, /catch \(Exception error\) \{\s*if \(source != _rewardLoad\) return;/);
  assert.match(load, /LoadRoundRewardStatusAsync\(player, token\)/);
  // 응답을 잔액·수령 목록에 반영하기 전에 취소 여부를 본다.
  const gateway = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/EconomyGateway.cs');
  const status = gateway.slice(gateway.indexOf('LoadRoundRewardStatusAsync(PlayerDataController'), gateway.indexOf('string ClaimRequestId'));
  assert.ok(status.indexOf('token.IsCancellationRequested') > 0);
  assert.ok(status.indexOf('token.IsCancellationRequested') < status.indexOf('ApplyEconomySnapshot'));
});

test('round rewards show at once and commit with the spend batch', () => {
  const unity = relative => read('../../../Assets/WorkSpace/' + relative);
  assert.match(read('Function.cs'), /snapshot\["spendBatchActions"\] = new JArray\(SpendBatch\.Actions\);/);
  const gateway = unity('USW/Scripts/OutGame/EconomyGateway.cs');
  assert.match(gateway, /response\["spendBatchActions"\] as JArray\)/);
  const player = unity('USW/Scripts/OutGame/PlayerDataController.cs');
  const claim = player.slice(player.indexOf('public bool ClaimRoundReward('), player.indexOf('UniTask<bool> GrantRewardAsync'));
  // 어느 경로도 서버 응답이나 저장을 기다리지 않는다(R5).
  assert.match(claim, /if \(EconomyGateway\.Enabled\)\s*return HasServerRoundRewardClaims && ServerBestRoundNormal >= reward\.Round && Spend\.Claim\(SpendQueue\.RoundRewardClaim, reward\.RewardKey,/);
  assert.doesNotMatch(claim, /await|SaveAsync\(/);
  // 대기 중인 수령도 받은 것으로 보이고, 투영을 지우기 전에 확정 키를 남긴다(거절된 묶음은 앞부분만).
  assert.match(player, /IsServerRoundRewardClaimed\(string key\) => Spend\.HasClaim\(SpendQueue\.RoundRewardClaim, key\);/);
  const queue = unity('USW/Scripts/OutGame/SpendQueue.cs');
  // 전송 결과를 모르는 InFlight도 포함해야 재시작 뒤 같은 보상이 다시 열려 보이지 않는다.
  assert.match(queue, /HasClaim\(string operation, string key\) =>[^;]*session\.Claimed\.Contains\(\(operation, key\)\)[^;]*Journal\.InFlight\.Concat\(session\.Journal\.Queued\)/);
  assert.match(queue, /journal\.Rejection is "reward_not_found" or "mission_not_found"\) GGD\.BackendCharts\.BackendChartReader\.RequestRefresh\(\);/);
  assert.match(queue, /MarkClaimed\(session, journal\.InFlight\.Count\);\s*journal\.InFlight\.Clear\(\);/);
  const rejected = queue.slice(queue.indexOf('SpendSendPlan.RefusedAt('), queue.indexOf('outcome = "rejected";'));
  assert.ok(rejected.indexOf('MarkClaimed(session, index);') > 0);
  assert.ok(rejected.indexOf('MarkClaimed(session, index);') < rejected.indexOf('journal.InFlight.Clear();'));
  // 늦은 조회 응답이 확정된 수령을 지우지 않는다: 수령 목록은 세션이 바뀔 때만 비운다.
  assert.match(queue, /private sealed class Session[\s\S]*?readonly HashSet<\(string Operation, string Key\)> Claimed = new\(\);/);
  assert.doesNotMatch(queue, /Claimed\.(?:Clear|Remove)/);
  // 묶음을 지원하지 않는 배포된 펑션에는 같은 행동을 단건으로 보낸다. 판정은 cs:queue-retry가 검사한다.
  assert.match(queue, /SpendSendPlan\.Take\(journal\.Queued\.ConvertAll\(item => item\.Operation\), session\.Batched, MaxItems\)/);
  assert.match(queue, /EconomyGateway\.Request\(alone \? journal\.InFlight\[0\]\.Operation : "spend_batch"\)/);
  assert.match(queue, /SpendSendPlan\.RefusedAt\(status, \(int\?\)response\?\["index"\], journal\.InFlight\.Count\) is int index/);
  // 받은 뒤에는 보상 획득창을 띄운다.
  assert.match(unity('HSD/Scripts/UI/Lobby/LobbyBattlePresenter.cs'), /if \(_playerData\.ClaimRoundReward\(reward\)\)\s*AppPopups\.ShowRewardsAsync\(/);
});

test('a mission claim uses the same queue and the amounts the server reported', () => {
  const unity = relative => read('../../../Assets/WorkSpace/' + relative);
  const player = unity('USW/Scripts/OutGame/PlayerDataController.cs');
  const claim = player.slice(player.indexOf('internal bool ClaimServerMission('), player.indexOf('// characters: {"unit:1000"'));
  assert.match(claim, /m\.Claimed \|\| m\.Progress < m\.Target\) return false;/);
  assert.match(claim, /return Spend\.Claim\(SpendQueue\.MissionClaim, m\.TargetId,/);
  assert.match(unity('HSD/Scripts/UI/Lobby/AttendancePresenter.cs'), /if \(EconomyGateway\.Enabled\) _missions = Array\.ConvertAll\(_missions, Player\.PlayerData\.WithServerMission\);/);
  // 이벤트가 끝나면 수령이 막히므로 다음 Tick에 보낸다. 재시도 대기는 건너뛰지 않는다.
  const queue = unity('USW/Scripts/OutGame/SpendQueue.cs');
  assert.match(queue, /\[MissionClaim\] = \("claimTargetId", true\)/);
  assert.match(queue, /if \(claim\.Soon\) session\.NextFlush = 0;/);
  assert.match(queue, /if \(!EconomyGateway\.Retry\.CanSend\(batch, Time\.realtimeSinceStartupAsDouble\)\) return;/);
});

// ── 새 서버 저장이 정해진 구조를 벗어나지 않게 ────────────────
// 재화: 앱은 SpendQueue(소비·수령)·ResearchUpgradeQueue(강화)·전투 정산 저널로만 보낸다. 서버는 SpendBatch.Handlers에 한 줄.
// 재화가 아닌 계정 데이터: AccountDocument나 PeriodDataManager를 Player에 등록한다. 뒤끝 테이블을 직접 쓰지 않는다.

const workspace = new URL('../../../Assets/WorkSpace/', import.meta.url);
const unityFiles = fs.readdirSync(workspace, { recursive: true }).map(name => name.replaceAll('\\', '/')).filter(name => name.endsWith('.cs'))
  .map(name => ({ name, code: fs.readFileSync(new URL(encodeURI(name), workspace), 'utf8') }));
const filesWith = pattern => unityFiles.filter(file => pattern.test(file.code)).map(file => file.name).sort();

test('server functions are called only by the queues and the economy gateway', () => {
  assert.deepEqual(filesWith(/\b(?:BFunc|InvokeFunction)\b/), ['HSD/Scripts/IAP/DiamondPurchaseService.cs']);
  assert.deepEqual(filesWith(/\bInvokeServerAsync\b/), ['HSD/Scripts/IAP/DiamondPurchaseService.cs', 'HSD/Scripts/Research/ResearchUpgradeQueue.cs',
    'USW/Scripts/OutGame/EconomyGateway.cs', 'USW/Scripts/OutGame/SpendQueue.cs']);

  // 재화를 쓰거나 받는 새 행동을 단건 요청으로 만들면 여기서 걸린다. SpendQueue.Claims나 새 Item으로 넣는다.
  // 요청은 Request(행동)으로만 만들고, 행동 자리에 올 수 있는 식을 모두 적어 둔다.
  const gateway = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/EconomyGateway.cs');
  const queue = read('../../../Assets/WorkSpace/USW/Scripts/OutGame/SpendQueue.cs');
  const args = (code, name) => [...new Set([...code.matchAll(new RegExp(`(?<![A-Za-z])${name}\\(((?:[^()]|\\([^()]*\\))*)\\)`, 'g'))]
    .map(match => match[1].trim()).filter(arg => arg && !/^(?:string operation|\s*PlayerDataController balances)/.test(arg)))].sort();
  assert.deepEqual(args(gateway, 'Request'), ['"economy_snapshot"', '"mission_status"', '"round_reward_status"', '"stamina_refill"', 'operation',
    'settle ? "battle_settle" : "battle_ad_bonus"', 'string.IsNullOrEmpty(pending.Day) ? "buy_exchange" : "buy_daily"'].sort());
  assert.deepEqual(args(gateway, 'LoadMailAsync'), ['balances, "coupon_list"', 'balances, "mail_list"']);
  assert.deepEqual(args(gateway, 'ClaimMailAsync'), ['balances, "coupon_claim", postId', 'balances, "mail_claim", postId']);
  assert.equal(gateway.match(/[^A-Za-z]Request\(operation\)/g).length, 2); // 위 우편·쿠폰 두 함수
  assert.deepEqual(args(queue, 'EconomyGateway\\.Request'), ['alone ? journal.InFlight[0].Operation : "spend_batch"']);
  assert.deepEqual(args(read('../../../Assets/WorkSpace/HSD/Scripts/Research/ResearchUpgradeQueue.cs'), 'EconomyGateway\\.Request'), ['"upgrade_batch"']);
  assert.equal(gateway.match(/new Param\b/g).length, 1);
  assert.doesNotMatch(queue, /new Param\b/);
  // 예전 앱이 남긴 단건 교환·충전은 저장된 요청만 확정한다. 새 요청 ID는 대기열만 만든다.
  const legacy = gateway.slice(gateway.indexOf('UniTask<bool> FlushLegacyWalletAsync('), gateway.indexOf('private sealed class PendingEntry'));
  for (const name of ['buy_exchange', 'buy_daily', 'stamina_refill']) assert.equal(gateway.split(`"${name}"`).length, legacy.split(`"${name}"`).length, name);
  assert.doesNotMatch(gateway, /Guid\.NewGuid/);
});

test('every server operation is classified by how the app confirms it', () => {
  const resolve = name => {
    if (name.startsWith('"')) return name.slice(1, -1);
    const [type, field] = name.split('.');
    return read(type + '.cs').match(new RegExp(`const string (?:\\w+ = "[^"]*", )*${field} = "([^"]+)"`))[1];
  };
  const entry = read('Function.cs');
  const names = entry.match(/if \(operation is ("economy_snapshot"[\s\S]*?)\)\s*\{/)[1].split(/\s+or\s+/).map(name => name.trim());
  const list = names.map(resolve);
  const handlers = read('SpendBatch.cs').match(/Handlers = new\(StringComparer\.Ordinal\)\s*\{([\s\S]*?)\n    \};/)[1];
  const batched = [...handlers.matchAll(/^        \[([^\]]+)\] =/gm)].map(match => resolve(match[1]));
  const single = ['spend_batch', 'upgrade_batch', // 대기열
    'character_upgrade', // 이전 앱만 부르는 단건
    'battle_settle', 'battle_ad_bonus', // 정산 저널
    'mail_claim', 'coupon_claim', // 화면이 확정을 기다리는 수령
    'economy_snapshot', 'mail_list', 'coupon_list', 'round_reward_status', 'mission_status']; // 조회
  // 새 행동은 SpendBatch.Handlers에만 넣으면 된다(앱이 spendBatchActions를 보고 묶음으로 보낸다).
  // 단건으로도 받아야 하는 이유가 있을 때만 Function.cs 목록·분기와 위 분류에 더한다.
  assert.deepEqual(list.filter(name => !batched.includes(name) && !single.includes(name)), []);
  assert.deepEqual(single.filter(name => !list.includes(name)), []);
  // 목록에만 있고 분기가 없는 행동은 상점 구매로 떨어진다.
  assert.deepEqual(names.filter(name => !entry.includes(`if (operation == ${name})`)).sort(), ['"buy_daily"', '"buy_exchange"', '"economy_snapshot"']);
});

test('account tables are written only by the shared stores', () => {
  assert.deepEqual(filesWith(/\bBackend\.PlayerData\b|\bGameData\.(?!Get)\w+/), [
    'HSD/Scripts/Shop/DailyShopManager.cs', 'HSD/Scripts/Shop/DynamicShop/DynamicShopDataManager.cs', // 서버 경제 이전 상점 기록
    'USW/Scripts/OutGame/AccountJsonStore.cs', 'USW/Scripts/OutGame/BackendGameData.cs', 'USW/Scripts/OutGame/RoundRecordBackendStore.cs',
    'USW/Scripts/PeriodData/PeriodDataManager.cs']);
});

test('every account document is loaded, saved and cleared with the account', () => {
  const player = read('../../../Assets/WorkSpace/HSD/Scripts/Data/Global/Player.cs');
  const declared = /\bstatic (?:readonly )?(?:AccountDocument|(?:GGD\.Periods\.)?PeriodDataManager)<[^\n]*?> (\w+)/g;
  const names = [...player.matchAll(declared)].map(match => match[1]);
  for (const name of ['Characters', 'DailyData', 'LobbyProgress', 'WeeklyData']) assert.ok(names.includes(name), name);
  // 강화 저장소는 스스로 불러오고 저장하며, 계정 정리 신호(Player.OnAccountCleared)로 비운다.
  assert.deepEqual(filesWith(/(?:AccountDocument|PeriodDataManager)<[^\n]*?> \w+(?: \{ get;| =|;)/), ['HSD/Scripts/Data/Global/Player.cs', 'USW/Scripts/OutGame/Research/BackendResearchSaveStore.cs']);
  const load = player.slice(player.indexOf('UniTaskVoid InitializeCoreAsync('), player.indexOf('private static void RequireCurrentInitialization'));
  const clear = player.slice(player.indexOf('public static void ClearAll('), player.indexOf('public static UniTask UpdateDirtyDataAsync('));
  const saved = player.match(/Global\.IClearable\[\] managers = \{([\s\S]*?)\};/)[1].split(',').map(name => name.trim());
  for (const name of names) {
    assert.ok(load.includes(`${name}.InitializeAsync()`), name + ' is loaded');
    assert.ok(clear.includes(`${name}.Clear();`), name + ' is cleared');
    assert.ok(saved.includes(name), name + ' is saved');
  }
});

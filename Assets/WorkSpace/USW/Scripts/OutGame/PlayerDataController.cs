using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// <summary>Account balances, durable absolute-save retries, recovery and UI notifications.</summary>
public class PlayerDataController : IDisposable, Global.IClearable
{
    private PlayerData _data;
    private bool _characterPurchase;
    private (long Revision, int Diamond, int Gold, int Essence, bool RemoveAds, List<RewardOwnedEntry> Items,
        int Stamina, int Visits, int Claims, string VisitDay, string ClaimDay, long StaminaAt)? _economySnapshot;
    internal AttendanceConfig.Reward[] ServerAttendanceRewards { get; private set; }
    internal int ServerAttendanceClaims => _economySnapshot?.Claims ?? 0;
    private string _economyShopDay;
    private Newtonsoft.Json.Linq.JObject _economyShopPurchases;
    private Newtonsoft.Json.Linq.JObject _economyPackageCounts;
    private string _economyUpgradeBatch; // 서버에 마지막으로 반영된 upgrade_batch ID
    private Newtonsoft.Json.Linq.JObject _economyUpgrades;
    private Dictionary<string, int> _economyCharacterLevels = new();
    private Dictionary<string, int> _displayCharacterLevels = new();
    /// <summary>서버 경제 빌드의 캐릭터 강화 레벨(서버 레벨 + 확정 대기 중인 강화). 기록이 없으면 1레벨.</summary>
    internal int CharacterLevel(string id) => id != null && _displayCharacterLevels.TryGetValue(id, out int level) ? level : 1;
    internal IEnumerable<KeyValuePair<string, int>> CharacterLevels => _displayCharacterLevels;
    // accountProgress: 서버가 battle_settle에서 정산한 계정 레벨·EXP와 NORMAL 최고 라운드. 구형 서버 응답에는 없다(null).
    private (int Level, int Exp, int BestRoundNormal)? _economyAccountProgress;
    /// <summary>서버 경제 빌드의 라운드 보상 판정 기록. 서버 기록이 없으면 null.</summary>
    internal int? ServerBestRoundNormal => _economyAccountProgress?.BestRoundNormal;
    /// <summary>round_reward_status를 받은 뒤에만 수령 여부를 안다(세션이 바뀌면 다시 조회).</summary>
    internal bool HasServerRoundRewardClaims { get; private set; }
    /// <summary>서버가 확정한 수령과 확정을 기다리는 수령.</summary>
    internal bool IsServerRoundRewardClaimed(string key) => Spend.HasClaim(SpendQueue.RoundRewardClaim, key);
    // mission_status: 미션 키별 서버 수령 대상 ID·진행·목표·보상·수령 여부. 받기 전에는 null.
    private Dictionary<string, (string TargetId, double Progress, double Target, GGD.Events.MissionReward[] Rewards, bool Claimed)> _serverMissions;
    internal bool HasServerMissions => _serverMissions != null;
    /// <summary>보호 빌드 미션 표시용 서버 진행. 현재 기간에 서버 대상이 없으면 null.</summary>
    internal GGD.Events.SavedMission ServerMission(string missionKey) =>
        _serverMissions != null && missionKey != null && _serverMissions.TryGetValue(missionKey, out var m)
            ? new GGD.Events.SavedMission { missionKey = missionKey, progress = m.Progress,
                claimed = m.Claimed || Spend.HasClaim(SpendQueue.MissionClaim, m.TargetId) } : null;
    /// <summary>목표와 보상을 서버 값으로 바꾼 미션. 버튼 판정·표시 금액·즉시 반영 금액이 서버 지급과 같아진다. 서버 대상이 없으면 그대로.</summary>
    internal GGD.Events.MissionDefinition WithServerMission(GGD.Events.MissionDefinition mission) =>
        _serverMissions != null && _serverMissions.TryGetValue(mission.MissionKey, out var m)
            ? new GGD.Events.MissionDefinition { MissionType = mission.MissionType, MissionKey = mission.MissionKey, EventKey = mission.EventKey,
                Name = mission.Name, DataKey = mission.DataKey, Period = mission.Period, Target = m.Target, Rewards = m.Rewards } : mission;
    private JObject _deferredSpendSnapshot;
    internal SpendQueue Spend { get; }
    internal bool HasEconomySnapshot => IsReady && _economySnapshot.HasValue;
    internal int EconomyShopCount(string day, int offerId)
    {
        if (!HasEconomySnapshot) return 0;
        int count = day == _economyShopDay
            ? (int?)_economyShopPurchases[offerId.ToString(System.Globalization.CultureInfo.InvariantCulture)] ?? 0 : 0;
        foreach (var item in Spend.Projected)
            if (item.Operation == "buy_daily" && item.Day == day && item.OfferId == offerId) count++;
        return count;
    }
    internal int DisplayedEssence =>
        _data?.RewardInventory?.Owned.Find(item => item.Type == RewardType.Currency && item.TargetId == (int)RewardCurrency.Essence)?.Count ?? 0;
    private BackendGameData _backendData;
    private CancellationTokenSource _sessionCts;
    private UniTaskCompletionSource<bool> _save;
    private readonly Func<string> _accountProvider;
    private readonly Func<long> _clock;
    private readonly bool _externalClock;
    private double _nextClockSync;
    private readonly string _journalPrefix;
    private string _account;
    private string _confirmedSaveId = "";
    private readonly System.Collections.Generic.List<string> _attemptedSaveIds = new();
    private double _retryAfter;
    private int _failureCount;
    private int _generation;
    private int _resumeRequest;
    internal int SessionGeneration => _generation;
    internal bool OwnsSession(int generation) => Matches(generation);
    private long _revision;
    private AccountProgressionConfig _accountProgression;
    private const int SaveTimeoutSeconds = 15;
    private const int RetryDelaySeconds = 30;
    private const int ClockRetrySeconds = 30;

    /// <summary>Uses current authentication and BACKND server time by default; tests supply isolated owners and clocks.</summary>
    public PlayerDataController(Func<string> accountProvider = null, Func<long> clock = null, string journalPrefix = "PlayerData.Pending.v1.")
    {
        _accountProvider = accountProvider ?? (() => Backend.UserInDate);
        _externalClock = clock != null; _clock = clock ?? (() => ServerClock.UtcNowSeconds);
        _journalPrefix = journalPrefix;
        Spend = new SpendQueue(this);
    }
    /// <summary>Natural recovery runs only on trusted time: a supplied test clock, or a synced server clock.</summary>
    private bool ClockReady => _externalClock || ServerClock.IsSynced;
    private async UniTask SyncClockAsync()
    {
        if (_externalClock) return;
        _nextClockSync = Time.realtimeSinceStartupAsDouble + ClockRetrySeconds;
        try { await ServerClock.SyncAsync(_sessionCts?.Token ?? CancellationToken.None); }
        catch (OperationCanceledException) { }
    }
    /// <summary>Current state, null before load/after logout.</summary>
    public PlayerData Data => _data;
    /// <inheritdoc />
    public bool IsDirty { get; set; }
    /// <summary>A newer server save conflicts with a local pending snapshot.</summary>
    public bool HasSaveConflict { get; private set; }
    /// <summary>User-facing synchronization status.</summary>
    public string SaveStatus => SaveStatusKey.Length == 0 ? "" : L10n.Get(SaveStatusKey);
    /// <summary>저장 상태 문구의 키. 알릴 것이 없으면 빈 문자열이다. 상태를 비교할 때는 문구 대신 이 값을 쓴다.</summary>
    public string SaveStatusKey { get; private set; } = "";
    /// <summary>Whether authenticated balances can be changed.</summary>
    public bool IsReady => !_characterPurchase && _data != null && _account == _accountProvider() && !string.IsNullOrEmpty(_account) && !HasSaveConflict;
    /// <summary>Profile refresh callback.</summary>
    public Action<PlayerData> OnPlayerProfilePopupUpdated;
    /// <summary>Balance/profile refresh callback.</summary>
    public Action<PlayerData> OnUpdateUI;
    /// <summary>Recovery countdown; zero hides the timer.</summary>
    public Action<int> OnStaminaRecoveryTimer;
    /// <summary>Account presentation settings changed/cleared.</summary>
    public event Action OnPresentationSettingsChanged;
    /// <summary>Synchronization status changed.</summary>
    public event Action OnSaveStatusChanged;
    /// <summary>Compatibility field for older test tools; production costs are always enforced.</summary>
    public static bool DebugSkipStaminaCost = false;
    /// <summary>Existing Player.Inject boundary.</summary>
    public void Inject(BackendGameData backendData) => _backendData = backendData;
    /// <summary>Root supplies the build-time account curve before loading. Test controllers may supply their own config.</summary>
    public void ConfigureAccountProgression(AccountProgressionConfig config)
    { config.Validate(); _accountProgression = config; }
    /// <summary>Loads the account, reconciles its journal and starts real-time recovery/retry.</summary>
    public async UniTask InitalizeAsync()
    {
        var completion = new UniTaskCompletionSource();
        InitData(() => completion.TrySetResult());
        // 서버 시간은 계정 조회와 무관하므로 같이 요청한다(InitData가 만든 세션 토큰 사용).
        var clock = SyncClockAsync();
        int generation = _generation;
        await completion.Task;
        if (!IsReady) return;
        await clock;
        // Clear()의 세션 취소가 _data를 비우기 전에 여기를 재개할 수 있다.
        if (!Matches(generation) || !IsReady) return;
        bool ownershipChanged = false;
        foreach (var entry in _data.RewardInventory.Owned)
            if (entry.Type == RewardType.Unit && entry.Count > 1) { entry.Count = 1; ownershipChanged = true; }
        if (ownershipChanged) SaveAndRefresh();
        RecoverStamina();
        if (IsDirty) await TrySaveAsync();
    }
    /// <summary>Invalidates callbacks while retaining the owner's pending journal on disk.</summary>
    public void Clear()
    {
        EconomyGateway.Retry.Reset();
        _generation++; _characterPurchase = false; _economySnapshot = null; _economyUpgrades = null; _economyUpgradeBatch = null; _economyCharacterLevels = new(); _displayCharacterLevels = new();
        _economyAccountProgress = null; HasServerRoundRewardClaims = false; _serverMissions = null;
        _economyShopDay = null; _economyShopPurchases = null; _economyPackageCounts = null;
        _deferredSpendSnapshot = null;
        ServerAttendanceRewards = null;
        _sessionCts?.Cancel(); _sessionCts?.Dispose(); _sessionCts = null;
        _save?.TrySetResult(false); _save = null;
        _data = null; _account = null; IsDirty = false; HasSaveConflict = false;
        _attemptedSaveIds.Clear(); _failureCount = 0; _retryAfter = 0;
        _backendData?.ClearSession();
        SetStatus(""); RefreshUI(null); OnStaminaRecoveryTimer?.Invoke(0);
    }
    /// <inheritdoc />
    public void Dispose() => Clear();
    /// <summary>Loads the authenticated account; failed reads never fabricate zero balances.</summary>
    public void InitData(Action onCompleted = null)
    {
        Clear(); _account = _accountProvider();
        if (_backendData == null || string.IsNullOrEmpty(_account)) { SetStatus("save_need_login"); onCompleted?.Invoke(); return; }
        _sessionCts = new CancellationTokenSource();
        LoadAsync(_generation, onCompleted, _sessionCts.Token).Forget();
    }
    private async UniTaskVoid LoadAsync(int generation, Action done, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            SetStatus("save_loading");
            var completion = new UniTaskCompletionSource<PlayerData>();
            PlayerData value;
            IDisposable StartLimit() => timeout.CancelAfterSlim(TimeSpan.FromSeconds(AppInitialization.SlowResponseSeconds), DelayType.Realtime);
            var timer = StartLimit();
            void RestartLimit() { timer.Dispose(); timer = StartLimit(); Player.ReportInitializationProgress(); }
            try
            {
                _backendData.OnLoadResponse = RestartLimit;
                _backendData.GameDataGet(row => completion.TrySetResult(row));
                value = await completion.Task.AttachExternalCancellation(timeout.Token);
            }
            finally { _backendData.OnLoadResponse = null; timer.Dispose(); }
            if (!Matches(generation)) return;
            if (value == null) { SetStatus("save_load_failed"); return; }
            _backendData.AcceptLoadedRow(value);
            _data = value; _confirmedSaveId = value.SaveId ?? "";
            if (SignedPrefs.HasKey(JournalKey))
            {
                PlayerDataJournal pending = null;
                try { pending = ReadJournal(value); }
                catch (ArgumentException) { HasSaveConflict = true; }
                if (pending?.Data == null || string.IsNullOrEmpty(pending.Data.SaveId)) HasSaveConflict = true;
                else if (pending.Data.SaveId == _confirmedSaveId) DeleteJournal();
                else if ((pending.BaseSaveId ?? "") == _confirmedSaveId || pending.AttemptedSaveIds?.Contains(_confirmedSaveId) == true)
                {
                    _data = pending.Data; IsDirty = true;
                    if (pending.AttemptedSaveIds != null) _attemptedSaveIds.AddRange(pending.AttemptedSaveIds);
                }
                else HasSaveConflict = true;
            }
            if (!HasSaveConflict && _accountProgression != null)
            {
                try { NormalizeAccountProgression(); }
                catch { _data = null; throw; }
            }
            SetStatus(HasSaveConflict ? "save_conflict_check" : IsDirty ? "save_retry_waiting" : "");
            RefreshUI(_data);
            if (EconomyGateway.Enabled) await EconomyGateway.RefreshAsync(this);
            if (!Matches(generation)) return;
            RecoveryLoopAsync(generation, token).Forget();
        }
        catch (Exception error)
        {
            if (Matches(generation)) { SetStatus("save_load_failed"); Debug.LogWarning("[PlayerData] " + error.Message); }
        }
        finally { done?.Invoke(); }
    }
    /// <summary>Explicit user choice to retain the loaded server state after a conflict.</summary>
    public bool AcceptServerAfterConflict()
    {
        if (!HasSaveConflict || _account != _accountProvider()) return false;
        if (_backendData.HasWriteConflict) { SetStatus("save_reconnect_first"); return false; }
        _accountProgression?.Apply(_data.PlayerLevel, _data.PlayerExp, 0, out _, out _);
        DeleteJournal(); HasSaveConflict = false; IsDirty = false;
        NormalizeAccountProgression();
        SetStatus(IsDirty ? "save_waiting" : ""); RefreshUI(_data); RecoverStamina();
        return true;
    }
    private void NormalizeAccountProgression()
    {
        // 서버 경제는 계정 레벨·EXP를 서버 스냅샷으로 표시한다. 레거시 값 정규화가 덮어쓰지 않게 한다.
        if (_accountProgression == null || _data == null || EconomyGateway.Enabled) return;
        // Preserve saved EXP through curve changes, without issuing new EXP or level-up rewards.
        _accountProgression.Apply(_data.PlayerLevel, _data.PlayerExp, 0, out int level, out int experience);
        int requirement = _accountProgression.CurrentRequiredExperience[level - 1];
        if (_data.PlayerLevel == level && _data.PlayerExp == experience && _data.MaxExp == requirement) return;
        _data.PlayerLevel = level; _data.PlayerExp = experience; _data.MaxExp = requirement;
        SaveAndRefresh();
    }
    /// <summary>Publishes current state without changing amounts.</summary>
    public void RefreshUI(PlayerData data)
    {
        if (EconomyGateway.Enabled && data != null)
        {
            long diamond = _economySnapshot?.Diamond ?? 0, gold = _economySnapshot?.Gold ?? 0, essence = _economySnapshot?.Essence ?? 0;
            int claims = ServerAttendanceClaims;
            string claimDay = _economySnapshot?.ClaimDay ?? "";
            if (_economySnapshot.HasValue)
                foreach (var item in Spend.Projected)
                {
                    diamond += item.Diamond;
                    gold += item.Gold;
                    essence += item.Essence;
                    if (item.Operation != SpendQueue.AttendanceClaim) continue;
                    claims++;
                    claimDay = _economySnapshot.Value.VisitDay ?? item.Day; // 서버도 수령일을 최신 방문일로 둔다.
                }
            // Research and character levels show the server levels plus queued upgrades; their cost is held back until the batch commits.
            var upgrades = ResearchUpgradeQueue.Display(_economyUpgrades, _economyCharacterLevels, _economyUpgradeBatch);
            data.UpgradeProgress = upgrades.Research;
            _displayCharacterLevels = upgrades.CharacterLevels;
            diamond -= upgrades.Diamond;
            gold -= upgrades.Gold;
            essence -= upgrades.Essence;
            // 환불 회수로 생긴 마이너스 잔액은 그대로 보여 준다(2026-12-09 결정).
            data.Diamond = (int)Math.Clamp(diamond, int.MinValue, int.MaxValue);
            (data.Stamina, data.LastStaminaRecoveryTime) = ServerStaminaDisplay(data);
            data.AttendanceLastVisitDay = _economySnapshot?.VisitDay ?? "";
            data.AttendanceLastDay = claimDay;
            data.AttendanceCount = claims == 0 ? 0 : (claims - 1) % AttendanceConfig.CycleDays + 1;
            data.AttendancePendingDays = (_economySnapshot?.Visits ?? 0) - claims;
            data.RewardInventory = new RewardInventory();
            if (_economySnapshot.HasValue)
                foreach (var item in _economySnapshot.Value.Items)
                    data.RewardInventory.Owned.Add(new RewardOwnedEntry { Type = item.Type, TargetId = item.TargetId, Count = item.Count });
            int inventoryEssence = data.RewardInventory.Owned.Find(item => item.Type == RewardType.Currency && item.TargetId == (int)RewardCurrency.Essence)?.Count ?? 0;
            if (essence != 0) AddEssence(data, (int)Math.Clamp(essence, int.MinValue - (long)inventoryEssence, int.MaxValue - (long)inventoryEssence));
            data.Gold = (int)Math.Clamp(gold, int.MinValue, int.MaxValue);
            if (_economyAccountProgress is { } account)
            {
                var curve = _accountProgression?.CurrentRequiredExperience;
                data.PlayerLevel = account.Level;
                data.PlayerExp = account.Exp;
                data.MaxExp = curve != null && account.Level <= curve.Length ? curve[account.Level - 1] : 0;
            }
        }
        _data = data;
        OnUpdateUI?.Invoke(data);
        OnPlayerProfilePopupUpdated?.Invoke(data);
        OnPresentationSettingsChanged?.Invoke();
    }

    internal bool ApplyEconomySnapshot(int generation, JObject snapshot, bool fromSpendBatch = false)
    {
        if (!EconomyGateway.Enabled || !IsReady || !Matches(generation) || snapshot == null) return false;
        long revision = (long?)snapshot["revision"] ?? -1;
        // 환불 회수는 잔액을 마이너스로 둘 수 있다(2026-12-09 결정). 값이 없을 때만 거절한다.
        int? diamondValue = (int?)snapshot["diamond"], goldValue = (int?)snapshot["gold"], essenceValue = (int?)snapshot["essence"];
        if (!diamondValue.HasValue || !goldValue.HasValue || !essenceValue.HasValue) return false;
        int diamond = diamondValue.Value, gold = goldValue.Value, essence = essenceValue.Value;
        int stamina = (int?)snapshot["stamina"] ?? 0;
        long staminaAt = (long?)snapshot["staminaAt"] ?? 0;
        int visits = (int?)snapshot["attendanceVisits"] ?? 0;
        int claims = (int?)snapshot["attendanceClaims"] ?? 0;
        bool? removeAds = (bool?)snapshot["removeAds"];
        if (revision < 1 || stamina < 0 || claims < 0 || visits < claims || !removeAds.HasValue
            || snapshot["dailyShopPurchases"] is not Newtonsoft.Json.Linq.JObject purchases) return false;
        if (_economySnapshot.HasValue && revision <= _economySnapshot.Value.Revision) return true;
        if (!RewardInventory.TryReadEconomyItems(snapshot["items"], out var items)) return false;
        // While the prefix of a sent batch is unknown, another response could already include some of its debits.
        if (!fromSpendBatch && Spend.HoldSnapshot)
        {
            if (revision > ((long?)_deferredSpendSnapshot?["revision"] ?? 0)) _deferredSpendSnapshot = snapshot;
            return true;
        }
        _economySnapshot = (revision, diamond, gold, essence, removeAds.Value, items, stamina, visits, claims,
            (string)snapshot["attendanceVisitDay"], (string)snapshot["attendanceClaimDay"], staminaAt);
        _economyShopDay = (string)snapshot["dailyShopDay"];
        _economyShopPurchases = purchases;
        _economyPackageCounts = snapshot["packageCounts"] as Newtonsoft.Json.Linq.JObject;
        _economyUpgrades = snapshot["upgrades"] as Newtonsoft.Json.Linq.JObject;
        _economyUpgradeBatch = (string)snapshot["upgradeBatchId"];
        _economyCharacterLevels = ReadCharacterLevels(snapshot["characters"] as JObject);
        _economyAccountProgress = ReadAccountProgress(snapshot["accountProgress"] as JObject) ?? _economyAccountProgress;
        if (!fromSpendBatch)
        {
            RefreshUI(_data);
            Player.Chief.Load();
        }
        return true;
    }

    // accountProgress: {"level":3,"exp":120,"bestRoundNormal":25}. 서버가 기본값을 채워 보낸다.
    private static (int, int, int)? ReadAccountProgress(JObject progress)
    {
        if (progress?["level"]?.Type != JTokenType.Integer || progress["exp"]?.Type != JTokenType.Integer
            || progress["bestRoundNormal"]?.Type != JTokenType.Integer) return null;
        long level = (long)progress["level"], exp = (long)progress["exp"], best = (long)progress["bestRoundNormal"];
        if (level < 1 || level > 100000 || exp < 0 || exp > int.MaxValue || best < 0 || best > int.MaxValue) return null;
        return ((int)level, (int)exp, (int)best);
    }

    internal bool ApplyRoundRewardClaims(int generation, JArray claimed)
    {
        if (!OwnsSession(generation) || claimed == null) return false;
        Spend.AddClaimed(SpendQueue.RoundRewardClaim, claimed.Where(key => key.Type == JTokenType.String).Select(key => (string)key));
        HasServerRoundRewardClaims = true;
        return true;
    }

    internal bool ApplyMissionStatus(int generation, JArray missions)
    {
        if (!OwnsSession(generation) || missions == null) return false;
        var result = new Dictionary<string, (string, double, double, GGD.Events.MissionReward[], bool)>(StringComparer.Ordinal);
        foreach (var token in missions)
        {
            if (token is not JObject m || m["missionKey"]?.Type != JTokenType.String || m["claimTargetId"]?.Type != JTokenType.String
                || m["progress"]?.Type is not (JTokenType.Integer or JTokenType.Float) || m["claimed"]?.Type != JTokenType.Boolean
                || m["target"]?.Type is not (JTokenType.Integer or JTokenType.Float) || m["rewards"] is not JObject { Count: > 0 } rewards) continue;
            result[(string)m["missionKey"]] = ((string)m["claimTargetId"], (double)m["progress"], (double)m["target"],
                rewards.Properties().Select(reward => new GGD.Events.MissionReward { itemId = reward.Name, amount = (int)reward.Value }).ToArray(),
                (bool)m["claimed"]);
        }
        _serverMissions = result;
        return true;
    }

    /// <summary>서버 진행이 목표에 닿은 미션을 화면에 먼저 반영하고 대기열로 확정한다. 진행·기간·금액은 서버가 다시 판정한다.</summary>
    internal bool ClaimServerMission(string missionKey)
    {
        if (_serverMissions == null || !_serverMissions.TryGetValue(missionKey, out var m) || m.Claimed || m.Progress < m.Target) return false;
        int Amount(string item) => m.Rewards.Where(reward => reward.itemId == item).Sum(reward => reward.amount);
        return Spend.Claim(SpendQueue.MissionClaim, m.TargetId, Amount("Gold"), Amount("Diamond"), Amount("Stamina"));
    }

    // characters: {"unit:1000":{"level":3}}. 모르는 필드는 무시하고, level이 없으면 1레벨.
    private static Dictionary<string, int> ReadCharacterLevels(JObject characters)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (characters == null) return result;
        foreach (var pair in characters)
            if (pair.Value is JObject entry && entry["level"]?.Type == JTokenType.Integer
                && (long)entry["level"] >= 2 && (long)entry["level"] <= 1000) result[pair.Key] = (int)entry["level"];
        return result;
    }

    internal void PublishSpendSnapshot()
    {
        var deferred = _deferredSpendSnapshot;
        _deferredSpendSnapshot = null;
        if (deferred != null) ApplyEconomySnapshot(_generation, deferred, fromSpendBatch: true);
        RefreshUI(_data);
        Player.Chief.Load();
    }

    internal bool ApplyCashEconomySnapshot(int generation, JObject snapshot)
    {
        if (!Spend.HoldSnapshot) return ApplyEconomySnapshot(generation, snapshot);
        if (!ApplyEconomySnapshot(generation, snapshot, fromSpendBatch: true)) return false;
        // A recovered Play order can finish while the spend result is unknown. Show its server wallet immediately.
        Spend.SuspendInFlightProjection();
        PublishSpendSnapshot();
        return true;
    }

    internal bool ApplyAttendanceRewards(int generation, Newtonsoft.Json.Linq.JArray rows)
    {
        if (!OwnsSession(generation)) return false;
        ServerAttendanceRewards = null;
        if (rows == null || rows.Count != AttendanceConfig.CycleDays) return false;
        var rewards = new AttendanceConfig.Reward[rows.Count];
        for (int i = 0; i < rewards.Length; i++)
        {
            string name = (string)rows[i]["currency"];
            int amount = (int?)rows[i]["amount"] ?? 0;
            if (name is not ("Gold" or "Diamond" or "Stamina") || amount <= 0) return false;
            rewards[i] = new AttendanceConfig.Reward { Currency = Enum.Parse<MailRewardConfig.Currency>(name), Amount = amount };
        }
        ServerAttendanceRewards = rewards;
        return true;
    }
    private async UniTaskVoid RecoveryLoopAsync(int generation, CancellationToken token)
    {
        try
        {
            while (Matches(generation))
            {
                if (!ClockReady && Time.realtimeSinceStartupAsDouble >= _nextClockSync) await SyncClockAsync();
                RecoverStamina();
                if (EconomyGateway.Enabled && IsReady)
                {
                    var (stamina, at) = ServerStaminaDisplay(_data);
                    if (stamina != _data.Stamina || at != _data.LastStaminaRecoveryTime) RefreshUI(_data);
                    Spend.Tick();
                    EconomyGateway.RetryBattlesIfDue(this);
                }
                OnStaminaRecoveryTimer?.Invoke(ClockReady && _data != null && _data.Stamina < _data.MaxStamina
                    && (!EconomyGateway.Enabled || _data.LastStaminaRecoveryTime > 0)
                    ? _backendData.GetTimeUntilNextStaminaRecovery(_data.LastStaminaRecoveryTime, _clock()) : 0);
                if (IsDirty && _failureCount > 0 && Time.realtimeSinceStartupAsDouble >= _retryAfter) await TrySaveAsync();
                await UniTask.Delay(TimeSpan.FromSeconds(1), DelayType.Realtime, cancellationToken: token);
            }
        }
        catch (OperationCanceledException) { }
    }
    /// <summary>
    /// Server economy: the wallet stores stamina at its last server change. The display adds the recovery the server
    /// will apply at the next entry; before the first entry the server fills the account to max.
    /// </summary>
    private (int Stamina, long At) ServerStaminaDisplay(PlayerData data)
    {
        if (!_economySnapshot.HasValue) return (0, 0);
        int stamina = _economySnapshot.Value.Stamina;
        long at = _economySnapshot.Value.StaminaAt;
        int max = data.MaxStamina;
        // The server adds attendance stamina to the stored value without moving its recovery time,
        // so before the first entry it is added before the fill to max.
        bool unfilled = at <= 0;
        bool unknownSpendTime = false;
        foreach (var item in Spend.Projected)
        {
            if (item.Stamina == 0) continue;
            if (item.Operation == SpendQueue.AttendanceClaim)
            {
                stamina = (int)Math.Clamp((long)stamina + item.Stamina, 0, int.MaxValue);
                continue;
            }
            if (unfilled) { stamina = Math.Max(stamina, max); unfilled = false; }
            unknownSpendTime |= item.StaminaAt <= 0;
            long actionAt = Math.Max(at, item.StaminaAt);
            if (!unknownSpendTime && _backendData != null && at > 0 && actionAt > at && stamina < max)
                (stamina, at) = _backendData.CalculateStaminaRecovery(stamina, at, max, actionAt);
            if (at <= 0 || stamina >= max) at = actionAt;
            stamina = (int)Math.Clamp((long)stamina + item.Stamina, 0, int.MaxValue);
        }
        if (unfilled) stamina = Math.Max(stamina, max);
        if (unknownSpendTime) return (stamina, 0);
        if (_backendData != null && ClockReady && stamina < max && at > 0)
            return _backendData.CalculateStaminaRecovery(stamina, at, max, _clock());
        return (stamina, at);
    }
    /// <summary>Applies elapsed server-time recovery immediately, including foreground return. Paused while server time is unknown.</summary>
    public void RecoverStamina()
    {
        if (EconomyGateway.Enabled || !IsReady || _backendData == null || !ClockReady || _data.Stamina >= _data.MaxStamina) return;
        var result = _backendData.CalculateStaminaRecovery(_data.Stamina, _data.LastStaminaRecoveryTime, _data.MaxStamina, _clock());
        if (result.stamina == _data.Stamina && result.recoveryTime == _data.LastStaminaRecoveryTime) return;
        _data.Stamina = result.stamina; _data.LastStaminaRecoveryTime = result.recoveryTime; SaveAndRefresh();
    }
    /// <summary>Grants positive Gold without overflow.</summary>
    public void AddGold(int amount) { if (!EconomyGateway.Enabled && CanAdd(_data?.Gold ?? 0, amount)) { _data.Gold += amount; SaveAndRefresh(); } }
    /// <summary>Spends positive Gold if sufficiently funded.</summary>
    public bool SpendGold(int amount) { if (EconomyGateway.Enabled || !CanSpend(_data?.Gold ?? 0, amount)) return false; _data.Gold -= amount; SaveAndRefresh(); return true; }
    /// <summary>Grants positive Diamond without overflow.</summary>
    public void AddDiamond(int amount) { if (!EconomyGateway.Enabled && CanAdd(_data?.Diamond ?? 0, amount)) { _data.Diamond += amount; SaveAndRefresh(); } }
    /// <summary>Spends positive Diamond if sufficiently funded.</summary>
    public bool SpendDiamond(int amount) { if (EconomyGateway.Enabled || !CanSpend(_data?.Diamond ?? 0, amount)) return false; _data.Diamond -= amount; SaveAndRefresh(); return true; }
    /// <summary>Grants stamina, preserving purchased over-cap amounts.</summary>
    public void AddStamina(int amount) { if (!EconomyGateway.Enabled && CanAdd(_data?.Stamina ?? 0, amount)) { _data.Stamina += amount; SaveAndRefresh(); } }
    /// <summary>Consumes stamina; leaving full capacity starts a fresh recovery interval.</summary>
    public bool UseStamina(int amount)
    {
        if (EconomyGateway.Enabled) return false;
        RecoverStamina();
        if (!CanSpend(_data?.Stamina ?? 0, amount)) return false;
        if (_data.Stamina >= _data.MaxStamina) _data.LastStaminaRecoveryTime = _clock();
        _data.Stamina -= amount; SaveAndRefresh(); return true;
    }
    /// <summary>Applies refill cost and reward together in one snapshot.</summary>
    public bool TryRefillStamina(StaminaConfig config)
    {
        RecoverStamina();
        if (EconomyGateway.Enabled || config == null || !CanSpend(_data?.Diamond ?? 0, config.CurrentDiamondCostForRefill) || !CanAdd(_data?.Stamina ?? 0, config.CurrentRefillAmount)) return false;
        _data.Diamond -= config.CurrentDiamondCostForRefill; _data.Stamina += config.CurrentRefillAmount; SaveAndRefresh(); return true;
    }
    /// <summary>Atomically applies one server coupon receipt and its amounts to the local durable snapshot.</summary>
    public bool TryApplyCoupon(CouponReceipt receipt)
    {
        if (EconomyGateway.Enabled || !IsReady || receipt == null || string.IsNullOrEmpty(receipt.Id)) return false;
        _data.CouponHistory ??= new System.Collections.Generic.List<CouponReceipt>();
        if (_data.CouponHistory.Exists(item => item.Id == receipt.Id)) return true;
        if (receipt.Gold < 0 || receipt.Diamond < 0 || receipt.Stamina < 0
            || (long)_data.Gold + receipt.Gold > int.MaxValue || (long)_data.Diamond + receipt.Diamond > int.MaxValue
            || (long)_data.Stamina + receipt.Stamina > int.MaxValue) return false;
        _data.Gold += receipt.Gold; _data.Diamond += receipt.Diamond; _data.Stamina += receipt.Stamina;
        _data.CouponHistory.Add(receipt); SaveAndRefresh(); return true;
    }
    /// <summary>Applies a verified store purchase and its deduplication ID to one durable balance snapshot.</summary>
    public bool TryApplyDiamondPurchase(GaeGGUL.IAP.DiamondPurchaseReceipt receipt)
    {
        if (EconomyGateway.Enabled || !IsReady || receipt == null || string.IsNullOrWhiteSpace(receipt.Id)
            || string.IsNullOrWhiteSpace(receipt.ProductId) || receipt.Diamond <= 0) return false;
        _data.DiamondPurchases ??= new System.Collections.Generic.List<GaeGGUL.IAP.DiamondPurchaseReceipt>();
        var previous = _data.DiamondPurchases.Find(value => value.Id == receipt.Id);
        if (previous != null) return previous.ProductId == receipt.ProductId && previous.Diamond == receipt.Diamond;
        if (!CanAdd(_data.Diamond, receipt.Diamond)) return false;
        _data.Diamond += receipt.Diamond;
        _data.DiamondPurchases.Add(new GaeGGUL.IAP.DiamondPurchaseReceipt
            { Id = receipt.Id, ProductId = receipt.ProductId, Diamond = receipt.Diamond });
        SaveAndRefresh(); return true;
    }

    /// <summary>Grants a verified package receipt (diamonds, gold, essence) once per receipt id.</summary>
    public bool TryApplyPackagePurchase(GaeGGUL.IAP.DiamondPurchaseReceipt receipt)
    {
        if (EconomyGateway.Enabled || !IsReady || receipt == null || string.IsNullOrWhiteSpace(receipt.Id) || string.IsNullOrWhiteSpace(receipt.ProductId)
            || receipt.Diamond <= 0 || receipt.Gold < 0 || receipt.Essence < 0) return false;
        _data.DiamondPurchases ??= new System.Collections.Generic.List<GaeGGUL.IAP.DiamondPurchaseReceipt>();
        var previous = _data.DiamondPurchases.Find(value => value.Id == receipt.Id);
        if (previous != null) return previous.ProductId == receipt.ProductId && previous.Diamond == receipt.Diamond
            && previous.Gold == receipt.Gold && previous.Essence == receipt.Essence;
        if (!CanAdd(_data.Diamond, receipt.Diamond) || (receipt.Gold > 0 && !CanAdd(_data.Gold, receipt.Gold))) return false;
        var next = JsonUtility.FromJson<PlayerData>(JsonUtility.ToJson(_data));
        try { next.Diamond += receipt.Diamond; next.Gold += receipt.Gold; if (receipt.Essence > 0) AddEssence(next, receipt.Essence); }
        catch (OverflowException) { return false; }
        next.DiamondPurchases.Add(new GaeGGUL.IAP.DiamondPurchaseReceipt
        {
            Id = receipt.Id, ProductId = receipt.ProductId, Diamond = receipt.Diamond,
            Gold = receipt.Gold, Essence = receipt.Essence, Period = receipt.Period
        });
        _data = next; SaveAndRefresh(); return true;
    }

    /// <summary>Records the verified non-consumable "remove ads" receipt (no currency) once per account.</summary>
    public bool TryApplyRemoveAdsPurchase(string receiptId)
    {
        if (EconomyGateway.Enabled || !IsReady || string.IsNullOrWhiteSpace(receiptId)) return false;
        _data.DiamondPurchases ??= new System.Collections.Generic.List<GaeGGUL.IAP.DiamondPurchaseReceipt>();
        var previous = _data.DiamondPurchases.Find(value => value.Id == receiptId);
        if (previous != null) return GaeGGUL.IAP.RemoveAdsIap.IsRemoveAds(previous.ProductId);
        if (HasRemoveAds) return true; // Already owned through another receipt; nothing more to record.
        _data.DiamondPurchases.Add(new GaeGGUL.IAP.DiamondPurchaseReceipt { Id = receiptId, ProductId = GaeGGUL.IAP.RemoveAdsIap.ProductId });
        SaveAndRefresh(); return true;
    }

    /// <summary>True once this account owns "remove ads": shop ad rewards are granted without watching.</summary>
    public bool HasRemoveAds => EconomyGateway.Enabled ? _economySnapshot?.RemoveAds == true : StorePurchaseCount(GaeGGUL.IAP.RemoveAdsIap.ProductId) > 0;

    /// <summary>Granted purchases of a store product; with a period key, only those in that period.</summary>
    /// <remarks>서버 경제에서는 서버 packageCounts만 쓴다. 지급 성공 응답의 스냅샷으로 갱신된다.</remarks>
    public int StorePurchaseCount(string productId, string period = null) => EconomyGateway.Enabled
        ? ServerPackageCount(productId, period)
        : !IsReady || _data.DiamondPurchases == null ? 0
        : System.Linq.Enumerable.Count(_data.DiamondPurchases, r => r.ProductId == productId && (period == null || r.Period == period));

    /// <summary>서버 packageCounts("상품:account" 또는 "상품:주시작일")의 구매 횟수.</summary>
    internal int ServerPackageCount(string productId, string period = null)
        => HasEconomySnapshot ? (int?)_economyPackageCounts?[productId + ":" + (period ?? "account")] ?? 0 : 0;

    /// <summary>Claims today's attendance reward and records the day in the same durable snapshot.</summary>
    /// <returns>The claimed day (1-7), or 0 when nothing was granted.</returns>
    // 보호 빌드는 서버가 방문·최초 커밋 정산으로 진행을 쌓는다(mission_status). 로컬 진행은 쓰지 않는다.
    public void VisitEventMissions(DateTimeOffset now) { if(!EconomyGateway.Enabled && IsReady && GGD.Events.EventMissions.Visit(_data,now))SaveAndRefresh(); }
    public void RecordEventBattle(GGD.Events.DataOccurrence occurrence) { if(!EconomyGateway.Enabled && IsReady && GGD.Events.EventMissions.Battle(_data,occurrence))SaveAndRefresh(); }
    public bool ClaimEventMission(string key,DateTimeOffset now) { if(EconomyGateway.Enabled || !IsReady || !GGD.Events.EventMissions.Claim(_data,key,now))return false;SaveAndRefresh();return true; }
    public int TryClaimAttendanceEvent(GGD.Events.AttendanceEventDefinition definition, DateTimeOffset now)
    {
        if (EconomyGateway.Enabled || !IsReady) return 0;
        int day = GGD.Events.AttendanceEventRuntime.Claim(_data, definition, now);
        if (day > 0) SaveAndRefresh();
        return day;
    }
    public int TryClaimAttendance(AttendanceConfig config, string today)
    {
        if (EconomyGateway.Enabled || !IsReady || config == null || !config.IsValid) return 0;
        RegisterAttendanceVisit(today);
        var status = AttendanceRules.Evaluate(_data, today);
        if (!status.CanClaim) return 0;
        var reward = config.Rewards[status.ClaimableDay - 1];
        if (reward.Items != null && reward.Items.Length > 0)
        {
            var next = RewardInventory.Apply(_data, config.RewardCatalog, "attendance:" + Guid.NewGuid().ToString("N"), reward.Items);
            next.AttendanceCount = status.ClaimableDay;
            next.AttendanceLastDay = today;
            next.AttendancePendingDays--;
            _data = next;
            SaveAndRefresh();
            return status.ClaimableDay;
        }
        int balance = reward.Currency switch
        {
            MailRewardConfig.Currency.Gold => _data.Gold,
            MailRewardConfig.Currency.Diamond => _data.Diamond,
            _ => _data.Stamina
        };
        if (balance < 0 || balance > int.MaxValue - reward.Amount) return 0;
        switch (reward.Currency)
        {
            case MailRewardConfig.Currency.Gold: _data.Gold += reward.Amount; break;
            case MailRewardConfig.Currency.Diamond: _data.Diamond += reward.Amount; break;
            default: _data.Stamina += reward.Amount; break;
        }
        _data.AttendanceCount = status.ClaimableDay; _data.AttendanceLastDay = today;
        _data.AttendancePendingDays--;
        SaveAndRefresh(); return status.ClaimableDay;
    }
    public void RegisterAttendanceVisit(string today)
    {
        if (!EconomyGateway.Enabled && IsReady && AttendanceRules.Accrue(_data, today)) SaveAndRefresh();
    }
    /// <summary>Reserves one paid entry. Failed navigation/retry reuses the reservation without charging twice.</summary>
    public async UniTask<bool> ReserveEntryAsync(int cost, string mode)
    {
        if (EconomyGateway.Enabled) return ReserveServerEntry(cost, mode);
        if (!IsReady || cost <= 0) return false;
        if (string.IsNullOrEmpty(_data.PendingEntryId))
        {
            RecoverStamina(); if (!CanSpend(_data.Stamina, cost)) return false;
            if (_data.Stamina >= _data.MaxStamina) _data.LastStaminaRecoveryTime = _clock();
            _data.Stamina -= cost; _data.PendingEntryId = Guid.NewGuid().ToString("N"); _data.PendingEntryCost = cost; SaveAndRefresh();
        }
        return await TrySaveAsync();
    }
    /// <summary>Prepare a run ID and keep the reservation until the battle starts.</summary>
    private bool ReserveServerEntry(int cost, string mode)
    {
        if (!IsReady || cost <= 0 || Spend.NeedsReload) return false;
        // 서버 기한(발급 영업일 + 30일)이 하루 안으로 남은 예약은 새 전투에 쓰지 않는다(SpendQueue.ReserveEntry와 같은 기준).
        if (!string.IsNullOrEmpty(_data.PendingEntryId) && !EconomyRequestId.IsFresh(_data.PendingEntryId, ServerClock.LastKnownUtcNow))
            ConsumeEntryReservation();
        if (!string.IsNullOrEmpty(_data.PendingEntryId))
        {
            if (Spend.Enabled) Spend.SetEntryMode(_data.PendingEntryId, mode);
            return true;
        }
        string runId = Spend.ReserveEntry(cost, mode);
        if (runId == null) return false;
        _data.PendingEntryId = runId; _data.PendingEntryCost = cost;
        return true;
    }
    /// <summary>Actual production battle start consumes a prepaid reservation.</summary>
    public void ConsumeEntryReservation()
    {
        if (!IsReady || string.IsNullOrEmpty(_data.PendingEntryId)) return;
        if (Spend.Enabled) Spend.ForgetEntry(_data.PendingEntryId);
        else if (EconomyGateway.Enabled) EconomyGateway.ForgetEntry(_data.PendingEntryId);
        _data.PendingEntryId = ""; _data.PendingEntryCost = 0; SaveAndRefresh();
    }

    /// <summary>Reuses the prepaid entry when its battle never started.</summary>
    public void RestoreEntryReservation(string entryId, int cost, AccountExperienceTicket ticket)
    {
        if (!OwnsAccountExperienceRun(ticket) || !string.IsNullOrEmpty(_data.PendingEntryId)) return;
        if (Spend.NeedsReload) return;
        if (EconomyGateway.Enabled && !EconomyRequestId.IsFresh(entryId, ServerClock.LastKnownUtcNow)) return;
        if (Spend.Enabled) Spend.KeepEntry(entryId);
        else if (EconomyGateway.Enabled) EconomyGateway.KeepEntry(entryId);
        _data.PendingEntryId = entryId;
        _data.PendingEntryCost = cost;
        SaveAndRefresh();
    }

    /// <summary>Reserves a monotonic run in the existing account journal; old runs cannot replace it.
    /// Server economy keeps the ticket in memory only: it tracks boss progress for the server settlement.</summary>
    public AccountExperienceTicket BeginAccountExperienceRun()
    {
        if (!IsReady || _data.AccountExperienceSequence < 0 || _data.AccountExperienceSequence == long.MaxValue) return null;
        _data.AccountExperienceSequence++;
        _data.AccountExperienceRunId = Guid.NewGuid().ToString("N");
        SaveAndRefresh();
        return new AccountExperienceTicket(_account, _generation, _data.AccountExperienceRunId, _data.AccountExperienceSequence);
    }

    /// <summary>Rejects callbacks from previous battles, logout/relogin and other accounts.</summary>
    public bool OwnsAccountExperienceRun(AccountExperienceTicket ticket) => IsReady && ticket != null
        && ticket.Account == _account && ticket.Generation == _generation
        && ticket.Sequence == _data.AccountExperienceSequence && ticket.RunId == _data.AccountExperienceRunId;

    /// <summary>Commits progression and its receipt together; saving/replaying never reapplies the delta.</summary>
    public bool TryApplyAccountExperience(AccountExperienceTicket ticket, AccountProgressionConfig config, int experience,
        out AccountExperienceReceipt receipt)
    {
        receipt = null;
        if (ticket == null || !IsReady || ticket.Account != _account || ticket.Generation != _generation || config == null || experience < 0) return false;
        var previous = _data.AccountExperienceReceipt;
        if (previous != null && previous.RunId == ticket.RunId && previous.Sequence == ticket.Sequence)
        { receipt = previous; return true; }
        if (!OwnsAccountExperienceRun(ticket) || (previous != null && previous.Sequence >= ticket.Sequence)) return false;
        // 서버 경제의 표시 레벨은 서버 값이라 곡선이 줄면 범위를 넘을 수 있다. 범위 안으로 맞춘다(표시는 RefreshUI가 서버 값으로 다시 덮는다).
        if (EconomyGateway.Enabled) _data.PlayerLevel = Math.Clamp(_data.PlayerLevel, 1, config.MaxLevel);
        int actual = config.Apply(_data.PlayerLevel, _data.PlayerExp, experience, out int level, out int remaining);
        receipt = new AccountExperienceReceipt
        { RunId = ticket.RunId, Sequence = ticket.Sequence, Experience = actual, LevelBefore = _data.PlayerLevel, LevelAfter = level };
        // 서버 경제: battle_settle이 같은 식으로 지급하고 레벨·EXP는 응답 스냅샷으로 바뀐다. 여기서는 결과 화면 예상치만 남긴다.
        if (!EconomyGateway.Enabled)
        {
            _data.PlayerLevel = level; _data.PlayerExp = remaining;
            _data.MaxExp = config.CurrentRequiredExperience[level - 1];
        }
        _data.AccountExperienceReceipt = receipt;
        _data.AccountExperienceRunId = string.Empty;
        SaveAndRefresh();
        return true;
    }
    /// <summary>
    /// Checks the finished run's account and session before accepting an advertisement callback.
    /// </summary>
    public bool OwnsFinishedAccountExperienceRun(AccountExperienceTicket ticket) => IsReady && ticket != null
        && ticket.Account == _account && ticket.Generation == _generation
        && ticket.Sequence == _data.AccountExperienceSequence
        && _data.AccountExperienceReceipt?.RunId == ticket.RunId
        && _data.AccountExperienceReceipt.Sequence == ticket.Sequence;

    /// <summary>Commits advertisement EXP, currency and receipt in one detached snapshot and one journal revision.</summary>
    /// <returns>Actual EXP granted, or zero when rejected or already claimed.</returns>
    public int ApplyBattleAdBonus(AccountExperienceTicket ticket, AccountProgressionConfig config,
        RewardCatalog catalog, RewardAmount[] rewards, int experience)
    {
        if (EconomyGateway.Enabled || !OwnsFinishedAccountExperienceRun(ticket) || config == null || catalog == null || experience < 0) return 0;
        var next = RewardInventory.Apply(_data, catalog, "battle-ad:" + ticket.RunId, rewards);
        if (next == null) return 0;
        int actual = config.Apply(next.PlayerLevel, next.PlayerExp, experience, out int level, out int remaining);
        next.PlayerLevel = level; next.PlayerExp = remaining;
        next.MaxExp = config.CurrentRequiredExperience[level - 1];
        _data = next;
        SaveAndRefresh();
        return actual;
    }
    /// <summary>Updates the authenticated nickname's PlayerData mirror.</summary>
    public void SetNickname(string name) { if (!IsReady || _data.PlayerName == name) return; _data.PlayerName = name; SaveAndRefresh(); }
    /// <summary>Persists damage-number preference.</summary>
    public void SetDamageNumbers(bool enabled) { if (!IsReady || _data.ShowDamageNumbers == enabled) return; _data.ShowDamageNumbers = enabled; SaveAndRefresh(); }
    /// <summary>Persists vibration preference.</summary>
    public void SetVibration(bool enabled) { if (!IsReady || _data.VibrationEnabled == enabled) return; _data.VibrationEnabled = enabled; SaveAndRefresh(); }
    private bool CanSpend(int balance, int amount) => IsReady && amount > 0 && balance >= amount;
    private bool CanAdd(int balance, int amount) => IsReady && amount > 0 && balance >= 0 && balance <= int.MaxValue - amount;
    private void SaveAndRefresh()
    {
        _revision++; _data.SaveId = Guid.NewGuid().ToString("N"); IsDirty = true; PersistJournal();
        SetStatus("save_waiting"); RefreshUI(_data);
        if (_backendData != null && ReferenceEquals(this, Player.PlayerData)) Player.RequestDebouncedSave();
    }
    /// <summary>Marks an existing direct data mutation at a legacy boundary as a durable change.</summary>
    public void MarkDirty() { if (IsReady) SaveAndRefresh(); }

    /// <summary>One-time copy of the legacy document into the currency snapshot and its durable journal.</summary>
    public void MigrateResearchProgress(System.Collections.Generic.List<ResearchSaveData> trees)
    {
        if (!IsReady) throw new InvalidOperationException("Upgrade account is unavailable.");
        if (_data.UpgradeProgress.AccountSnapshotMigrated) return;
        var next = JsonUtility.FromJson<UpgradeProgressData>(JsonUtility.ToJson(_data.UpgradeProgress));
        foreach (var tree in trees)
        {
            tree.GetLevels(tree.TreeKey);
            next.Trees.RemoveAll(x => x.TreeKey == tree.TreeKey);
            next.Trees.Add(JsonUtility.FromJson<ResearchSaveData>(JsonUtility.ToJson(tree)));
        }
        next.AccountSnapshotMigrated = true;
        next.Validate();
        _data.UpgradeProgress = next;
        SaveAndRefresh();
    }

    /// <summary>Gold and the next level enter one local journal immediately; existing debounce sends the snapshot.
    /// Server economy builds queue the step instead and confirm it in an upgrade_batch.</summary>
    public bool TryPurchaseResearch(ResearchTreeData tree, ResearchNodeData node, ResearchSaveData before)
    {
        bool server = EconomyGateway.Enabled;
        if (!IsReady || (server ? !HasEconomySnapshot || Spend.NeedsReload : !_data.UpgradeProgress.AccountSnapshotMigrated)
            || tree == null || node == null || before == null
            || node.CostItemId != "Gold" || tree.Find(node.Id) != node) return false;
        var levels = before.GetLevels(tree.TreeKey);
        var saved = _data.UpgradeProgress.Trees.Find(x => x.TreeKey == tree.TreeKey);
        var current = saved?.GetLevels(tree.TreeKey) ?? new System.Collections.Generic.Dictionary<string, int>();
        if (levels.Count != current.Count) return false;
        foreach (var pair in levels) if (!current.TryGetValue(pair.Key, out int value) || value != pair.Value) return false;
        var progress = new ResearchProgress(tree, levels);
        int cost = progress.GetUpgradeCost(node);
        if (cost <= 0 || _data.Gold < cost || !progress.TryUpgrade(node)) return false;
        if (server)
        {
            ResearchUpgradeQueue.Enqueue(this, ResearchUpgradeQueue.Up(tree.TreeKey, node.Id, cost, progress.GetLevel(node)));
            RefreshUI(_data);
            return true;
        }
        _data.Gold -= cost;
        SetUpgradeProgress(progress.Capture());
        return true;
    }

    /// <summary>Choice reset is free. Server economy builds queue it so the server clears the same branch.</summary>
    internal bool TryResetResearchChoice(ResearchTreeData tree, ResearchNodeData node, IEnumerable<string> removed)
    {
        if (!EconomyGateway.Enabled) return true;
        if (!IsReady || !HasEconomySnapshot || Spend.NeedsReload || tree == null || node == null) return false;
        ResearchUpgradeQueue.Enqueue(this, ResearchUpgradeQueue.Reset(tree.TreeKey, node.Id, removed));
        RefreshUI(_data);
        return true;
    }

    public void SetUpgradeProgress(ResearchSaveData tree, string importId = null)
    {
        if (!IsReady) throw new InvalidOperationException("Upgrade account is unavailable.");
        if (tree == null || string.IsNullOrWhiteSpace(tree.TreeKey)) throw new ArgumentException("Upgrade tree key required.");
        if (EconomyGateway.Enabled) return; // Levels come from the server snapshot and the upgrade queue.
        tree.GetLevels(tree.TreeKey);
        var next = JsonUtility.FromJson<ResearchSaveData>(JsonUtility.ToJson(tree));
        var progress = _data.UpgradeProgress;
        progress.Validate();
        var existing = progress.Trees.Find(x => x.TreeKey == tree.TreeKey);
        if (existing != null && JsonUtility.ToJson(existing) == JsonUtility.ToJson(next) && importId == null) return;
        if (existing != null) progress.Trees.Remove(existing);
        progress.Trees.Add(next); progress.Trees.Sort((a, b) => string.CompareOrdinal(a.TreeKey, b.TreeKey));
        if (importId != null) progress.LocalImportId = importId;
        SaveAndRefresh();
    }

    public bool IsShopPurchased(string day, int id, bool weekly = false) => ShopPurchaseCount(day, id, weekly) > 0;

    /// <summary>Times an item was bought in the period; the receipt list repeats an ID per purchase.</summary>
    public int ShopPurchaseCount(string day, int id, bool weekly = false) => !IsReady ? 0 : weekly
        ? (_data.WeeklyShopPurchasePeriod == day ? System.Linq.Enumerable.Count(_data.WeeklyShopPurchases, x => x == id) : 0)
        : (_data.ShopPurchaseDay == day ? System.Linq.Enumerable.Count(_data.ShopPurchases, x => x == id) : 0);

    /// <summary>Price, reward and period receipt commit in one durable/account snapshot.</summary>
    public bool TryPurchaseShopItem(ShopItemData item, string day, bool weekly = false, bool repeatable = false, int limit = 1)
    {
        if (EconomyGateway.Enabled || !IsReady || item == null || item.ItemID < 0 || string.IsNullOrEmpty(day)) return false;
        if (item.Type == ItemType.Character && item.ItemID == 0) return false;
        if (!repeatable && ShopPurchaseCount(day, item.ShopID, weekly) >= Math.Max(1, limit)) return limit <= 1; // single-purchase receipt is idempotent
        var next = JsonUtility.FromJson<PlayerData>(JsonUtility.ToJson(_data));
        if (!DeductPurchase(next, item.CurrencyType, item.Price) || item.Amount <= 0) return false;
        try
        {
            if (item.Type == ItemType.Character) AddPurchasedUnit(next, item.ItemID, item.Amount);
            else if (item.Type == ItemType.Currency && (CurrencyType)item.ItemID == CurrencyType.Gold) next.Gold = checked(next.Gold + item.Amount);
            else if (item.Type == ItemType.Currency && (CurrencyType)item.ItemID == CurrencyType.Diamond) next.Diamond = checked(next.Diamond + item.Amount);
            else if (item.Type == ItemType.Currency && (CurrencyType)item.ItemID == CurrencyType.Essence) AddEssence(next, item.Amount);
            else return false; // Unsupported legacy item rewards must never charge the player.
        }
        catch (OverflowException) { return false; }
        if (!repeatable)
        {
            if (weekly)
            {
                if (next.WeeklyShopPurchasePeriod != day) { next.WeeklyShopPurchasePeriod = day; next.WeeklyShopPurchases.Clear(); }
                next.WeeklyShopPurchases.Add(item.ShopID);
            }
            else
            {
                if (next.ShopPurchaseDay != day) { next.ShopPurchaseDay = day; next.ShopPurchases.Clear(); }
                next.ShopPurchases.Add(item.ShopID);
            }
        }
        _data = next; SaveAndRefresh(); return true;
    }

    private static bool DeductPurchase(PlayerData next, CurrencyType currency, int price)
    {
        if (price < 0) return false;
        // Ad rewards are granted by the shop host only after a completed ad view (ShopAds).
        if (currency == CurrencyType.Free || currency == CurrencyType.Ad) return price == 0;
        if (currency == CurrencyType.Gold && next.Gold >= price) { next.Gold -= price; return true; }
        if (currency == CurrencyType.Diamond && next.Diamond >= price) { next.Diamond -= price; return true; }
        return false;
    }

    /// <summary>정수 is the character upgrade token (DeckUpgradeCurrency.Token).</summary>
    private static void AddEssence(PlayerData next, int amount)
    {
        var owned = next.RewardInventory.Owned.Find(x => x.Type == RewardType.Currency && x.TargetId == (int)RewardCurrency.Essence);
        if (owned == null) { owned = new RewardOwnedEntry { Type = RewardType.Currency, TargetId = (int)RewardCurrency.Essence }; next.RewardInventory.Owned.Add(owned); }
        owned.Count = checked(owned.Count + amount);
    }

    private static void AddPurchasedUnit(PlayerData next, int id, int amount)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        var owned = next.RewardInventory.Owned.Find(x => x.Type == RewardType.Unit && x.TargetId == id);
        if (owned == null) { owned = new RewardOwnedEntry { Type = RewardType.Unit, TargetId = id }; next.RewardInventory.Owned.Add(owned); }
        owned.Count = amount > 0 ? 1 : owned.Count;
    }

    public async UniTask<bool> TryCommitCharacterUpgradeAsync(int cost, AccountJsonStore.Row characterRow, string characterJson, string currency = "Gold")
    {
        if (EconomyGateway.Enabled) return false;
        if (IsReady && string.IsNullOrEmpty(_confirmedSaveId)) MarkDirty();
        if (cost <= 0 || !IsReady || _backendData == null || !await TrySaveAsync() || !IsReady || GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Balance(_data, currency) < cost) return false;
        var next = JsonUtility.FromJson<PlayerData>(JsonUtility.ToJson(_data));
        GaeGGUL.DeckUpgrade.DeckUpgradeCurrency.Spend(next, currency, cost); next.SaveId = Guid.NewGuid().ToString("N");
        return await CommitCharacterChangeAsync(next, characterRow, characterJson);
    }

    // A server purchase updates the same snapshot used by normal saves.
    internal async UniTask<bool> ApplyServerPurchaseAsync(string receiptId, string productId, Func<UniTask<bool>> grant)
    {
        int generation = _generation;
        if (IsReady && string.IsNullOrEmpty(_confirmedSaveId)) MarkDirty();
        if (!IsReady || _backendData == null || !await TrySaveAsync() ||
            !Matches(generation) || !IsReady || IsDirty) return false;

        _characterPurchase = true;
        try
        {
            bool granted = await grant();
            if (!Matches(generation)) return false;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
            using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(SaveTimeoutSeconds), DelayType.Realtime);
            var completion = new UniTaskCompletionSource<PlayerData>();
            _backendData.GameDataGet(value => completion.TrySetResult(value));
            var remote = await completion.Task.AttachExternalCancellation(timeout.Token);
            if (!Matches(generation) || remote == null) return false;

            _accountProgression?.Apply(remote.PlayerLevel, remote.PlayerExp, 0, out _, out _);
            _backendData.AcceptLoadedRow(remote);
            _data = remote;
            _confirmedSaveId = remote.SaveId ?? "";
            _revision++;
            return granted && remote.DiamondPurchases.Exists(receipt => receipt.Id == receiptId && receipt.ProductId == productId);
        }
        catch (Exception error)
        {
            if (Matches(generation)) Debug.LogWarning("[PlayerData] Purchase reconciliation failed: " + error.GetType().Name);
            return false;
        }
        finally
        {
            if (Matches(generation))
            {
                _characterPurchase = false;
                RefreshUI(_data);
            }
        }
    }

    public async UniTask<bool> TryCommitTestCharacterOwnershipAsync(AccountJsonStore.Row characterRow, string characterJson, int[] unitIds, bool owned)
    {
        if (EconomyGateway.Enabled) return false;
        if (IsReady && string.IsNullOrEmpty(_confirmedSaveId)) MarkDirty();
        if (!IsReady || _backendData == null || !await TrySaveAsync() || !IsReady) return false;
        var next = JsonUtility.FromJson<PlayerData>(JsonUtility.ToJson(_data));
        if (owned)
        {
            foreach (int id in unitIds) AddPurchasedUnit(next, id, 1);
        }
        else
        {
            foreach (var entry in next.RewardInventory.Owned)
                if (entry.Type == RewardType.Unit) entry.Count = 0;
        }
        next.SaveId = Guid.NewGuid().ToString("N");
        return await CommitCharacterChangeAsync(next, characterRow, characterJson);
    }

    private async UniTask<bool> CommitCharacterChangeAsync(PlayerData next, AccountJsonStore.Row characterRow, string characterJson)
    {
        int generation = _generation;
        _characterPurchase = true;
        try
        {
            bool saved = await _backendData.CommitCharacterUpgradeAsync(next, _confirmedSaveId, characterRow, characterJson);
            if (!Matches(generation)) return false;
            if (!saved)
            {
                HasSaveConflict = true; SetStatus("save_upgrade_unconfirmed"); return false;
            }
            _data = next; _confirmedSaveId = next.SaveId; _revision++;
            _attemptedSaveIds.Clear(); IsDirty = false; DeleteJournal(); SetStatus("");
            return true;
        }
        catch (Exception)
        {
            if (generation == _generation) { HasSaveConflict = true; SetStatus("save_upgrade_unconfirmed"); }
            return false;
        }
        finally
        {
            if (generation == _generation) { _characterPurchase = false; RefreshUI(_data); }
        }
    }

    public void CompleteTutorial(string id)
    {
        if (!IsReady || string.IsNullOrEmpty(id) || _data.CompletedTutorials.Contains(id)) return;
        _data.CompletedTutorials.Add(id); SaveAndRefresh();
    }

    public bool SelectChief(int id)
    {
        if (!IsReady || id < 0) return false;
        if (EconomyGateway.Enabled && id != 0 && Player.Character.GetChiefCount(id) == 0) return false;
        if (_data.SelectedChiefId != id) { _data.SelectedChiefId = id; SaveAndRefresh(); }
        return true;
    }
    public bool SelectProfile(int icon, int frame)
    {
        if (!IsReady || icon < 0 || frame < 0) return false;
        if (_data.SelectedIconId != icon || _data.SelectedFrameId != frame)
        { _data.SelectedIconId = icon; _data.SelectedFrameId = frame; SaveAndRefresh(); }
        return true;
    }
    public void AddOwnedCharacter(int id, int count)
    {
        if (EconomyGateway.Enabled || !IsReady || id <= 0 || count <= 0) return;
        int existing = _data.RewardInventory.Count(RewardType.Unit, id);
        if ((long)existing + count < 0 || (long)existing + count > int.MaxValue) return;
        AddPurchasedUnit(_data, id, count); SaveAndRefresh();
    }
    /// <summary>화면에 먼저 반영하고 서버 확정은 대기열이나 주기 저장에 맡긴다(비용 규칙 R5·R12). 받았으면 true.</summary>
    public bool ClaimRoundReward(RoundReachRewards.Definition reward)
    {
        if (!IsReady || reward == null) return false;
        if (EconomyGateway.Enabled)
            return HasServerRoundRewardClaims && ServerBestRoundNormal >= reward.Round && Spend.Claim(SpendQueue.RoundRewardClaim, reward.RewardKey,
                gold: reward.Currency == "Gold" ? reward.Amount : 0, diamond: reward.Currency == "Diamond" ? reward.Amount : 0);
        if (!Player.RoundRecords.OwnsAccount || Player.RoundRecords.Account != _account) return false;
        if (!RoundReachRewards.Apply(_data, reward, Player.RoundRecords.GetConfirmedBest("NORMAL"))) return false;
        SaveAndRefresh(); // 재화와 수령 기록을 함께 로컬에 남긴다.
        return true;
    }
    public async UniTask<bool> GrantRewardAsync(RewardCatalog catalog, string grantId, RewardAmount[] rewards)
    {
        if (EconomyGateway.Enabled || !IsReady) return false;
        var next = RewardInventory.Apply(_data, catalog, grantId, rewards);
        if (next != null) { _data = next; SaveAndRefresh(); }
        return await TrySaveAsync();
    }
    /// <summary>Only battle settlement calls this path. The caller supplies its stable run receipt ID.</summary>
    public async UniTask<bool> GrantBattleRewardAsync(RewardCatalog catalog, string runId, RewardAmount[] rewards,
        ResearchRunBonuses bonuses)
    {
        if (EconomyGateway.Enabled || !IsReady || bonuses == null || !bonuses.CanGrantBattleRewards(_account) || string.IsNullOrWhiteSpace(runId)) return false;
        var next = RewardInventory.Apply(_data, catalog, "battle:" + runId, rewards,
            Mathf.RoundToInt(bonuses.Get(ResearchStat.BattleGoldGain) * 10000f),
            Mathf.RoundToInt(bonuses.Get(ResearchStat.BattleUpgradeTokenGain) * 10000f));
        if (next != null) { _data = next; SaveAndRefresh(); }
        return await TrySaveAsync();
    }
    /// <inheritdoc />
    public async UniTask SaveAsync() { await TrySaveAsync(); }
    /// <summary>Serializes writes; only a confirmed matching revision clears dirty state.</summary>
    public async UniTask<bool> TrySaveAsync()
    {
        if (!IsReady || _backendData == null) return false;
        if (!IsDirty) return true;
        if (_save == null)
        {
            if (Time.realtimeSinceStartupAsDouble < _retryAfter) return false;
            var operation = _save = new UniTaskCompletionSource<bool>();
            SaveCoreAsync(operation).Forget();
            // A fake/local transport is allowed to complete synchronously.
            return await WaitForSaveAsync(operation);
        }
        return await WaitForSaveAsync(_save);
    }

    private async UniTask<bool> WaitForSaveAsync(UniTaskCompletionSource<bool> operation)
    {
        using var timeout = new CancellationTokenSource();
        using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(SaveTimeoutSeconds), DelayType.Realtime);
        try { return await operation.Task.AttachExternalCancellation(timeout.Token); }
        catch (OperationCanceledException) { return false; }
    }

    private async UniTaskVoid SaveCoreAsync(UniTaskCompletionSource<bool> operation)
    {
        int generation = _generation; bool success = false;
        var token = _sessionCts.Token;
        try
        {
            SetStatus("save_in_progress");
            for (int attempt = 0; attempt < 3 && IsDirty; attempt++)
            {
                long revision = _revision;
                var snapshot = JsonUtility.FromJson<PlayerData>(JsonUtility.ToJson(_data));
                if (!_attemptedSaveIds.Contains(snapshot.SaveId)) _attemptedSaveIds.Add(snapshot.SaveId);
                PersistJournal(); // Persist ancestry BEFORE dispatch, including changes made during this write.
                var completion = new UniTaskCompletionSource<bool>();
                _backendData.GameDataUpdate(snapshot, onResult: saved => completion.TrySetResult(saved));
                // Caller timeout does not cancel the SDK request or release the write lock.
                bool saved = await completion.Task.AttachExternalCancellation(token);
                if (!Matches(generation)) return;
                if (!saved) { HasSaveConflict = _backendData.HasWriteConflict; break; }
                _confirmedSaveId = snapshot.SaveId;
                _attemptedSaveIds.Clear();
                if (revision == _revision) { IsDirty = false; DeleteJournal(); } else PersistJournal();
            }
            success = !IsDirty; SetStatus(HasSaveConflict ? "save_conflict_kept" : success ? "" : "save_failed_kept");
        }
        catch (Exception error)
        { if (Matches(generation)) { SetStatus("save_unconfirmed"); Debug.LogWarning("[PlayerData] " + error.Message); } }
        finally
        {
            if (Matches(generation))
            {
                _failureCount = success ? 0 : Math.Min(_failureCount + 1, 5);
                _retryAfter = success ? 0 : Time.realtimeSinceStartupAsDouble + Math.Min(300, RetryDelaySeconds * (1 << (_failureCount - 1)));
            }
            operation.TrySetResult(success); if (ReferenceEquals(_save, operation)) _save = null;
        }
    }
    /// <summary>Refreshes clean data on foreground return without overwriting concurrent local changes.</summary>
    public async UniTask ResumeAsync()
    {
        if (!IsReady) { if (_data == null) await InitalizeAsync(); return; }
        int generation = _generation;
        int request = ++_resumeRequest;
        // The phone clock may have changed while paused; re-anchor before any recovery.
        if (!_externalClock) { ServerClock.Invalidate(); await SyncClockAsync(); }
        if (!Matches(generation) || !IsReady || request != _resumeRequest) return;
        if (EconomyGateway.Enabled) await EconomyGateway.RefreshAsync(this);
        if (!Matches(generation) || !IsReady || request != _resumeRequest) return;
        if (IsDirty && !await TrySaveAsync()) return;
        if (!Matches(generation) || !IsReady || request != _resumeRequest) return;
        long revision = _revision;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
        using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(SaveTimeoutSeconds), DelayType.Realtime);
        try
        {
            var completion = new UniTaskCompletionSource<PlayerData>();
            _backendData.GameDataGet(value => completion.TrySetResult(value));
            var value = await completion.Task.AttachExternalCancellation(timeout.Token);
            if (!Matches(generation) || !IsReady || IsDirty || revision != _revision || request != _resumeRequest) return;
            if (value == null) { SetStatus("save_refresh_failed"); return; }
            _accountProgression?.Apply(value.PlayerLevel, value.PlayerExp, 0, out _, out _);
            _backendData.AcceptLoadedRow(value);
            _confirmedSaveId = value.SaveId ?? ""; _data = value;
            NormalizeAccountProgression();
            RefreshUI(_data); SetStatus(IsDirty ? "save_waiting" : "");
            if (EconomyGateway.Enabled) Player.Chief.Load();
            RecoverStamina(); if (IsDirty) await TrySaveAsync();
        }
        catch (Exception) { if (Matches(generation) && request == _resumeRequest) SetStatus("save_refresh_failed"); }
    }
    private bool Matches(int generation) => generation == _generation && _account == _accountProvider();
    private string JournalKey => _journalPrefix + (EconomyGateway.Enabled ? "EconomySettings." : "") + _account;

    private PlayerDataJournal ReadJournal(PlayerData remote)
    {
        string json = SignedPrefs.GetString(JournalKey);
        if (!EconomyGateway.Enabled) return JsonUtility.FromJson<PlayerDataJournal>(json);
        var pending = JsonUtility.FromJson<EconomySettingsJournal>(json);
        if (pending == null || string.IsNullOrEmpty(pending.SaveId)) return null;
        var data = JsonUtility.FromJson<PlayerData>(JsonUtility.ToJson(remote));
        data.SaveId = pending.SaveId;
        // Journals written before PlayerName was saved keep the server name.
        if (!string.IsNullOrEmpty(pending.PlayerName)) data.PlayerName = pending.PlayerName;
        data.SelectedIconId = pending.SelectedIconId;
        data.SelectedFrameId = pending.SelectedFrameId;
        if (pending.CompletedTutorials != null)
        {
            data.CompletedTutorials = pending.CompletedTutorials;
            data.SelectedChiefId = pending.SelectedChiefId;
        }
        data.ShowDamageNumbers = pending.ShowDamageNumbers;
        data.VibrationEnabled = pending.VibrationEnabled;
        return new PlayerDataJournal { BaseSaveId = pending.BaseSaveId, AttemptedSaveIds = pending.AttemptedSaveIds, Data = data };
    }

    private void PersistJournal()
    {
        string json = EconomyGateway.Enabled
            ? JsonUtility.ToJson(new EconomySettingsJournal
            {
                BaseSaveId = _confirmedSaveId, AttemptedSaveIds = _attemptedSaveIds, SaveId = _data.SaveId, PlayerName = _data.PlayerName,
                SelectedIconId = _data.SelectedIconId, SelectedFrameId = _data.SelectedFrameId,
                CompletedTutorials = _data.CompletedTutorials, SelectedChiefId = _data.SelectedChiefId,
                ShowDamageNumbers = _data.ShowDamageNumbers, VibrationEnabled = _data.VibrationEnabled
            })
            : JsonUtility.ToJson(new PlayerDataJournal { BaseSaveId = _confirmedSaveId, AttemptedSaveIds = _attemptedSaveIds, Data = _data });
        SignedPrefs.SetString(JournalKey, json);
        PlayerPrefs.Save();
    }
    private void DeleteJournal() { SignedPrefs.DeleteKey(JournalKey); PlayerPrefs.Save(); }
    private void SetStatus(string key) { SaveStatusKey = key; OnSaveStatusChanged?.Invoke(); }
}

using Cysharp.Threading.Tasks;
using System;
using System.Threading;

// 플레이어와 관련된 플레이어 데이터, 프로필 Unlock여부, 우편 등을 관리하는 클래스
public static class Player
{
    /// <summary>Account-owned reached-round records, including durable unsent maxima.</summary>
    public static RoundRecordManager RoundRecords { get; } = new(new RoundRecordBackendStore(), () => BackEnd.Backend.UserInDate);
    public static PlayerDataController PlayerData   { get; private set; } = new();
    public static ProfileDataManager Profile        { get; private set; } = new();
    public static MailManager Mail                  { get; private set; } = new();
    public static PlayerCharacterManager Character  { get; private set; } = new();
    public static PlayerChiefManager Chief          { get; private set; } = new();
    public static ShopDataManager Shop              { get; private set; } = new();
    public static DailyManager Daily                { get; private set; } = new();
    public static GaeGGUL.Tutorial.PlayerTutorialManager Tutorial { get; private set; } = new();

    public static GGD.Periods.PeriodDataManager<GGD.Periods.DailyData> DailyData { get; } = new("DailyData", false);
    public static GGD.Periods.PeriodDataManager<GGD.Periods.WeeklyData> WeeklyData { get; } = new("WeeklyData", true);

    public static AccountDocument<AccountCharacterData> Characters { get; } = new("PlayerCharacterData", AccountCharacterData.Validate);
    public static AccountDocument<AccountLobbyData> LobbyProgress { get; } = new("PlayerLobbyData", AccountLobbyData.Validate);
    public static event Action OnAccountCleared;
    public static event Action OnAccountReady;
    private static BackendGameData _backendData;
    private static UniTaskCompletionSource _initialization;
    private static int _initializationGeneration;
    private static string _initializingOwner;
    private static Action _onInitializationStep;

    public static void Inject(BackendGameData backendData)
    {
        _backendData = backendData;
        PlayerData.Inject(backendData);
    }

    /// <summary>Coalesces overlapping initialization for the same account without clearing loaded balances twice.</summary>
    /// <param name="tablesReady">Table 초기화를 함께 돌릴 때 넘긴다. Table을 읽는 일일 초기화 단계 직전에 기다린다.</param>
    /// <param name="onStep">단계 하나가 끝날 때마다 부른다. 기다리는 쪽이 무응답 제한을 다시 센다.</param>
    public static UniTask InitializeAsync(UniTask tablesReady = default, Action onStep = null)
    {
        string owner = BackEnd.Backend.UserInDate;
        if (_initialization != null && _initializingOwner == owner) return _initialization.Task;
        if (_initialization != null) ClearAll();
        var completion = _initialization = new UniTaskCompletionSource();
        _initializingOwner = owner;
        _onInitializationStep = onStep;
        InitializeCoreAsync(completion, owner, _initializationGeneration, tablesReady).Forget();
        return completion.Task;
    }

    // 계정과 무관한 전투 밸런스 차트. OutgameBalance 이후라 차트 캐시가 채워져 있다.
    // 예외는 결과로 돌려줘 초기화가 먼저 실패해도 회수되고, attempt 취소로 늦은 설치를 막는다.
    private static async UniTask<Exception> LoadBalanceChartsAsync(CancellationToken attempt)
    {
        try
        {
            var errors = await UniTask.WhenAll(new[] { Timed(t => UnitBalanceChartLoader.InitializeAsync(t), attempt), Timed(t => UnitBonusChart.InitializeAsync(t), attempt), Timed(t => GGD.BackendCharts.RunBalance.Chart.LoadAsync(t), attempt), Timed(t => GGD.BackendCharts.SkillBalance.Chart.LoadAsync(t), attempt), Timed(t => GGD.BackendCharts.DebuffChart.LoadAsync(t), attempt), Timed(t => GGD.BackendCharts.TotemBalance.Chart.LoadAsync(t), attempt), Timed(t => GGD.BackendCharts.SelectionCards.Chart.LoadAsync(t), attempt), Timed(t => GGD.BackendCharts.BossPatterns.Chart.LoadAsync(t), attempt), Timed(t => GGD.BackendCharts.PenaltyBalance.Chart.LoadAsync(t), attempt), Timed(t => GGD.BackendCharts.UnitTotemLevelBonusChart.LoadAsync(t), attempt) });
            foreach (var error in errors) if (error != null) return error;
            return null;
        }
        catch (Exception error) { return error; }
    }

    // 로더마다 로그인 조회와 같은 제한을 주고, 모든 로더가 끝날 때까지 결과(오류)를 회수한다.
    private static async UniTask<Exception> Timed(Func<CancellationToken, UniTask> load, CancellationToken attempt)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(attempt);
            using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(AppInitialization.SlowResponseSeconds), DelayType.Realtime);
            await load(timeout.Token);
            return null;
        }
        catch (Exception error) { return error; }
    }

    // 진행 중인 초기화의 차트 시도. ClearAll이 즉시 취소한다.
    private static CancellationTokenSource _chartAttempt;

    private static async UniTaskVoid InitializeCoreAsync(UniTaskCompletionSource completion, string owner, int generation, UniTask tablesReady)
    {
        using var attempt = new CancellationTokenSource();
        _chartAttempt = attempt;
        UniTask<Exception> balanceCharts = default;
        bool chartsPending = false;
        try
        {
        // 0. 아웃게임 밸런스 차트: 신규 계정 생성과 스태미나 계산이 읽으므로 플레이어 데이터보다 먼저 받는다. 실패하면 로그인에서 멈춘다.
        using (var outgameTimeout = new CancellationTokenSource())
        using (outgameTimeout.CancelAfterSlim(TimeSpan.FromSeconds(AppInitialization.SlowResponseSeconds), DelayType.Realtime))
            await GGD.BackendCharts.OutgameBalance.Chart.LoadAsync(outgameTimeout.Token);
        RequireCurrentInitialization(owner, generation);
        // 1. 핵심 데이터(플레이어 정보) 먼저 초기화. 요청을 보낸 뒤 응답을 기다리는 동안 밸런스 차트를 읽는다.
        var playerData = PlayerData.InitalizeAsync();
        balanceCharts = LoadBalanceChartsAsync(attempt.Token);
        chartsPending = true;
        await playerData;
        RequireCurrentInitialization(owner, generation);
        if (!PlayerData.IsReady) throw new InvalidOperationException("플레이어 데이터를 불러오지 못했거나 저장 충돌 확인이 필요합니다.");
        if (EconomyGateway.Enabled && !PlayerData.HasEconomySnapshot)
            throw EconomyGateway.LastSnapshotStatus == "client_update_required" ? new EconomyGateway.UpdateRequiredException()
                : new InvalidOperationException("서버 경제 데이터를 확인할 수 없습니다. 다시 시도해 주세요."
                + (UnityEngine.Debug.isDebugBuild ? "\n(" + (EconomyGateway.LastSnapshotStatus ?? "not_called") + ")" : ""));
        await UniTask.WhenAll(EconomyGateway.Enabled ? UniTask.CompletedTask : Characters.InitializeAsync(), LobbyProgress.InitializeAsync());
        RequireCurrentInitialization(owner, generation);
        await RoundRecords.InitializeAsync(owner, _backendData?.GetLoadedBestRounds(owner));
        RequireCurrentInitialization(owner, generation);

        // 일일 초기화부터는 상점·프로필 테이블을 읽는다.
        await tablesReady;
        RequireCurrentInitialization(owner, generation);

        // 2. 서버 시간과 비교하여 새로운 날인지 판단
        await Daily.InitializeAsync();
        RequireCurrentInitialization(owner, generation);
        await UniTask.WhenAll(DailyData.InitializeAsync(), WeeklyData.InitializeAsync());
        RequireCurrentInitialization(owner, generation);
        PlayerData.RegisterAttendanceVisit(ServerClock.UtcNow.AddHours(9 - DailyManager.ResetHourKst).ToString("yyyy-MM-dd"));
        RequireCurrentInitialization(owner, generation);
        await GGD.Events.EventChartLoader.InitializeAsync(owner);
        RequireCurrentInitialization(owner, generation);
        chartsPending = false;
        var chartError = await balanceCharts;
        if (chartError != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(chartError).Throw();
        RequireCurrentInitialization(owner, generation);

        // 3. 나머지는 병렬로 초기화하되, IsNewDay 상태를 참조함
        await UniTask.WhenAll(
            Profile.InitalizeAsync(),
            Mail.InitalizeAsync(),
            Character.InitalizeAsync(),
            Chief.InitializeAsync(),
            Shop.InitializeAsync(),
            Tutorial.InitializeAsync()
        );
        RequireCurrentInitialization(owner, generation);

        // Persist attendance/reset together after optional daily shop initialization finishes.
        if (Daily.IsNewDay) PlayerData.MarkDirty();
        await PlayerData.TrySaveAsync();
        RequireCurrentInitialization(owner, generation);
        if (_autosaveCts == null)
        {
            _autosaveCts = new CancellationTokenSource();
            AutosaveLoopAsync(_autosaveCts.Token).Forget();
        }
        // 계정 정보를 다 받은 뒤 광고 제거 미보유면 보상형 광고를 미리 받아 둔다. 로딩은 기다리지 않는다.
        // 광고 준비 실패가 로그인 실패로 번지지 않게 한다.
        try
        {
            if (PlayerData.IsReady && !PlayerData.HasRemoveAds)
            {
                var adSettings = UnityEngine.Resources.Load<BattleCurrencyRewardConfig>(BattleCurrencyRewardConfig.ResourcePath)?.ShopSettings;
                if (adSettings != null) GaeGGUL.Shop.ShopAds.Preload(adSettings.RewardedAdUnitIdAndroid);
            }
        }
        catch (Exception error) { UnityEngine.Debug.LogWarning("[Player] Ad preload skipped: " + error.Message); }
        OnAccountReady?.Invoke();
        completion.TrySetResult();
        }
        // 취소 토큰을 넘겨 호출자가 제한 시간 만료와 계정 교체 취소를 구분하게 한다.
        catch (OperationCanceledException error) { await SettleChartsAsync(); completion.TrySetCanceled(error.CancellationToken); }
        catch (Exception error) { await SettleChartsAsync(); completion.TrySetException(error); }
        finally
        {
            if (ReferenceEquals(_chartAttempt, attempt)) _chartAttempt = null;
            if (ReferenceEquals(_initialization, completion)) { _initialization = null; _initializingOwner = null; _onInitializationStep = null; }
        }

        // 실패한 시도의 차트 로드를 취소하고 끝날 때까지 기다린다(결과는 버린다).
        async UniTask SettleChartsAsync()
        {
            attempt.Cancel();
            if (!chartsPending) return;
            chartsPending = false;
            await balanceCharts;
        }
    }

    private static void RequireCurrentInitialization(string owner, int generation)
    {
        if (generation != _initializationGeneration || owner != BackEnd.Backend.UserInDate) throw new OperationCanceledException();
        ReportInitializationProgress();
    }

    /// <summary>계정 데이터를 받는 중 응답이 하나 도착했음을 알린다. 초기화 중이 아니면 아무 일도 하지 않는다.</summary>
    internal static void ReportInitializationProgress() => _onInitializationStep?.Invoke();

    // 모든 하위 매니저들의 데이터를 초기화합니다. (로그아웃, 계정 변경 시 호출)
    public static void ClearAll()
    {
        _initializationGeneration++;
        _chartAttempt?.Cancel();
        _initialization?.TrySetCanceled(); _initialization = null; _initializingOwner = null; _onInitializationStep = null;
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;
        _firstPendingSave = -1;
        _lastPendingSave = -1;
        IsBattleActive = false;
        _paused = false;
        _flush = null;
        _autosaveCts?.Cancel(); _autosaveCts?.Dispose(); _autosaveCts = null;
        Characters.Clear(); LobbyProgress.Clear(); GlobalData.SelectedParty = null;
        OnAccountCleared?.Invoke();
        RoundRecords.Clear();
        GGD.Events.EventChartLoader.Clear();
        PlayerData.Clear();
        Profile.Clear();
        Mail.Clear();
        Character.Clear();
        Chief.Clear();
        Shop.Clear();
        Daily.Clear();
        DailyData.Clear();
        WeeklyData.Clear();
        Tutorial.Clear();
        // 밸런스 차트는 마지막에 비운다. 위 Clear가 보내는 갱신 이벤트에 로비 화면(덱 강화 등)이 차트를 다시 읽는다.
        UnitBonusChart.Clear();
        GGD.BackendCharts.UnitTotemLevelBonusChart.Clear();
        GGD.BackendCharts.RunBalance.Chart.Clear();
        GGD.BackendCharts.SkillBalance.Chart.Clear();
        GGD.BackendCharts.DebuffChart.Clear();
        GGD.BackendCharts.TotemBalance.Chart.Clear();
        GGD.BackendCharts.SelectionCards.Chart.Clear();
        GGD.BackendCharts.BossPatterns.Chart.Clear();
        GGD.BackendCharts.PenaltyBalance.Chart.Clear();
        GGD.BackendCharts.OutgameBalance.Chart.Clear();
    }

    /// <summary>
    /// IsDirty가 true인 매니저들만 추출하여 뒤끝 DB에 부분 업데이트(UpdateV2)를 수행합니다.
    /// 게임 중 주요 시점에 동기적으로 바로 저장해야 할 때 호출합니다.
    /// </summary>
    public static UniTask UpdateDirtyDataAsync()
    {
        if (_flush != null) { _flushRequested = true; return _flush.Task; }
        CancelDebouncedSave();
        var completion = _flush = new UniTaskCompletionSource();
        FlushDirtyDataAsync(completion).Forget();
        return completion.Task;
    }

    private static async UniTaskVoid FlushDirtyDataAsync(UniTaskCompletionSource completion)
    {
        try
        {
            do
            {
                _flushRequested = false;
                var tasks = new System.Collections.Generic.List<UniTask>();

                // Character and Tutorial are aliases of these canonical account documents.
                Global.IClearable[] managers = {
                    PlayerData, Mail, Shop, Daily, RoundRecords, DailyData, WeeklyData, Characters, LobbyProgress
                };

                foreach (var manager in managers)
                    if (manager.IsDirty) tasks.Add(manager.SaveAsync());

                if (tasks.Count > 0)
                {
                    await UniTask.WhenAll(tasks);
                    UnityEngine.Debug.Log($"[Backend DB] 저장 요청 처리. 미확인 변경은 각 매니저에 보관됩니다. 요청 수: {tasks.Count}");
                }
            }
            while (ReferenceEquals(_flush, completion) && _flushRequested);
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
        finally { if (ReferenceEquals(_flush, completion)) _flush = null; }
    }

    private static UniTaskCompletionSource _flush;
    private static bool _flushRequested;
    private static System.Threading.CancellationTokenSource _debounceCts;
    private static CancellationTokenSource _autosaveCts;
    private static double _firstPendingSave = -1;
    private static double _lastPendingSave = -1;
    private static bool _paused;
    private static double _pausedAt;
    /// <summary>Battle deltas stay in memory until settlement; explicit transactions still save immediately.</summary>
    public static bool IsBattleActive { get; private set; }
    // 비용 규칙 R6(자동 저장 5~20분): 마지막 변경 후 5분 무변경, 첫 변경 후 최대 10분에 저장한다.
    // 변경은 로컬 저널에 바로 남고, 일시정지·종료·전투 종료·명시 저장은 즉시 보낸다.
    private const int DebounceDelayMs = 300000;
    private const int MaxSaveDelayMs = 600000;

    public static void BeginBattle()
    {
        IsBattleActive = true;
        CancelDebouncedSave();
    }

    public static void EndBattle()
    {
        if (!IsBattleActive) return;
        IsBattleActive = false;
        UpdateDirtyDataAsync().Forget();
    }

    /// <summary>Both lobby and battle HUDs may receive the same pause callback.</summary>
    public static void SetApplicationPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        if (paused)
        {
            _pausedAt = UnityEngine.Time.realtimeSinceStartupAsDouble;
            UpdateDirtyDataAsync().Forget();
        }
        else if (UnityEngine.Time.realtimeSinceStartupAsDouble - _pausedAt >= 60)
            PlayerData.ResumeAsync().Forget();
    }

    private static void CancelDebouncedSave()
    {
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;
        _firstPendingSave = _lastPendingSave = -1;
    }

    /// <summary>
    /// Local journals are immediate. Cloud writes coalesce for 5 minutes, bounded by a 10-minute flush.
    /// 유닛 연속 레벨업, 연속 골드 획득 등 잦은 상태 변화가 일어날 때 이 함수를 호출하세요.
    /// </summary>
    public static void RequestDebouncedSave()
    {
        if (IsBattleActive) return;
        _lastPendingSave = UnityEngine.Time.realtimeSinceStartupAsDouble;
        if (_firstPendingSave >= 0) return;
        _firstPendingSave = _lastPendingSave;
        _debounceCts = new System.Threading.CancellationTokenSource();

        DebouncedSaveTask(_debounceCts.Token).Forget();
    }

    private static async UniTaskVoid DebouncedSaveTask(System.Threading.CancellationToken token)
    {
        // One timer per batch. Later changes extend the quiet period without allocating a CTS each time.
        while (true)
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            int delay = (int)Math.Ceiling(Math.Max(0, Math.Min(
                DebounceDelayMs - (now - _lastPendingSave) * 1000,
                MaxSaveDelayMs - (now - _firstPendingSave) * 1000)));
            if (delay <= 0) break;
            if (await UniTask.Delay(delay, DelayType.Realtime, cancellationToken: token).SuppressCancellationThrow()) return;
        }
        await UpdateDirtyDataAsync();
    }

    private static async UniTaskVoid AutosaveLoopAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                // 저장 요청 없이 바뀐 데이터를 위한 점검. 저장할 변경이 있을 때만 쓴다(비용 규칙 R6).
                await UniTask.Delay(TimeSpan.FromSeconds(300), DelayType.Realtime, cancellationToken: token);
                try { if (!IsBattleActive && _firstPendingSave < 0) await UpdateDirtyDataAsync(); }
                catch (Exception error) { UnityEngine.Debug.LogWarning("[Save] Pending changes retained: " + error.Message); }
            }
        }
        catch (OperationCanceledException) { }
    }
}

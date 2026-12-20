using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>전투 탭의 최고 기록, 도달 보상, 출격 비용을 받아 화면에 넣고 보상 수령을 처리한다. 트랙과 말풍선은 LobbyBattleView가 그린다.</summary>
public sealed class LobbyBattlePresenter
{
    // Production IngameScene currently authors NORMAL; HARD is an inactive draft, not a lobby selection.
    private const string RecordMode = "NORMAL";
    private const float RecordRetrySeconds = 30f;
    // 실패한 기록 조회·저장의 자동 재시도는 탭을 열 때마다 최대 3회(비용 규칙 R3). 이후는 기록을 눌러 재시도한다.
    private const int MaxAutoRecordRetries = 3;
    // 다른 기기 변경을 위해 기록·보상 상태는 10분이 지나면 탭을 열 때 다시 받는다(비용 규칙 R2, 5~20분).
    private const float StateCacheSeconds = 600f;

    private readonly LobbyBattleView _view;
    private readonly StaminaConfig _staminaConfig;
    private PlayerDataController _playerData;
    private RoundReachRewards.Definition[] _rewards = Array.Empty<RoundReachRewards.Definition>();
    private CancellationTokenSource _rewardLoad;
    private bool _claimingReward;
    private bool _rewardsReady;
    // 수령 응답을 못 받으면 서버가 이미 확정했을 수 있다. 다음에 열 때 상태를 다시 받는다.
    private bool _reloadRewards;
    // 실패 안내만 담는다. 조회 중에는 문구를 띄우지 않고, 서버 설정 전이면 말풍선이 잠긴 채 사유만 로그에 남는다.
    private string _rewardStatus = "";
    private float _nextRecordRetry;
    private int _recordRetries;
    private float _recordsFetchedAt;
    private float _rewardsLoadedAt;

    public LobbyBattlePresenter(LobbyBattleView view, StaminaConfig staminaConfig)
    {
        _view = view; _staminaConfig = staminaConfig;
    }

    /// <summary>탭이 켜질 때. 기록과 보상 상태는 필요한 경우에만 다시 받는다.</summary>
    public void Open()
    {
        Player.RoundRecords.OnChanged += RefreshRecord;
        RefreshRecord();
        // 기록과 보상 상태는 로그인·정산·수령 응답으로 갱신된다. 탭을 열 때마다 받지 않고
        // 실패했거나 아직 못 받았거나 10분이 지났을 때만 받는다(비용 규칙 R2).
        _recordRetries = 0;
        if (!string.IsNullOrEmpty(Player.RoundRecords.Status) || Time.unscaledTime - _recordsFetchedAt >= StateCacheSeconds) RetryRecords();
        _playerData = Player.PlayerData;
        if (_playerData != null) _playerData.OnUpdateUI += RefreshStamina;
        // RefreshStamina보다 먼저 시작해야 세션 변경 시 두 번 조회하지 않는다.
        if (!_rewardsReady || _reloadRewards || Time.unscaledTime - _rewardsLoadedAt >= StateCacheSeconds
            || EconomyGateway.Enabled && _playerData?.HasServerRoundRewardClaims != true) LoadRewardsAsync().Forget();
        RefreshStamina(_playerData?.Data);
    }

    /// <summary>탭이 꺼질 때.</summary>
    public void Close()
    {
        // 진행 중이던 조회를 끊으면 _rewardsReady가 false로 남아 다음에 열 때 다시 받는다. 받은 상태는 유지한다.
        _rewardLoad?.Cancel(); _rewardLoad?.Dispose(); _rewardLoad = null;
        Player.RoundRecords.OnChanged -= RefreshRecord;
        if (_playerData != null) _playerData.OnUpdateUI -= RefreshStamina;
        _playerData = null;
    }

    /// <summary>화면을 다 만든 뒤 한 번 전체를 채운다.</summary>
    public void RefreshAll()
    {
        _view.ShowBestRound(Player.RoundRecords.GetBest(RecordMode));
        RefreshRecord();
        RefreshStamina(_playerData?.Data);
    }

    // ── 기록 ───────────────────────────────────────────────────

    /// <summary>실패한 기록 조회를 30초 간격으로 정해진 횟수만 다시 시도한다.</summary>
    public void Tick()
    {
        if (Time.unscaledTime < _nextRecordRetry || _recordRetries >= MaxAutoRecordRetries
            || string.IsNullOrEmpty(Player.RoundRecords.Status)) return;
        _recordRetries++;
        RetryRecords();
    }

    public void RetryFailedRecords()
    {
        if (!string.IsNullOrEmpty(Player.RoundRecords.Status)) RetryRecords();
    }

    public void RetryRecords()
    {
        _nextRecordRetry = Time.unscaledTime + RecordRetrySeconds;
        _recordsFetchedAt = Time.unscaledTime;
        Player.RoundRecords.RefreshAsync().Forget();
    }

    private void RefreshRecord()
    {
        RefreshRewards();
        _view.ShowRecord(Player.RoundRecords.GetBest(RecordMode), Player.RoundRecords.Status, _rewardStatus);
    }

    // ── 출격 비용 ──────────────────────────────────────────────

    private void RefreshStamina(PlayerData data)
    {
        RefreshRewards();
        // 세션이 바뀌면 서버 수령 목록이 비워지므로(Clear) 탭을 다시 열지 않아도 한 번 다시 받는다.
        if (EconomyGateway.Enabled && _rewardsReady && _playerData != null && _playerData.IsReady
            && !_playerData.HasServerRoundRewardClaims)
            LoadRewardsAsync().Forget();
        if (_staminaConfig == null) { _view.ShowEntryCost(null, true); return; }
        int cost = _staminaConfig.CurrentStageEntryCost;
        _view.ShowEntryCost(cost, data == null || data.Stamina >= cost);
        _view.ShowPartyName(GlobalData.SelectedParty != null ? GlobalData.SelectedParty.DisplayName : L10n.Get("battle_tab_party"));
    }

    // ── 도달 보상 ──────────────────────────────────────────────

    private void RefreshRewards()
    {
        // 서버 경제는 서버 검증 정산의 NORMAL 최고 기록과 서버 수령 원장으로 판정한다.
        bool server = EconomyGateway.Enabled;
        int best = server ? _playerData?.ServerBestRoundNormal ?? 0 : Player.RoundRecords.GetConfirmedBest(RecordMode) ?? 0;
        for (int i = 0; i < _rewards.Length && i < _view.RewardCount; i++)
        {
            var reward = _rewards[i];
            bool claimed = server ? _playerData?.IsServerRoundRewardClaimed(reward.RewardKey) == true
                : _playerData?.Data?.RoundRewardClaims?.Contains(reward.RewardKey) == true;
            bool ready = _rewardsReady && _playerData?.IsReady == true && best >= reward.Round
                && (!server || _playerData.HasServerRoundRewardClaims);
            _view.ShowRewardState(i, claimed, ready, !claimed && ready && !_claimingReward,
                claimed ? (!server && _playerData.IsDirty ? L10n.Get("save_waiting") : "")
                : ready ? "" : L10n.GetFormatted("battle_tab_reach_round", reward.Round));
        }
    }

    private async UniTaskVoid LoadRewardsAsync()
    {
        _rewardsReady = false;
        _reloadRewards = false;
        _rewardsLoadedAt = Time.unscaledTime;
        _rewardStatus = "";
        RefreshRecord();
        _rewardLoad?.Cancel(); _rewardLoad?.Dispose();
        _rewardLoad = new CancellationTokenSource();
        var source = _rewardLoad;
        var token = source.Token;
        try
        {
            // 로그인과 계정 데이터보다 먼저 켜지면(편집기에서 로비 씬을 바로 실행) 실패로 띄우지 않고 기다렸다 받는다.
            await UniTask.WaitUntil(() => BackEnd.Backend.IsLogin && _playerData?.IsReady == true, cancellationToken: token);
            RoundReachRewards.Definition[] rewards;
            using (source.CancelAfterSlim(TimeSpan.FromSeconds(30), DelayType.Realtime)) // 차트만. 서버 조회는 호출이 따로 제한한다.
                rewards = await RoundReachRewards.LoadAsync(token);
            token.ThrowIfCancellationRequested();
            // 서버 상태를 못 받으면 버블은 그리되 수령은 잠근다.
            string serverStatus = "ready";
            if (EconomyGateway.Enabled)
            {
                var player = _playerData;
                serverStatus = player == null ? "account_not_ready" : await EconomyGateway.LoadRoundRewardStatusAsync(player, token);
                token.ThrowIfCancellationRequested();
            }
            await UniTask.WaitUntil(() => _view.IsBuilt, cancellationToken: token);
            _rewards = rewards;
            _view.BuildRewards(rewards);
            _rewardsReady = serverStatus == "ready";
            if (!_rewardsReady) Debug.LogWarning("[RoundRewards] status " + serverStatus);
            _rewardStatus = _rewardsReady || serverStatus == "round_reward_not_configured" ? "" : L10n.Get("battle_tab_reward_status_failed");
            RefreshRecord();
        }
        catch (OperationCanceledException) {
            if (source == _rewardLoad && _view != null && _view.isActiveAndEnabled) {
                _rewardStatus = L10n.Get("battle_tab_reward_timeout");
                RefreshRecord();
            }
        }
        catch (Exception error) {
            if (source != _rewardLoad) return; // 끊긴 이전 조회의 늦은 실패가 새 결과를 덮지 않게 한다.
            _rewardStatus = L10n.Get("battle_tab_reward_failed");
            RefreshRecord();
            Debug.LogWarning("[RoundRewards] " + error.Message);
        }
    }

    /// <summary>말풍선을 눌렀다.</summary>
    public void ClaimReward(int index)
    {
        if (index >= 0 && index < _rewards.Length) ClaimRewardAsync(_rewards[index]).Forget();
    }

    private async UniTaskVoid ClaimRewardAsync(RoundReachRewards.Definition reward)
    {
        if (_claimingReward || _playerData == null) return;
        _claimingReward = true; RefreshRewards();
        bool saved = false;
        try { saved = await _playerData.ClaimRoundRewardAsync(reward); }
        catch (Exception error) { Debug.LogWarning("[RoundRewards] " + error.Message); }
        finally
        {
            _claimingReward = false;
            if (!saved) _reloadRewards = true;
            if (_view != null)
            {
                RefreshRewards();
                int index = Array.IndexOf(_rewards, reward);
                if (!saved && index >= 0) _view.ShowRewardMessage(index, L10n.Get("battle_tab_claim_retry"));
            }
        }
    }
}

using DG.Tweening;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Cysharp.Threading.Tasks;

/// <summary>Production battle-tab presentation. Persistent records and rewards are supplied separately.</summary>
public sealed class LobbyBattleView : MonoBehaviour
{
    private struct RoundMarker
    {
        internal RectTransform Rect;
        internal int Round;
        internal float Offset;
    }
    [SerializeField] private ScrollRect _scroll;
    [SerializeField] private RectTransform _content;
    [SerializeField] private TMP_FontAsset _labelFont;
    [SerializeField] private TMP_FontAsset _numberFont;
    [SerializeField] private Sprite _roundedSprite;
    [SerializeField] private Sprite _circleSprite;
    [SerializeField] private Sprite _chiefSprite;
    [SerializeField] private Sprite[] _bossSprites;
    [SerializeField] private Sprite _goldIcon;
    [SerializeField] private Sprite _diamondIcon;
    [SerializeField] private Sprite _checkIcon;
    private RoundReachRewards.Definition[] _roundRewards = System.Array.Empty<RoundReachRewards.Definition>();
    private readonly List<GameObject> _rewardBubbles = new();
    private readonly List<System.Action> _refreshRewards = new();
    private System.Threading.CancellationTokenSource _rewardLoad;
    private bool _claimingReward;
    private bool _rewardsReady;
    // 실패 안내만 담는다. 조회 중에는 문구를 띄우지 않고, 서버 설정 전이면 말풍선이 잠긴 채 사유만 로그에 남는다.
    private string _rewardStatus = "";
    [SerializeField] private Button _bestButton;
    [SerializeField] private TMP_Text _bestValue;
    [SerializeField] private Button _startButton;
    [SerializeField] private Button _partyButton;
    [SerializeField] private TMP_Text _staminaCostText;
    [SerializeField] private TMP_Text _partySubtitle;
    [SerializeField] private UI_PartySelectView _partyView;
    [SerializeField] private StaminaConfig _staminaConfig;
    [Header("Track layout in canvas units")]
    [SerializeField] private int _maxRound = 100;
    [SerializeField] private int _markerStep = 5;
    [SerializeField] private int _milestoneStep = 10;
    [SerializeField] private float _pixelsPerRound = 62f;
    [SerializeField] private float _bottomPadding = 330f;
    [SerializeField, Range(0f, 1f)] private float _focusRatio = 0.22f;
    [SerializeField] private float _chiefSize = 206f;
    private RectTransform _chief;
    private RectTransform _chiefBody;
    private TMP_Text _positionLabel;
    private Tween _hover;
    private Tween _focus;
    private PlayerDataController _playerData;
    private bool _built;
    private int? _bestRound;
    private Vector2 _viewportSize;
    private readonly List<RoundMarker> _roundMarkers = new List<RoundMarker>();
    private const float GoalTopSpace = 220f;
    private static readonly Vector2 BubbleOffset = new Vector2(170f, 196f);
    private static readonly Vector2 BubbleSize = new Vector2(140f, 128f);
    private const float BubbleBorder = 4f;
    private const float BubbleCornerScale = 0.4f; // < 1 widens the sliced corner radius.
    private static readonly Color BubbleFill = new Color(1f, 0.80f, 0.29f); // 수령 가능
    private static readonly Color BubbleLockedFill = Color.white;
    private static readonly Color BubbleClaimedDim = new Color(0f, 0f, 0f, 0.55f);
    private static readonly Color BubbleOutline = new Color(0.36f, 0.21f, 0.11f);
    // Production IngameScene currently authors NORMAL; HARD is an inactive draft, not a lobby selection.
    private const string RecordMode = "NORMAL";
    private float _nextRecordRetry;
    private const float RecordRetrySeconds = 30f;
    // 실패한 기록 조회·저장의 자동 재시도는 탭을 열 때마다 최대 3회(비용 규칙 R3). 이후는 기록을 눌러 재시도한다.
    private const int MaxAutoRecordRetries = 3;
    private int _recordRetries;
    // 다른 기기 변경을 위해 기록·보상 상태는 10분이 지나면 탭을 열 때 다시 받는다(비용 규칙 R2, 5~20분).
    private const float StateCacheSeconds = 600f;
    private float _recordsFetchedAt;
    private float _rewardsLoadedAt;
    // 수령 응답을 못 받으면 서버가 이미 확정했을 수 있다. 다음에 열 때 상태를 다시 받는다.
    private bool _reloadRewards;

    private void Awake()
    {
        _bestButton.onClick.AddListener(FocusCurrent);
        _bestButton.onClick.AddListener(RetryRecords);
        _partyButton.gameObject.SetActive(false);
        _startButton.onClick.AddListener(StartBattle);
    }

    private void Start()
    {
        BuildOfferContainer();
        Canvas.ForceUpdateCanvases();
        BuildTrack();
        _built = true;
        ShowBestRound(Player.RoundRecords.GetBest(RecordMode));
        RefreshRecord();
        RefreshStamina(_playerData?.Data);
        StartHover();
    }

    /// <summary>Dedicated icon/banner parent. Content stays empty until real offers and eligibility are configured.</summary>
    public RectTransform OfferContainer { get; private set; }

    private void BuildOfferContainer()
    {
        OfferContainer = new GameObject("BattleOfferIcons", typeof(RectTransform)).GetComponent<RectTransform>();
        OfferContainer.SetParent(transform, false);
        OfferContainer.anchorMin = OfferContainer.anchorMax = Vector2.one;
        OfferContainer.pivot = Vector2.one; OfferContainer.anchoredPosition = new Vector2(-24, -100);
        OfferContainer.sizeDelta = new Vector2(160, 320);
        BottomPanelController tabs = null;
        foreach (var root in gameObject.scene.GetRootGameObjects())
        { tabs = root.GetComponentInChildren<BottomPanelController>(true); if (tabs != null) break; }
        OfferContainer.gameObject.AddComponent<LobbyOfferVisibility>().Configure(tabs);
    }

    private void OnEnable()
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
        if (_built) StartHover();
    }

    private void OnDisable()
    {
        // 진행 중이던 조회를 끊으면 _rewardsReady가 false로 남아 다음에 열 때 다시 받는다. 받은 상태는 유지한다.
        _rewardLoad?.Cancel(); _rewardLoad?.Dispose(); _rewardLoad = null;
        Player.RoundRecords.OnChanged -= RefreshRecord;
        if (_playerData != null) _playerData.OnUpdateUI -= RefreshStamina;
        _playerData = null;
        _hover?.Kill(); _hover = null;
        _focus?.Kill(); _focus = null;
        _scroll.StopMovement();
        if (_chiefBody != null) _chiefBody.anchoredPosition = new Vector2(0f, 14f);
    }

    private void OnDestroy()
    {
        _bestButton.onClick.RemoveListener(FocusCurrent);
        _bestButton.onClick.RemoveListener(RetryRecords);
        _startButton.onClick.RemoveListener(StartBattle);
    }

    /// <summary>Displays a supplied record; null is unknown, never a fabricated sample record.</summary>
    public void ShowBestRound(int? bestRound)
    {
        _bestRound = bestRound.HasValue ? Mathf.Max(0, bestRound.Value) : (int?)null;
        if (!_built) return;
        _bestValue.text = _bestRound.HasValue ? _bestRound.Value.ToString() : "—";
        _positionLabel.text = _bestRound.HasValue ? L10n.GetFormatted("battle_tab_round", _bestRound.Value) : L10n.Get("battle_tab_ready");
        _chief.anchoredPosition = new Vector2(0f, RoundY(TrackRound));
        Canvas.ForceUpdateCanvases();
        FocusImmediately();
    }

    private int TrackRound => Mathf.Min(_bestRound ?? 0, _maxRound);

    private void RefreshRecord()
    {
        RefreshRewards();
        int? best = Player.RoundRecords.GetBest(RecordMode);
        if (!_built || best != _bestRound) ShowBestRound(best);
        if (!_built) return;
        _positionLabel.text = best.HasValue ? L10n.GetFormatted("battle_tab_round", best.Value) : L10n.Get("battle_tab_ready");
        if (!string.IsNullOrEmpty(Player.RoundRecords.Status))
            _positionLabel.text += "\n<size=65%>" + Player.RoundRecords.Status + "</size>";
        if (!string.IsNullOrEmpty(_rewardStatus))
            _positionLabel.text += "\n<size=65%>" + _rewardStatus + "</size>";
        ((RectTransform)_positionLabel.transform.parent).sizeDelta = new Vector2(340f,
            string.IsNullOrEmpty(Player.RoundRecords.Status) && string.IsNullOrEmpty(_rewardStatus) ? 58f : 110f);
    }

    private void RetryRecords()
    {
        _nextRecordRetry = Time.unscaledTime + RecordRetrySeconds;
        _recordsFetchedAt = Time.unscaledTime;
        Player.RoundRecords.RefreshAsync().Forget();
    }

    private void OnApplicationPause(bool paused)
    {
        if (!paused && !string.IsNullOrEmpty(Player.RoundRecords.Status)) RetryRecords();
    }

    private void StartBattle()
    {
        _partyView?.StartDefaultGame();
    }

    private void RefreshStamina(PlayerData data)
    {
        RefreshRewards();
        // 세션이 바뀌면 서버 수령 목록이 비워지므로(Clear) 탭을 다시 열지 않아도 한 번 다시 받는다.
        if (EconomyGateway.Enabled && _rewardsReady && _playerData != null && _playerData.IsReady
            && !_playerData.HasServerRoundRewardClaims)
            LoadRewardsAsync().Forget();
        if (_staminaCostText == null) return;
        if (_staminaConfig == null) { _staminaCostText.text = "—"; return; }
        _staminaCostText.text = _staminaConfig.CurrentStageEntryCost.ToString();
        _staminaCostText.color = data != null && data.Stamina < _staminaConfig.CurrentStageEntryCost
            ? new Color(1f, 0.38f, 0.38f) : Color.white;
        if (_partySubtitle != null)
            _partySubtitle.text = GlobalData.SelectedParty != null ? GlobalData.SelectedParty.DisplayName : L10n.Get("battle_tab_party");
    }

    private void LateUpdate()
    {
        if (Time.unscaledTime >= _nextRecordRetry && _recordRetries < MaxAutoRecordRetries
            && !string.IsNullOrEmpty(Player.RoundRecords.Status)) { _recordRetries++; RetryRecords(); }
        if (!_built || _scroll.viewport.rect.size == _viewportSize) return;
        // Respond to safe-area/aspect changes without overriding normal user dragging.
        _focus?.Kill(); _focus = null;
        UpdateTrackLayout();
        FocusImmediately();
    }

    private float RoundY(float round)
    {
        float available = _scroll.viewport.rect.height * (1f - _focusRatio) - GoalTopSpace;
        float spacing = Mathf.Min(_pixelsPerRound, Mathf.Max(1f, available / _milestoneStep));
        return _bottomPadding + round * spacing;
    }

    private void UpdateTrackLayout()
    {
        float height = RoundY(_maxRound) + _scroll.viewport.rect.height;
        _content.sizeDelta = new Vector2(_content.sizeDelta.x, height);
        foreach (var marker in _roundMarkers)
            marker.Rect.anchoredPosition = new Vector2(marker.Rect.anchoredPosition.x, RoundY(marker.Round) + marker.Offset);
        _chief.anchoredPosition = new Vector2(0f, RoundY(TrackRound));
    }

    private void PlaceRound(RectTransform rect, int round, Vector2 offset, Vector2 size)
    {
        Place(rect, new Vector2(offset.x, RoundY(round) + offset.y), size);
        _roundMarkers.Add(new RoundMarker { Rect = rect, Round = round, Offset = offset.y });
    }

    private float FocusPosition()
    {
        float height = _scroll.viewport.rect.height;
        float range = _content.rect.height - height;
        return range <= 0f ? 0f : Mathf.Clamp01((RoundY(TrackRound) - height * _focusRatio) / range);
    }

    private void FocusImmediately()
    {
        _viewportSize = _scroll.viewport.rect.size;
        _scroll.StopMovement();
        _scroll.verticalNormalizedPosition = FocusPosition();
    }

    private void FocusCurrent()
    {
        _focus?.Kill();
        _scroll.StopMovement();
        _focus = _scroll.DOVerticalNormalizedPos(FocusPosition(), 0.28f).SetEase(Ease.OutCubic).SetUpdate(true);
    }

    private void StartHover()
    {
        _hover?.Kill();
        if (_chiefBody == null) return;
        _chiefBody.anchoredPosition = new Vector2(0f, 14f);
        _hover = _chiefBody.DOAnchorPosY(20f, 1.1f).SetEase(Ease.InOutSine)
            .SetLoops(-1, LoopType.Yoyo).SetUpdate(true);
    }

    private void BuildTrack()
    {
        float height = RoundY(_maxRound) + _scroll.viewport.rect.height;
        _content.sizeDelta = new Vector2(_content.sizeDelta.x, height);
        // Draw progression directly over the authored cloud backdrop. Horizontal
        // anchors use the available screen width instead of a narrow fixed road.
        for (int round = _markerStep; round <= _maxRound; round += _markerStep)
        {
            // Soft lavender marks dissolve toward the cloud edges, leaving the
            // central number readable without dividing the scene into boxes.
            for (int segment = 0; segment < 4; segment++)
            {
                float distance = 0.085f + segment * 0.065f;
                float alpha = Mathf.Lerp(0.24f, 0.06f, segment / 3f);
                foreach (float side in new[] { -1f, 1f })
                {
                    var dash = Image($"Tick{round}_{side}_{segment}", _content, _roundedSprite,
                        new Color(0.78f, 0.75f, 0.94f, alpha));
                    dash.type = UnityEngine.UI.Image.Type.Sliced;
                    PlaceRound(dash.rectTransform, round, Vector2.zero, new Vector2(0f, 4f));
                    float center = 0.5f + side * distance;
                    dash.rectTransform.anchorMin = new Vector2(center - 0.018f, 0f);
                    dash.rectTransform.anchorMax = new Vector2(center + 0.018f, 0f);
                }
            }
            var number = Text("Round" + round, _content, round.ToString(), _numberFont, 42f, new Color(0.83f, 0.80f, 0.96f, 0.88f));
            PlaceRound(number.rectTransform, round, Vector2.zero, new Vector2(100f, 54f));
            if (round % _milestoneStep == 0) BuildMilestone(round);
        }
        BuildChief();
        foreach (var reward in _roundRewards) BuildRewardBubble(reward);
    }

    private void BuildMilestone(int round)
    {
        int index = round / _milestoneStep - 1;
        Sprite sprite = _bossSprites != null && _bossSprites.Length > 0 ? _bossSprites[index % _bossSprites.Length] : null;
        var boss = Image("Boss" + round, _content, sprite, index == 0 ? Color.white : new Color(0.09f, 0.07f, 0.15f, 0.7f));
        boss.preserveAspect = true;
        PlaceRound(boss.rectTransform, round, new Vector2(0f, 118f), new Vector2(174f, 174f));

    }

    // Reward card at the boss's upper right, between this round's dashes and the next marker.
    private void BuildRewardBubble(RoundReachRewards.Definition reward)
    {
        int round = reward.Round;
        var bubble = new GameObject("Milestone" + round, typeof(RectTransform)).GetComponent<RectTransform>();
        bubble.SetParent(_content, false);
        _rewardBubbles.Add(bubble.gameObject);
        PlaceRound(bubble, round, BubbleOffset, BubbleSize);
        BubblePart("BodyOutline", bubble, BubbleOutline, BubbleSize + Vector2.one * BubbleBorder * 2f);
        var fill = BubblePart("BodyFill", bubble, BubbleFill, BubbleSize);
        var icon = Image("RewardIcon", bubble, reward.Currency == "Diamond" ? _diamondIcon : _goldIcon, Color.white);
        icon.preserveAspect = true;
        Center(icon.rectTransform, new Vector2(0f, 16f), new Vector2(76f, 76f));
        var amount = Text("Amount", bubble, reward.Amount.ToString("N0"), _labelFont, 26f, BubbleOutline);
        Center(amount.rectTransform, new Vector2(0f, -38f), new Vector2(BubbleSize.x, 32f));
        var claimedDim = BubblePart("ClaimedDim", bubble, BubbleClaimedDim, BubbleSize + Vector2.one * BubbleBorder * 2f);
        var check = Image("ClaimedCheck", claimedDim.transform, _checkIcon, Color.white);
        check.preserveAspect = true;
        Center(check.rectTransform, Vector2.zero, new Vector2(84f, 84f));
        var status = Text("ClaimStatus", bubble, "", _labelFont, 22f, Color.white);
        Center(status.rectTransform, new Vector2(0f, -82f), new Vector2(220f, 40f));
        var hit = Image("ClaimHit", bubble, null, new Color(1, 1, 1, 0));
        hit.raycastTarget = true; // Image()가 끈 클릭을 켜야 수령 버튼이 눌린다.
        Center(hit.rectTransform, Vector2.zero, BubbleSize);
        var button = hit.gameObject.AddComponent<Button>();
        button.targetGraphic = hit;
        button.onClick.AddListener(() => ClaimRewardAsync(reward, status).Forget());
        _refreshRewards.Add(() => {
            // 서버 경제는 서버 검증 정산의 NORMAL 최고 기록과 서버 수령 원장으로 판정한다.
            bool server = EconomyGateway.Enabled;
            bool claimed = server ? _playerData?.IsServerRoundRewardClaimed(reward.RewardKey) == true
                : _playerData?.Data?.RoundRewardClaims?.Contains(reward.RewardKey) == true;
            int best = server ? _playerData?.ServerBestRoundNormal ?? 0 : Player.RoundRecords.GetConfirmedBest(RecordMode) ?? 0;
            bool ready = _rewardsReady && _playerData?.IsReady == true && best >= round
                && (!server || _playerData.HasServerRoundRewardClaims);
            button.interactable = !claimed && ready && !_claimingReward;
            fill.color = ready || claimed ? BubbleFill : BubbleLockedFill;
            claimedDim.gameObject.SetActive(claimed);
            status.text = claimed ? (!server && _playerData.IsDirty ? L10n.Get("save_waiting") : "") : ready ? "" : L10n.GetFormatted("battle_tab_reach_round", round);
        });
        RefreshRewards();
    }

    private void RefreshRewards()
    {
        foreach (var refresh in _refreshRewards) refresh();
    }

    private async UniTaskVoid LoadRewardsAsync()
    {
        _rewardsReady = false;
        _reloadRewards = false;
        _rewardsLoadedAt = Time.unscaledTime;
        _rewardStatus = "";
        RefreshRecord();
        _rewardLoad?.Cancel(); _rewardLoad?.Dispose();
        _rewardLoad = new System.Threading.CancellationTokenSource();
        var source = _rewardLoad;
        var token = source.Token;
        try
        {
            // 로그인과 계정 데이터보다 먼저 켜지면(편집기에서 로비 씬을 바로 실행) 실패로 띄우지 않고 기다렸다 받는다.
            await UniTask.WaitUntil(() => BackEnd.Backend.IsLogin && _playerData?.IsReady == true, cancellationToken: token);
            RoundReachRewards.Definition[] rewards;
            using (source.CancelAfterSlim(System.TimeSpan.FromSeconds(30), DelayType.Realtime)) // 차트만. 서버 조회는 호출이 따로 제한한다.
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
            _roundRewards = rewards;
            await UniTask.WaitUntil(() => _built, cancellationToken: token);
            _refreshRewards.Clear();
            foreach (var bubble in _rewardBubbles) {
                _roundMarkers.RemoveAll(m => m.Rect == bubble.transform);
                Destroy(bubble);
            }
            _rewardBubbles.Clear();
            foreach (var reward in rewards) {
                _maxRound = Mathf.Max(_maxRound, reward.Round);
                BuildRewardBubble(reward);
            }
            UpdateTrackLayout();
            _rewardsReady = serverStatus == "ready";
            if (!_rewardsReady) Debug.LogWarning("[RoundRewards] status " + serverStatus);
            _rewardStatus = _rewardsReady || serverStatus == "round_reward_not_configured" ? "" : L10n.Get("battle_tab_reward_status_failed");
            RefreshRecord();
        }
        catch (System.OperationCanceledException) {
            if (source == _rewardLoad && isActiveAndEnabled) {
                _rewardStatus = L10n.Get("battle_tab_reward_timeout");
                RefreshRecord();
            }
        }
        catch (System.Exception error) {
            if (source != _rewardLoad) return; // 끊긴 이전 조회의 늦은 실패가 새 결과를 덮지 않게 한다.
            _rewardStatus = L10n.Get("battle_tab_reward_failed");
            RefreshRecord();
            Debug.LogWarning("[RoundRewards] " + error.Message);
        }
    }

    private async UniTaskVoid ClaimRewardAsync(RoundReachRewards.Definition reward, TMP_Text status)
    {
        if (_claimingReward || _playerData == null) return;
        _claimingReward = true; RefreshRewards();
        try {
            bool saved = await _playerData.ClaimRoundRewardAsync(reward);
            RefreshRewards();
            if (!saved) _reloadRewards = true;
            if (!saved && status != null) status.text = L10n.Get("battle_tab_claim_retry");
        }
        catch (System.Exception error) { _reloadRewards = true; Debug.LogWarning("[RoundRewards] " + error.Message); }
        finally { _claimingReward = false; RefreshRewards(); }
    }

    private Image BubblePart(string name, RectTransform parent, Color color, Vector2 size)
    {
        var part = Image(name, parent, _roundedSprite, color);
        part.type = UnityEngine.UI.Image.Type.Sliced;
        part.pixelsPerUnitMultiplier = BubbleCornerScale;
        Center(part.rectTransform, Vector2.zero, size);
        return part;
    }

    private void BuildChief()
    {
        _chief = new GameObject("ProgressChief", typeof(RectTransform)).GetComponent<RectTransform>();
        _chief.SetParent(_content, false);
        Place(_chief, new Vector2(0f, RoundY(0)), new Vector2(_chiefSize, _chiefSize));
        var shadow = Image("GroundRing", _chief, _circleSprite, new Color(0.46f, 0.32f, 0.82f, 0.8f));
        Center(shadow.rectTransform, Vector2.zero, new Vector2(168f, 32f));
        var inner = Image("GroundCenter", _chief, _circleSprite, new Color(0.1f, 0.09f, 0.2f, 0.8f));
        Center(inner.rectTransform, Vector2.zero, new Vector2(136f, 19f));
        var body = Image("ChiefBody", _chief, _chiefSprite, Color.white);
        body.preserveAspect = true;
        _chiefBody = body.rectTransform;
        Center(_chiefBody, new Vector2(0f, 14f), new Vector2(_chiefSize, _chiefSize));
        _chiefBody.pivot = new Vector2(0.5f, 0f);
        var badge = Image("PositionBadge", _chief, _roundedSprite, new Color(0.13f, 0.10f, 0.23f, 0.97f));
        badge.type = UnityEngine.UI.Image.Type.Sliced;
        Center(badge.rectTransform, new Vector2(0f, -58f), new Vector2(240f, 58f));
        _positionLabel = Text("PositionLabel", badge.transform, L10n.Get("battle_tab_ready"), _labelFont, 26f, new Color(1f, 0.86f, 0.5f));
        Stretch(_positionLabel.rectTransform);
    }

    private static Image Image(string name, Transform parent, Sprite sprite, Color color)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(UnityEngine.UI.Image));
        go.transform.SetParent(parent, false);
        var image = go.GetComponent<UnityEngine.UI.Image>();
        image.sprite = sprite; image.color = color; image.raycastTarget = false;
        return image;
    }

    private static TMP_Text Text(string name, Transform parent, string value, TMP_FontAsset font, float size, Color color)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(TextMeshProUGUI));
        go.transform.SetParent(parent, false);
        var text = go.GetComponent<TextMeshProUGUI>();
        text.font = font; text.text = value; text.fontSize = size; text.color = color;
        text.alignment = TextAlignmentOptions.Center; text.raycastTarget = false;
        text.textWrappingMode = TextWrappingModes.NoWrap;
        return text;
    }

    private static void Place(RectTransform rect, Vector2 position, Vector2 size)
    {
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0f);
        rect.pivot = new Vector2(0.5f, 0.5f); rect.sizeDelta = size; rect.anchoredPosition = position;
    }
    private static void Center(RectTransform rect, Vector2 position, Vector2 size)
    {
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = size; rect.anchoredPosition = position;
    }
    private static void Stretch(RectTransform rect)
    {
        rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one;
        rect.offsetMin = rect.offsetMax = Vector2.zero;
    }
}

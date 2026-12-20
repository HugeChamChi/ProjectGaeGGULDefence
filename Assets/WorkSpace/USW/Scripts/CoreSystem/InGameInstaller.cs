using Cysharp.Threading.Tasks;
using VContainer;
using UnityEngine;

/// <summary>
/// 인게임 씬 배선 담당. 로직 없음 — UI 이벤트와 시스템 메서드를 연결하는 역할만.
/// </summary>
public class InGameInstaller : MonoBehaviour
{
    [Inject] private GameManager _gameManager;
    [Inject] private WaveManager _waveManager;
    [Inject] private BossManager _bossManager;
    [Inject] private MergeManager _mergeManager;
    [Inject] private UnitSpawner _spawnerManager;
    [Inject] private GridManager _gridManager;
    [Inject] private InputManager _inputManager;
    [Inject] private TotemSpawner _totemManager;
    [Inject] private ChieftainSelection _chieftainSelection;
    [Inject] private IChiefSelectionReader _chiefEffects;
    [Inject] private DebuffInfoPresenter _effectInfo;
    [Header("Center Toast")]
    [SerializeField] private CenterToast _centerToast;
    [Header("Chief Active Skill")]
    [SerializeField] private UI_ChiefSkillButtonView _chiefSkillButtonView;

    [Header("Unit Action Popup")]
    [SerializeField] private GaeGGUL.UI.Unit.UI_UnitInfoPanel _unitInfoPanel;

    [Header("Totem Action Popup")]
    [SerializeField] private TotemActionPopupUI _totemActionPopup;
    [SerializeField] private SellTotemButtonUI _sellTotemButton;
    [SerializeField] private UI_TotemInfoPanel _totemInfoPanel;

    [Header("Boss Encounter")]
    [SerializeField] private UI_BossEncounter _bossEncounterUI;

    [Header("Wave Info")]
    [SerializeField] private UI_WaveText _waveTextUI;
    [SerializeField] private BossClearPresentation _bossClearPresentation;
    [Inject] private TimerController _timerController;
    [Inject] private UIManager _uiManager;


    // 임시
    private void Awake()
    {
        HSD.UI.Setting.FrameRatePreference.ApplySaved();
    }

    private void Start()
    {
        if (_spawnerManager != null) _spawnerManager.OnSpawnRejected += ShowSpawnWarning;
        _gameManager.OnRunFailed += ShowSpawnWarning;
        if (_gameManager.CurrentState == GameManager.GameState.Faulted) ShowSpawnWarning(_gameManager.FailureReason);
        _bossClearPresentation?.Configure(_timerController, _waveManager, _bossManager, _uiManager, _gameManager.Config);
        _waveManager.ConfigureBossClearPresentation(_bossClearPresentation);
        _unitInfoPanel?.ConfigureEffectInfo(_effectInfo);
        _totemInfoPanel?.ConfigureEffectInfo(_effectInfo);
        if (_totemActionPopup != null) _totemActionPopup.SuppressDismiss = () => _totemInfoPanel != null && (_totemInfoPanel.IsEffectInfoOpen || _totemInfoPanel.ContainsScreenPoint(Input.mousePosition));
        _chiefSkillButtonView?.Construct(_chieftainSelection, _chiefEffects);
        WireUnitActionPopup();
        WireTotemActionPopup();
        WireBossEncounter();
        WireWaveUI();
        WireLevelUpUI();
        WireTotemRewardUI();
    }

    
    // ── UI Decoupling ──────────────────────────────────────────

    [Header("Level Up & Totem UI")]
    [SerializeField] private LevelUpUI _levelUpUI;
    [Tooltip("보스 처치와 레벨업의 토템 보상 선택 화면.")]
    [SerializeField] private TotemRewardUI _totemRewardUI;
    [Inject] private LevelUpManager _levelUpManager;

    private void WireLevelUpUI()
    {
        if (_levelUpUI == null) return;
        _levelUpUI.Opening += DismissInformationForSelection;
        if (_gameManager == null) return;
        _gameManager.OnLevelUpStateEntered += _levelUpUI.Show;
        if (_waveManager != null) _waveManager.OnRunStopped += _levelUpUI.CancelPendingSelection;
    }

    private void WireTotemRewardUI()
    {
        if (_totemRewardUI == null) return;
        _totemRewardUI.Opening += DismissInformationForSelection;
        if (_waveManager != null) _waveManager.OnTotemSelectionRequested += _totemRewardUI.Show;
        if (_levelUpManager != null) _levelUpManager.OnTotemSelectionRequested += _totemRewardUI.Show;
    }

    private void DismissInformationForSelection()
    {
        _inputManager?.CancelCurrentInteraction();
        _mergeManager?.ClearSelection();
        _totemActionPopup?.Hide();
        _gridManager?.ClearTotemRangePreview();
        // OnDisable also clears each panel's tracking and nested explanation popup.
        if (_unitInfoPanel != null) _unitInfoPanel.gameObject.SetActive(false);
        if (_totemInfoPanel != null) _totemInfoPanel.gameObject.SetActive(false);
    }

    // ── Wave UI ────────────────────────────────────────────────

    private void WireWaveUI()
    {
        if (_waveTextUI == null) return;
        if (_waveManager == null) return;

        _waveManager.OnWaveChanged += OnWaveChanged;
        OnWaveChanged(_waveManager.CurrentWave + 1);
    }

    private void OnWaveChanged(int waveNum)
    {
        _waveTextUI.UpdateWaveText(waveNum);
    }

    // ── Boss Encounter ─────────────────────────────────────────

    private void WireBossEncounter()
    {
        if (_bossEncounterUI == null) return;
        if (_bossManager == null) return;

        _bossManager.OnBossEntryed += OnBossSpawned;
    }

    private void OnBossSpawned(BossEntry prevEntry, BossEntry nextEntry)
    {
        int waveNum = _waveManager != null ? _waveManager.CurrentWave + 1 : 1;

        _bossEncounterUI.PlayBossTransitionSequence(prevEntry?.Icon, nextEntry?.Icon, waveNum).Forget();
    }

    // ── Unit Action ────────────────────────────────────────────

    private void WireUnitActionPopup()
    {
        if (_unitInfoPanel == null) { Debug.LogError("[InGameInstaller] _unitInfoPanel 미연결"); return; }
        // 판매 버튼은 선택 사항 — 드래그 판매만 쓰는 씬(IngameTest)은 판매 버튼이 없다.
        if (_mergeManager == null) { Debug.LogError("[InGameInstaller] _mergeManager null — MergeManager 씬에 없음"); return; }

        _mergeManager.OnUnitSelected += _unitInfoPanel.SetData;
        _mergeManager.OnSelectionCleared += _unitInfoPanel.Close;
        _mergeManager.OnSelectionCleared += _totemInfoPanel.Close;

        if (_unitInfoPanel.SellButton != null) _unitInfoPanel.SellButton.OnSellRequested += OnSellUnitRequested;
        _unitInfoPanel.OnDismissRequested += _mergeManager.ClearSelection;
    }

    private void OnSellUnitRequested(UnitBase unit)
    {
        _spawnerManager.SellUnit(unit);
        _mergeManager.ClearSelection();
    }

    // ── Totem Action ───────────────────────────────────────────

    private void WireTotemActionPopup()
    {
        // SellTotemButtonUI에 팝업 참조 주입 (이벤트 발행 경로 확보)
        if (_sellTotemButton != null) _sellTotemButton.SetPopup(_totemActionPopup);

        // DragHandler static 이벤트 → 팝업 Show
        DragHandler.OnTotemClickedGlobal += HandleTotemClicked;

        // 판매 이벤트 → TotemSpawner
        _totemActionPopup.OnSellTotemRequested += OnSellTotemRequested;

        // 외부 클릭 → 팝업 닫기
        // Press/release owns range visibility. Dismissing the previous popup in
        // LateUpdate must not clear the preview started by this frame's new press.
        _totemActionPopup.OnDismissRequested += _totemActionPopup.Hide;
        _totemActionPopup.OnDismissRequested += _totemInfoPanel.Close;
        _totemActionPopup.OnDismissRequested += _unitInfoPanel.Close;
    }

    private void HandleTotemClicked(TotemBase totem)
    {
        if (totem == null) return;
        _totemActionPopup?.Show(totem);
        _totemInfoPanel?.SetData(totem, _gridManager);
    }

    private void OnSellTotemRequested(TotemBase totem)
    {
        _gridManager?.ClearTotemRangePreview();
        _totemManager.SellTotem(totem);
    }

    // ── 정리 ───────────────────────────────────────────────────

    private void ShowSpawnWarning(string message) => _centerToast?.Show(message, CenterToastKind.Warning);

    private void OnDestroy()
    {
        if (_levelUpUI != null) _levelUpUI.Opening -= DismissInformationForSelection;
        if (_totemRewardUI != null)
        {
            _totemRewardUI.Opening -= DismissInformationForSelection;
            if (_waveManager != null) _waveManager.OnTotemSelectionRequested -= _totemRewardUI.Show;
            if (_levelUpManager != null) _levelUpManager.OnTotemSelectionRequested -= _totemRewardUI.Show;
        }
        if (_spawnerManager != null) _spawnerManager.OnSpawnRejected -= ShowSpawnWarning;
        if (_gameManager != null) _gameManager.OnRunFailed -= ShowSpawnWarning;
        DragHandler.OnTotemClickedGlobal -= HandleTotemClicked;
        if (_waveManager != null)
        {
            _waveManager.OnWaveChanged -= OnWaveChanged;
            if (!ReferenceEquals(_levelUpUI, null)) _waveManager.OnRunStopped -= _levelUpUI.CancelPendingSelection;
        }

        if (_bossManager != null)
        {
            _bossManager.OnBossEntryed -= OnBossSpawned;
        }

        var merge = _mergeManager;
        if (merge != null)
        {
            merge.OnUnitSelected -= _unitInfoPanel.SetData;
            merge.OnSelectionCleared -= _unitInfoPanel.Close;
            _unitInfoPanel.OnDismissRequested -= merge.ClearSelection;
        }

        if (_unitInfoPanel.SellButton != null) _unitInfoPanel.SellButton.OnSellRequested -= OnSellUnitRequested;
        DragHandler.OnTotemClickedGlobal -= HandleTotemClicked;
        _totemActionPopup.OnSellTotemRequested -= OnSellTotemRequested;
        _totemActionPopup.OnDismissRequested -= _totemActionPopup.Hide;
    }
}

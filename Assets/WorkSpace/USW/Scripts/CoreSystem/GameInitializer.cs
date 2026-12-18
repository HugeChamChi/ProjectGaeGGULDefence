using VContainer;
using VContainer.Unity;
using UnityEngine;
using Cysharp.Threading.Tasks;

public class GameInitializer : IInitializable, IAsyncStartable
{
    /// <summary>True after scene initialization, preload and the entry fade have finished.</summary>
    public bool IsReady { get; private set; }
    private readonly UniTaskCompletionSource _preparation = new();
    /// <summary>Completes when combat data is ready, or faults when preparation fails.</summary>
    public UniTask Preparation => _preparation.Task;
    [Inject] private SceneChangeManager _sceneChangeManager;
    [Inject] private GlobalUIManager _globalUIManager;
    [Inject] private AudioManager _audioManager;
    [Inject] private ProjectilePool _projectilePool;
    [Inject] private CurrencyManager _currencyManager;
    [Inject] private ExpManager _expManager;
    [Inject] private GridManager _gridManager;
    [Inject] private TotemBuffManager _totemBuffManager;
    [Inject] private BuffManager _buffManager;
    [Inject] private MergeManager _mergeManager;
    [Inject] private LevelUpManager _levelUpManager;
    [Inject] private UpgradeManager _upgradeManager;
    [Inject] private GameManager _gameManager;
    [Inject] private WaveManager _waveManager;
    [Inject] private TimerController _timerController;
    [Inject] private UnitFactory _unitFactory;
    [Inject] private UnitSpawner _unitSpawner;
    [Inject] private TotemSpawner _totemSpawner;
    [Inject] private BossManager _bossManager;
    [Inject] private ChieftainSelection _chieftainSelection;
    [Inject] private UIManager _uIManager;
    [Inject] private DamageFloaterManager _damageFloaterManager;
    [Inject] private CurrencyFloaterManager _currencyFloaterManager;
    [Inject] private ResearchRunBonuses _research;
    [Inject] private EndlessBalanceService _endlessBalance;
#if UNITY_EDITOR
    [Inject] private TotemInventory _totemInventory;
    private bool _isTotemTest;
#endif

    public void Initialize()
    {
        Debug.Log("[GameInitializer] 시작");
#if UNITY_EDITOR
        // Direct Play is an explicit development preview. Lobby transitions retain production preflight.
        string sceneName = _gameManager.gameObject.scene.name;
        _isTotemTest = sceneName == IngameEditorPreview.TotemTestScene && !_sceneChangeManager.IsTransitioning;
        if (_isTotemTest || (sceneName == "IngameScene" && !_sceneChangeManager.IsTransitioning))
        {
            _gameManager.gameObject.AddComponent<IngameEditorPreview>().Configure(_waveManager);
            _gameManager.EnableEditorPreview();
            _research.PrepareEditorPreview();
        }
#endif
        if (_currencyManager != null) _currencyManager.Init();
        if (_expManager != null) _expManager.Init();
        if (_gridManager != null) _gridManager.Init();
        if (_totemBuffManager != null) _totemBuffManager.Init();
        if (_buffManager != null) _buffManager.Init();
        if (_mergeManager != null) _mergeManager.Init();
        if (_levelUpManager != null) _levelUpManager.Init();
        if (_upgradeManager != null) _upgradeManager.Init();
        if (_gameManager != null) _gameManager.Init();
        if (_waveManager != null) _waveManager.Init();
        if (_timerController != null) _timerController.Init();
        if (_totemSpawner != null) _totemSpawner.Init();
        if (_bossManager != null) _bossManager.Init();
        if (_currencyFloaterManager != null) _currencyFloaterManager.Init();
        if (_unitFactory != null) _unitFactory.Init();
        if (_unitSpawner != null) _unitSpawner.Init();
        if (_chieftainSelection != null) _chieftainSelection.Init();
        Debug.Log("=========================================\n[GameInitializer] 모든 VContainer 매니저(Init) 초기화 완벽 성공! 🎉\n=========================================");
    }

    public async Awaitable StartAsync(System.Threading.CancellationToken cancellation)
    {
        try
        {
            await PrepareAsync(cancellation);
            _preparation.TrySetResult();
        }
        catch (System.Exception error)
        {
            _preparation.TrySetException(error);
            // The VContainer Awaitable entry point is fire-and-forget; keep failures visible in device logs.
            if (error is not System.OperationCanceledException)
            {
                Debug.LogError($"[GameInitializer] Battle preparation failed: {error}");
                _gameManager.FailPreparation(L10n.Get("battle_prepare_failed"));
            }
            throw;
        }

        // A scene transition owns the reveal. Direct Editor entry reveals itself.
        if (_sceneChangeManager.IsTransitioning)
            await UniTask.WaitUntil(() => !_sceneChangeManager.IsTransitioning, cancellationToken: cancellation);
        else if (_globalUIManager != null)
            await _globalUIManager.FadeOutAsync();
        cancellation.ThrowIfCancellationRequested();
        IsReady = true;
#if UNITY_EDITOR
        if (_isTotemTest)
        {
            _gameManager.StartGame(false);
            return;
        }
#endif
        if (_gameManager.gameObject.scene.name == "IngameScene" || _gameManager.gameObject.scene.name == "HardIngameScene")
            _gameManager.StartGame(true);
    }

    private async UniTask PrepareAsync(System.Threading.CancellationToken cancellation)
    {
        // Start the data requests first: palette clips load synchronously on the main thread, then both are joined.
        var data = PrepareDataAsync(cancellation);
        // Prepare only the app-owned approved palette; scene cancellation owns this wait.
        var audio = _audioManager != null ? _audioManager.PreloadPaletteAsync(cancellation) : UniTask.CompletedTask;
        await UniTask.WhenAll(data, audio);
#if UNITY_EDITOR
        if (_isTotemTest)
            await IngameEditorPreview.SeedTotemTestInventoryAsync(_totemInventory, cancellation);
#endif
        _globalUIManager.ReportLoadingProgress(0.95f, L10n.Get("loading_preparing_sortie"));

        // Finish scene Start callbacks before starting combat and publishing initial HUD events.
        await UniTask.Yield(PlayerLoopTiming.LastPostLateUpdate, cancellation);

    }

    private async UniTask PrepareDataAsync(System.Threading.CancellationToken cancellation)
    {
        // Direct in-game/tutorial entry can skip the title's Table initialization.
        await Table.Projectile.InitializeAsync().AttachExternalCancellation(cancellation);
        _globalUIManager.ReportLoadingProgress(0.65f, L10n.Get("loading_battle_data"));
        await _research.LoadAsync(cancellation);
        _globalUIManager.ReportLoadingProgress(0.75f, L10n.Get("loading_battle_config"));
        if (_waveManager.EndlessMode != null && _waveManager.EndlessMode.RequiresRemoteBalance)
            await _endlessBalance.PrepareSceneAsync(cancellation);
        _globalUIManager.ReportLoadingProgress(0.85f, L10n.Get("loading_sound"));
    }
}

using UnityEngine;
using VContainer;
using Cysharp.Threading.Tasks;

// ════════════════════════════════════════════════════════
// UnitSpawner — InGameSingleton 교체 + Manager 접근 통일
// ════════════════════════════════════════════════════════
public class UnitSpawner : MonoBehaviour
{
    [Inject] private IObjectResolver _resolver;
    [Inject] private AudioManager _audioManager;

    private GameManager _gameManager;
    private ISelectionEconomyReader _selectionEconomy;
    private CurrencyManager _currencyManager;
    private GridManager _gridManager;
    private UnitFactory _unitFactory;
    private BossManager _bossManager;
    private TotemBuffManager _totemBuffManager;

    [Header("Spawn Effects")]
    [SerializeField] private SpawnLine spawnLinePrefab;
    [SerializeField] private GameObject spawnEffectPrefab;
    [SerializeField] private Transform defaultSpawnOrigin;
    [SerializeField] private Transform effectParent;

    [Header("Unit Settings")]
    [SerializeField] private Vector3 spawnScale = new Vector3(0.5f, 0.5f, 0.5f);

    public float CurrentCost { get; private set; }
    /// <summary>GameConfig를 찾지 못한 독립 검사에서 쓰는 첫 소환 비용(식량). GameConfig 기본값과 같다.</summary>
    private const float FallbackInitialCost = 20f;
    /// <summary>GameConfig를 찾지 못한 독립 검사에서 쓰는 소환 비용 증가분(식량). GameConfig 기본값과 같다.</summary>
    private const float FallbackCostIncrease = 20f;
    private float _initialCost = FallbackInitialCost;
    private float _costIncrease = FallbackCostIncrease;
    [SerializeField] private GaeGGUL.Tutorial.IngameTutorialSettings _tutorialSettings;
    /// <summary>Successful paid summons, excluding bonus and merge spawns.</summary>
    public int SuccessfulSpawnCount { get; private set; }
    /// <summary>Most recent successfully purchased unit.</summary>
    public UnitBase LastSpawnedUnit { get; private set; }

    /// <summary>이번 씬에서 당첨되었지만 아직 배치하지 못한 노말 유닛 보상 수.</summary>
    public int PendingSupportCount { get; private set; }
    private bool _processingSupport;

    /// <summary>성공한 합성마다 한 번 추첨한다. 당첨 보상은 만석이어도 소실되지 않는다.</summary>
    public void RequestMergeSupport()
    {
        float chance = _selectionEconomy?.MergeSupportChance ?? 0f;
        if (chance > 0f && Random.value < Mathf.Clamp01(chance)) PendingSupportCount++;
    }

    // 합성/판매/드래그의 셀 변경이 끝난 프레임에 처리하여 합성 결과 자리를 선점하지 않는다.
    private void LateUpdate() => ProcessPendingSupport();

    /// <summary>전투 중 빈칸에 대기 보상을 배치한다. 효과 연출 전에 셀을 점유한다.</summary>
    public void ProcessPendingSupport()
    {
        if (_processingSupport || PendingSupportCount <= 0 || _gridManager == null
            || (_gameManager != null && _gameManager.CurrentState != GameManager.GameState.Playing)) return;
        _processingSupport = true;
        try
        {
            while (PendingSupportCount > 0)
            {
                var cells = _gridManager.GetEmptyCells();
                if (cells.Count == 0) break;
                var cell = cells[Random.Range(0, cells.Count)];
                if (!TryPlaceSupportUnit(cell)) break;
                PendingSupportCount--;
            }
        }
        finally { _processingSupport = false; }
    }

    /// <summary>현재 파티의 노말 랜덤 유닛을 기존 생성/배치 경로로 지급한다.</summary>
    protected virtual bool TryPlaceSupportUnit(GridCell cell)
    {
        if (_unitFactory == null || !cell.IsAvailable) return false;
        var unit = _unitFactory.CreateRandomNormalUnit();
        if (unit == null) return false;
        PlaceUnitWithEffect(unit, cell);
        return true;
    }

    // UIManager가 구독해서 비용 텍스트 갱신
    public event System.Action<float> OnCostChanged;

    /// <summary>사용자 출격 요청이 거절되면 화면에 표시할 사유를 전달한다.</summary>
    public event System.Action<string> OnSpawnRejected;

    /// <summary>유닛 판매(삭제) 시 전역 알림 — TotemSellStack에서 구독</summary>
    public static event System.Action OnAnyUnitSold;

    public void Init()
    {
        _gameManager = _resolver.Resolve<GameManager>();
        _selectionEconomy = _resolver.Resolve<ISelectionEconomyReader>();
        _currencyManager = _resolver.Resolve<CurrencyManager>();
        _gridManager = _resolver.Resolve<GridManager>();
        _unitFactory = _resolver.Resolve<UnitFactory>();
        _bossManager = _resolver.Resolve<BossManager>();
        _totemBuffManager = _resolver.Resolve<TotemBuffManager>();

        // 본게임 소환 비용은 GameConfig가 원본이다. 튜토리얼은 대본용 설정이 우선한다.
        var config = _resolver.TryResolve<GameManager>(out var gameManager) ? gameManager.Config : null;
        if (config != null) { _initialCost = Mathf.Max(0f, GGD.BackendCharts.RunBalance.Number(GGD.BackendCharts.RunBalance.SummonInitialCost, config.summonInitialCost)); _costIncrease = Mathf.Max(0f, GGD.BackendCharts.RunBalance.Number(GGD.BackendCharts.RunBalance.SummonCostIncrease, config.summonCostIncrease)); }
        CurrentCost = _tutorialSettings != null ? _tutorialSettings.InitialCost : _initialCost;
    }

    /// <summary>Optional scene-owned permission checked before spending currency or creating a unit.</summary>
    public System.Func<bool> CanPlayerSummon { get; set; }

    public void OnSpawnButtonPressed()
    {
        if (_gameManager?.IsTimeVaultActive == true) return;
        if (CanPlayerSummon != null && !CanPlayerSummon()) return;
        if (_gameManager.CurrentState != GameManager.GameState.Playing)
        {
            string reason = _gameManager.CurrentState switch
            {
                GameManager.GameState.Faulted => _gameManager.FailureReason ?? L10n.Get("battle_cannot_start"),
                GameManager.GameState.LevelUp => L10n.Get("spawn_finish_choice"),
                GameManager.GameState.Win or GameManager.GameState.Lose => L10n.Get("battle_over"),
                _ => gameObject.scene.name == SceneNames.Ingame ? L10n.Get("battle_preparing") : L10n.Get("spawn_after_start")
            };
            Debug.Log(reason);
            OnSpawnRejected?.Invoke(reason);
            return;
        }

        // 소환 할인 (할인 티켓 레벨업 효과 등)
        float discountRate  = _selectionEconomy?.SummonDiscountRate ?? 0f;
        float fixedDiscount = _selectionEconomy?.SummonFixedDiscountAmount ?? 0f;
        float effectiveCost = (CurrentCost - fixedDiscount) * Mathf.Max(0f, 1f - discountRate);
        effectiveCost = Mathf.Max(0f, effectiveCost);

        if (!_currencyManager.Spend(effectiveCost))
        {
            Debug.Log("식량이 부족합니다.");
            OnSpawnRejected?.Invoke(L10n.Get("spawn_no_food"));
            return;
        }

        var empty = _gridManager.GetEmptyCells();
        if (empty.Count == 0)
        {
            Debug.Log("빈 셀이 없습니다.");
            _currencyManager.AddCurrency(effectiveCost);
            OnSpawnRejected?.Invoke(L10n.Get("spawn_no_cell"));
            return;
        }

        // 소환 확률 시트 기반 랜덤 — 미로드 시 Normal 랜덤 폴백
        UnitBase unit;
        bool fixedSummon = _tutorialSettings != null && SuccessfulSpawnCount < _tutorialSettings.SpawnUnits.Length;
        var cell = fixedSummon ? _gridManager.GetCell(_tutorialSettings.SpawnCells[SuccessfulSpawnCount])
            : empty[Random.Range(0, empty.Count)];
        if (cell == null || !cell.IsAvailable)
        {
            _currencyManager.AddCurrency(effectiveCost);
            OnSpawnRejected?.Invoke(L10n.Get("spawn_no_cell"));
            return;
        }
        if (fixedSummon)
            unit = _unitFactory.CreateUnitFromData(_tutorialSettings.SpawnUnits[SuccessfulSpawnCount]);
        else if (_tutorialSettings == null && _unitFactory.UsesUniformSummonPool)
            unit = _unitFactory.CreateRandomNormalUnit();
        else
        {
            unit = _unitFactory.CreateRandomNormalUnit();
        }
        if (unit == null)
        {
            Debug.LogError("UnitSpawner: 유닛 생성 실패");
            _currencyManager.AddCurrency(effectiveCost);
            return;
        }

        // 환급 처리(소환 실패 시)는 effectiveCost 기준
        PlaceUnitWithEffect(unit, cell);
        LastSpawnedUnit = unit;
        SuccessfulSpawnCount++;

        float increment = _tutorialSettings != null ? _tutorialSettings.CostIncrease : _costIncrease;
        CurrentCost += increment;
        OnCostChanged?.Invoke(CurrentCost);
    }

    /// <summary>
    /// 지정된 셀에 유닛을 배치하며 스폰 이펙트(SpawnLine, ParticleImage)를 재생합니다.
    /// 외부 요인(레벨업 보상 등)에 의한 스폰 시에도 동일하게 사용합니다.
    /// </summary>
    /// <param name="startDelaySeconds">이펙트 시작 전 대기(게임 시간). 합성 먼지구름 연출 동안 사용</param>
    /// <param name="lineCurveHeight">SpawnLine 포물선 높이 덮어쓰기. null이면 프리팹 값</param>
    public void PlaceUnitWithEffect(UnitBase unit, GridCell cell, Vector3? originWorldPos = null,
        float startDelaySeconds = 0f, float? lineCurveHeight = null)
    {
        // 1. 점유 상태 설정 (다른 스폰과 겹치지 않도록 미리 점유)
        cell.TryPlaceUnit(unit);
        unit.transform.SetParent(cell.transform, false);
        
        _unitFactory.InitUnitTransform(unit);
        // Spine replaces the breathing tween that used to restore the prefab's
        // root scale after the spawn effect. Keep that authored scale explicitly.
        unit.transform.localScale = (unit.TryGetComponent<SpineActorVisual>(out _)
            || unit.TryGetComponent<BetangSpineVisual>(out _))
            && unit.unitData != null && unit.unitData.prefab != null
            ? unit.unitData.prefab.transform.localScale
            : spawnScale;
        
        var drag = unit.GetComponent<DragHandler>();
        if (drag != null) drag.SetOriginCell(cell);

        // 2. 비동기 이펙트 재생 (끝나면 OnPlaced 호출 및 활성화)
        SpawnProcessAsync(unit, cell, originWorldPos, startDelaySeconds, lineCurveHeight).Forget();
    }

    private async UniTaskVoid SpawnProcessAsync(UnitBase unit, GridCell cell, Vector3? originWorldPos,
        float startDelaySeconds, float? lineCurveHeight)
    {
        if (unit == null || cell == null) return;
        var token = this.GetCancellationTokenOnDestroy();
        bool unscaled = _tutorialSettings != null;
        double Clock() => unscaled ? Time.unscaledTimeAsDouble : Time.timeAsDouble;
        double arrival = Clock() + System.Math.Max(0f, startDelaySeconds);
        
        // 이펙트 재생 동안 유닛을 숨김
        unit.gameObject.SetActive(false);

        if (startDelaySeconds > 0f)
        {
            bool canceled = await UniTask.WaitUntil(() => Clock() >= arrival,
                cancellationToken: token).SuppressCancellationThrow();
            if (canceled || !CanCompleteSpawn(unit, cell)) return;
        }
        
        Transform lineParent = effectParent != null ? effectParent : transform;
        _audioManager?.PlayCue(GameAudioCue.UnitSummon);

        // 1. Line Effect (World Space)
        if (spawnLinePrefab != null)
        {
            var lineObj = RM.Instantiate(spawnLinePrefab.gameObject, lineParent, true);
            var line = lineObj.GetComponent<SpawnLine>();
            if (line != null)
            {
                var tr = line.transform;
                tr.position = Vector3.zero;
                tr.localScale = Vector3.one;
                tr.localRotation = Quaternion.identity;

                Vector3 startPos;
                if (originWorldPos.HasValue)
                {
                    startPos = originWorldPos.Value;
                }
                else if (defaultSpawnOrigin != null)
                {
                    // 만약 할당된 위치가 UI(RectTransform)라면 화면 좌표를 2D 월드 좌표로 변환합니다.
                    var rect = defaultSpawnOrigin.GetComponent<RectTransform>();
                    if (rect != null && Camera.main != null)
                    {
                        Vector3 screenPos = rect.position;
                        // 2D 카메라와의 거리(z)를 맞춰주어 정확한 월드 좌표를 얻습니다.
                        screenPos.z = Mathf.Abs(Camera.main.transform.position.z);
                        startPos = Camera.main.ScreenToWorldPoint(screenPos);
                        startPos.z = 0f; // 2D 평면에 맞게 Z축 보정
                    }
                    else
                    {
                        startPos = defaultSpawnOrigin.position;
                    }
                }
                else
                {
                    startPos = lineParent.position;
                }

                Vector3 endPos = cell.transform.position;

                if (lineCurveHeight.HasValue) line.curveHeight = lineCurveHeight.Value;
                line.UseUnscaledTime = _tutorialSettings != null;
                line.Fire(startPos, endPos, (float)System.Math.Max(0, Clock() - arrival));
                arrival += System.Math.Max(0f, line.duration);
                bool canceled = await UniTask.WaitUntil(() => Clock() >= arrival,
                    cancellationToken: token).SuppressCancellationThrow();
                if (canceled || !CanCompleteSpawn(unit, cell)) return;
            }
        }

        if (!CanCompleteSpawn(unit, cell)) return;

        // 2. Particle Effect (World Space)
        if (spawnEffectPrefab != null)
        {
            Transform pParent = effectParent != null ? effectParent : cell.transform;
            var particleObj = RM.Instantiate(spawnEffectPrefab, cell.transform.position, spawnEffectPrefab.transform.rotation, pParent, true);
            var particle = particleObj.GetComponent<ParticleSystem>();
            if (particle != null)
            {
                var main = particle.main;
                main.useUnscaledTime = _tutorialSettings != null;
                particle.Play();
            }
            RM.Destroy(particleObj, 2f);
        }

        if (unit != null && unit.gameObject != null)
        {
            unit.gameObject.SetActive(true);
            var dragHandler = unit.GetComponent<DragHandler>();
            if (dragHandler != null) dragHandler.UpdateDepthSorting();
            
            unit.OnPlaced(_currencyManager, _bossManager?.CurrentBoss, cell);

            var lu = _selectionEconomy;
            if (lu != null && lu.HasSummonDealsDamage && unit.unitData != null)
            {
                int dmg = DamageCalculator.ApplyRounding(unit.GetAttackDamage() * lu.SummonDamagePct);
                _bossManager?.CurrentBoss?.TakeDamage(dmg, source: unit.unitData);
            }
        }
    }

    private bool CanCompleteSpawn(UnitBase unit, GridCell cell) =>
        this != null && unit != null && cell != null && cell.OccupyingUnit == unit
        && _gameManager?.IsFinished != true;

    /// <summary>특정 유닛을 판매합니다. SellButtonUI에서 호출</summary>
    public void SellUnit(UnitBase unit)
    {
        if (_gameManager?.IsTimeVaultActive == true) return;
        if (unit == null) return;

        var cell = FindCellByUnit(unit);
        if (cell == null) return;

        unit.RestoreOriginalTier();

        // 판매 시 보스 피해 (자폭병 레벨업 효과) - 유닛 제거 전에 데미지를 미리 계산해야 토템/위치 효과가 적용됨
        var lu = _selectionEconomy;
        int sellDmg = 0;
        if (lu != null && lu.HasSellDealsDamage && unit.unitData != null)
        {
            sellDmg = DamageCalculator.ApplyRounding(unit.GetAttackDamage() * lu.SellDamagePct);
        }

        cell.RemoveUnit();
        unit.OnRemoved();
        Destroy(unit.gameObject);

        // 판매 보너스 식량 (서비스 레벨업 효과)
        float bonusFood = _selectionEconomy?.SellBonusFoodAmount ?? 0f;
        if (bonusFood > 0f)
            _currencyManager.AddCurrency(bonusFood);

        if (sellDmg > 0)
        {
            _bossManager?.CurrentBoss?.TakeDamage(sellDmg, source: unit.unitData);
        }

        // 판매 시 확률로 노말 기물 획득 (비상 탈출 레벨업 효과)
        if (lu != null && lu.HasSellGivesRandomUnit)
        {
            if (Random.value < lu.SellGivesUnitChance)
            {
                // 다음 프레임이나 약간 지연 후 스폰하여 그리드 충돌 회피
                SpawnNormalUnitAfterSellAsync().Forget();
            }
        }

        OnAnyUnitSold?.Invoke();
    }

    /// <summary>
    /// Boss penalty: lowers permanent in-run level by one, or removes a level-one unit.
    /// Non-level units retain their tier-based penalty. Totem bonuses never protect the base level.
    /// No sale reward, sale damage or sale event. Returns the replacement, or null when the unit was removed.
    /// </summary>
    public UnitBase DemoteUnit(UnitBase unit)
    {
        if (unit == null) return null;
        var cell = FindCellByUnit(unit);
        if (cell == null) return null;
        unit.RestoreOriginalTier();
        var data = unit.unitData;
        bool levelUnit = unit.UsesTotemLevels;
        int lowerLevel = unit.BaseLevel - 1;
        Tier tier = unit.currentTier;
        cell.RemoveUnit();
        unit.OnRemoved();
        Destroy(unit.gameObject);
        if (data == null || (levelUnit ? lowerLevel < 1 : tier <= Tier.Normal)) return null;
        var lower = _unitFactory.CreateUnitFromData(data, levelUnit ? Tier.Normal : (Tier)((int)tier - 1));
        if (lower == null) return null;
        if (levelUnit) lower.SetBaseLevel(lowerLevel);
        PlaceUnitWithEffect(lower, cell, cell.transform.position);
        return lower;
    }

    private GridCell FindCellByUnit(UnitBase unit)
    {
        foreach (var cell in _gridManager.AllCells())
        {
            if (cell.OccupyingUnit == unit) return cell;
        }
        return null;
    }

    private async Cysharp.Threading.Tasks.UniTaskVoid SpawnNormalUnitAfterSellAsync()
    {
        if (await Cysharp.Threading.Tasks.UniTask.Yield(this.GetCancellationTokenOnDestroy()).SuppressCancellationThrow()) return;
        if (this == null || _gameManager?.IsFinished == true || _gridManager == null) return;
        var empty = _gridManager.GetEmptyCells();
        if (empty.Count == 0) return;

        var cell = empty[Random.Range(0, empty.Count)];
        UnitBase newUnit = _unitFactory.CreateRandomNormalUnit();
        if (newUnit != null)
        {
            PlaceUnitWithEffect(newUnit, cell);
        }
    }
}

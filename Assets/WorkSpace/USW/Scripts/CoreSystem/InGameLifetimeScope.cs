using UnityEngine;
using VContainer;
using VContainer.Unity;

[DefaultExecutionOrder(-8000)]
public class InGameLifetimeScope : LifetimeScope
{
    public static IObjectResolver GlobalResolver { get; private set; }
    [SerializeField] private bool isDron;

    protected override void Configure(IContainerBuilder builder)
    {
        var sceneComponents = new SceneComponentCollection(gameObject.scene);
        builder.RegisterInstance(sceneComponents);
        CombatSettings combatSettings = null;
        // Scope Awake runs before scene.isLoaded; enumerate roots directly during composition.
        foreach (var sceneRoot in gameObject.scene.GetRootGameObjects())
        foreach (var choices in sceneRoot.GetComponentsInChildren<LevelUpManager>(true))
        {
            if (combatSettings != null) throw new System.InvalidOperationException("Multiple LevelUpManager configuration sources in scene.");
            combatSettings = choices.CombatConfiguration;
        }
        if (combatSettings == null) throw new System.InvalidOperationException("LevelUpManager combat configuration source is required in scene.");
        builder.RegisterInstance(combatSettings);
        builder.Register<ResearchRunBonuses>(Lifetime.Scoped);
        builder.Register<AccountExperienceRun>(Lifetime.Scoped);
        builder.RegisterEntryPoint<GaeGGUL.Tutorial.TutorialSceneBinding>();
        SceneComponentRegistration.RegisterOptional<GaeGGUL.Tutorial.TutorialActor>(builder, gameObject.scene);
        builder.Register<GaeGGUL.Extension.GridCellExtension>(Lifetime.Scoped);
        // 씬에 이미 배치되어 있는 매니저(MonoBehaviour)들을 찾아서 모두 등록합니다.
        builder.Register<TimeScaleService>(Lifetime.Scoped); // 게임 속도 단일 소유자 — Time.timeScale 직접 쓰기 금지
        builder.Register<DefeatPresentation>(Lifetime.Scoped);
        builder.Register<FieldPauseVisuals>(Lifetime.Scoped); // 선택 화면 정지 중 대기 모션·이펙트만 실제 시간으로
        builder.Register<EndlessRandom>(Lifetime.Scoped).As<IEndlessRandom>();
        builder.Register<EndlessRunService>(Lifetime.Scoped).AsSelf().As<IRunStatModifiers>();
        builder.RegisterComponentInHierarchy<GameManager>();
        builder.RegisterComponentInHierarchy<WaveManager>();
        builder.Register<TutorialWaveFlow>(Lifetime.Scoped);
        builder.RegisterComponentInHierarchy<TimerController>();
        SceneComponentRegistration.RegisterOptional<DisigmanGlitchLinkPresentation>(builder, gameObject.scene);
        SceneComponentRegistration.RegisterOptional<TimeVaultFx>(builder, gameObject.scene);

        builder.RegisterComponentInHierarchy<CurrencyManager>();
        builder.RegisterComponentInHierarchy<ExpManager>();
        builder.RegisterComponentInHierarchy<ExpEffectController>();
        builder.RegisterComponentInHierarchy<ExpBarUI>();

        builder.RegisterComponentInHierarchy<GridManager>();
        builder.RegisterComponentInHierarchy<UnitFactory>();
        builder.RegisterComponentInHierarchy<UnitSpawner>();

        builder.RegisterComponentInHierarchy<BossManager>();
        builder.RegisterComponentInHierarchy<BossPatternController>();
        builder.RegisterComponentInHierarchy<TotemSpawner>();
        var totemInteractionSettings = Resources.Load<TotemInteractionSettings>("TotemInteractionSettings");
        if (totemInteractionSettings == null) throw new System.InvalidOperationException("TotemInteractionSettings is required.");
        builder.RegisterInstance(totemInteractionSettings);
        builder.Register<TotemInventory>(Lifetime.Scoped);
        builder.RegisterComponentInHierarchy<TotemRotationUI>();
        builder.RegisterEntryPoint<TotemHoldFeedback>(Lifetime.Scoped).AsSelf(); // 토템 홀드 게이지 + 슬로우
        builder.Register<TotemDragRangePreview>(Lifetime.Scoped); // 토템 이동 중 범위 미리보기
        builder.Register<TotemInventoryPresenter>(Lifetime.Scoped);
        builder.RegisterComponentInHierarchy<TotemInventoryUI>();
        builder.RegisterComponentInHierarchy<TotemBuffManager>();
        var buffVisualSettings = Resources.Load<UnitBuffVisualSettings>("UnitBuffVisualSettings");
        if (buffVisualSettings == null) throw new System.InvalidOperationException("UnitBuffVisualSettings is required.");
        builder.RegisterInstance(buffVisualSettings);
        builder.Register<StatBuffFxPool>(Lifetime.Scoped);
        var statusPopupCatalog = Resources.Load<StatusPopupCatalog>("StatusPopupCatalog");
        if (statusPopupCatalog == null) throw new System.InvalidOperationException("StatusPopupCatalog is required.");
        builder.RegisterInstance(statusPopupCatalog);
        builder.Register<StatusPopupService>(Lifetime.Scoped); // 버프·디버프 문구 팝업 관리자
        builder.RegisterComponentInHierarchy<BuffManager>();

        builder.RegisterComponentInHierarchy<ChieftainSelection>();

        builder.RegisterComponentInHierarchy<MergeManager>();
        var mergeEffectSettings = Resources.Load<MergeEffectSettings>("MergeEffectSettings");
        if (mergeEffectSettings == null) throw new System.InvalidOperationException("MergeEffectSettings is required.");
        builder.RegisterInstance(mergeEffectSettings);
        builder.Register<MergeEffectPlayer>(Lifetime.Scoped); // 합성 연출 (잔상 흡입 + 먼지구름)
        builder.Register<DragSellService>(Lifetime.Scoped); // 드래그 판매 (판매 띠가 있는 씬에서만 동작)
        builder.Register<UnitySelectionRandom>(Lifetime.Scoped).As<ISelectionRandom>();
        builder.Register<LevelUpDrawer>(Lifetime.Scoped);
        builder.Register(_ => new LevelUpRunState(), Lifetime.Scoped);
        builder.Register<SelectionEffectReader>(Lifetime.Scoped).AsSelf().AsImplementedInterfaces();
        builder.Register<SelectionDescriptionFormatter>(Lifetime.Scoped);
        builder.Register<SelectionCommandExecutor>(Lifetime.Scoped);
        builder.RegisterComponentInHierarchy<LevelUpManager>();
        builder.Register<LevelUpPresenter>(Lifetime.Scoped);
        builder.Register<TotemRewardPresenter>(Lifetime.Scoped);

        SceneComponentRegistration.RegisterOptional<HSD.InGameDebug.UI_DebugChoiceInfoPopup>(builder, gameObject.scene);
        SceneComponentRegistration.RegisterOptional<HSD.InGameDebug.UI_DebugTotemPopup>(builder, gameObject.scene);
        builder.RegisterComponentInHierarchy<UIManager>();
        builder.RegisterEntryPoint<BattleHudPresenter>(Lifetime.Scoped);
        builder.RegisterEntryPoint<BattleResultPresenter>(Lifetime.Scoped).AsSelf();
        var damageChartSettings = Resources.Load<DamageChartLabSettings>("DamageChartSettings");
        bool isDamageChartLab = false;
        foreach (var sceneRoot in gameObject.scene.GetRootGameObjects())
        foreach (var lab in sceneRoot.GetComponentsInChildren<DamageChartLab>(true))
        { damageChartSettings = lab.Settings; isDamageChartLab = true; }
        if (damageChartSettings == null) throw new System.InvalidOperationException("DamageChartSettings is required.");
        builder.RegisterInstance(damageChartSettings);
        builder.Register<DamageContributionLedger>(Lifetime.Scoped);
        if (!isDamageChartLab) builder.RegisterEntryPoint<DamageContributionBinding>();
        // Conversion stones: earned by fast boss kills, spent to convert a placed unit (user design 2026-11-14).
        builder.Register<ConversionStoneWallet>(Lifetime.Scoped);
        builder.Register<ConversionService>(Lifetime.Scoped);
        builder.RegisterEntryPoint<ConversionBinding>();
        SceneComponentRegistration.RegisterOptional<IngameDamageChart>(builder, gameObject.scene);
        builder.Register<SelectionInventoryPresenter>(Lifetime.Scoped);
        SceneComponentRegistration.RegisterOptional<SelectionInventoryUI>(builder, gameObject.scene);
        DamageChartLab.RegisterServices(builder, gameObject.scene); // 독립 딜표 비교 씬에서만 등록
        SceneComponentRegistration.RegisterOptional<SealedGridShaderLab>(builder, gameObject.scene); // 독립 봉인 셰이더 실험실에서만 존재
        SceneComponentRegistration.RegisterOptional<CenterToast>(builder, gameObject.scene);
        builder.RegisterComponentInHierarchy<DamageFloaterManager>();
        SceneComponentRegistration.RegisterOptional<BossDamageNumbers>(builder, gameObject.scene);
        SceneComponentRegistration.RegisterOptional<HSD.InGameDebug.UI_IngameDebugPanel>(builder, gameObject.scene);
        SceneComponentRegistration.RegisterOptional<HSD.InGameDebug.UI_OpenDebugButton>(builder, gameObject.scene);
        SceneComponentRegistration.RegisterOptional<HSD.UI.Upgrade.UI_UpgradePanel>(builder, gameObject.scene);
        var upgradeDisplay = Resources.Load<HSD.UI.Upgrade.UpgradeDisplaySettings>("Data/UpgradeDisplaySettings");
        if (upgradeDisplay == null) throw new System.InvalidOperationException("UpgradeDisplaySettings is required.");
        builder.RegisterInstance(upgradeDisplay);
        builder.RegisterEntryPoint<HSD.UI.Upgrade.UpgradePresenter>(Lifetime.Scoped).AsSelf();
        SceneComponentRegistration.RegisterOptional<EnchantButtonOpener>(builder, gameObject.scene);
        SceneComponentRegistration.RegisterOptional<IngameHudMenu>(builder, gameObject.scene);
        builder.RegisterComponentInHierarchy<CurrencyFloaterManager>();

        builder.RegisterComponentInHierarchy<ProjectilePool>();
        // 앱 오디오는 부모 RootLifetimeScope의 등록을 사용한다.
        var upgradeKeyOverrides = Resources.Load<UpgradeKeyOverrides>("UpgradeKeyOverrides");
        if (upgradeKeyOverrides == null) throw new System.InvalidOperationException("UpgradeKeyOverrides is required.");
        builder.RegisterInstance(upgradeKeyOverrides);
        var upgradeSettings = Resources.Load<UpgradeSettings>("UpgradeSettings");
        if (upgradeSettings == null) throw new System.InvalidOperationException("UpgradeSettings is required.");
        builder.RegisterInstance(upgradeSettings);
        builder.RegisterComponentInHierarchy<UpgradeManager>();
        builder.RegisterComponentInHierarchy<InputManager>();
        var worldInteraction = Resources.Load<WorldInteractionSettings>("WorldInteractionSettings");
        if (worldInteraction == null) throw new System.InvalidOperationException("WorldInteractionSettings is required.");
        builder.RegisterInstance(worldInteraction);

        if (isDron)
        {
            builder.RegisterComponentInHierarchy<DroneManager>();
            builder.RegisterEntryPoint<GlitchReactionBinding>();
        }

        builder.RegisterEntryPoint<AlphanActiveSkill>(Lifetime.Scoped).AsSelf();
        builder.RegisterEntryPoint<GameInitializer>().AsSelf();
        builder.RegisterEntryPoint<IngameAudioBinding>();

        builder.RegisterBuildCallback(resolver =>
        {
            GlobalResolver = resolver;
        });
    }
}

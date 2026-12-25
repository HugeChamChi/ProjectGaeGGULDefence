using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GaeGGUL.DeckUpgrade;
using GGD.BackendCharts;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

internal sealed class BalanceCalculatorAssets
{
    private const string Usw = "Assets/WorkSpace/USW/";
    internal const string GameConfigPath = "Assets/WorkSpace/HSD/Resources/Data/GameConfig.asset";
    internal readonly UnitData[] Units;
    internal readonly LevelUpData[] Cards;
    internal readonly TotemData[] Totems;
    internal readonly EndlessModeData[] Modes;
    internal readonly UpgradeSettings Upgrades;
    internal readonly UpgradeKeyOverrides UpgradeKeys;
    internal readonly DebuffSettings Debuffs;
    internal readonly GameConfig Config;
    internal readonly CombatSettings Combat;
    private readonly Dictionary<UnitData, UnitBase> prefabs = new();

    internal BalanceCalculatorAssets()
    {
        RequireBundled();
        UnitTotemLevelBonusChart.Clear();
        Units = Find<UnitData>("Data/DroneUnits").OrderBy(unit => unit.characterId.Get(Tier.Normal)).ToArray();
        foreach (var unit in Units)
        {
            var prefab = Load<GameObject>(Usw + "Prefab/Unit/DronUnit/" + unit.prefabAddress + ".prefab");
            prefabs.Add(unit, prefab.GetComponent<UnitBase>() ??
                throw new InvalidOperationException($"{prefab.name}에 유닛 컴포넌트가 없습니다."));
        }

        Cards = Load<LevelUpPoolData>(Usw + "Data/SelectionData/DroneLevelUpPool.asset").Cards
            .Where(card => card != null && card.IsOffered).OrderBy(card => card.chooseId).ToArray();
        Totems = LevelTotemCatalog.All.OrderBy(totem => totem.totemId).ToArray();
        Modes = new[] { "NORMAL", "HARD" }.Select(key => Load<EndlessModeData>(Usw + "Data/Endless/Modes/" + key + ".asset")).ToArray();
        Upgrades = Load<UpgradeSettings>(Usw + "Resources/UpgradeSettings.asset");
        UpgradeKeys = Load<UpgradeKeyOverrides>(Usw + "Resources/UpgradeKeyOverrides.asset");
        Debuffs = Load<DebuffSettings>(Usw + "Resources/DebuffSettings.asset");
        Config = Load<GameConfig>(GameConfigPath);
        Combat = new CombatSettings(Config);
    }

    internal UnitBase Prefab(UnitData data) => prefabs[data];

    internal static void RequireBundled()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            throw new InvalidOperationException("편집 모드에서 계산할 수 있습니다.");
        if (UnitBalanceRuntime.IsLoaded || UnitBonusChart.IsLoaded || UnitTotemLevelBonusChart.IsLoaded ||
            RunBalance.IsLoaded || SkillBalance.IsLoaded || TotemBalance.IsLoaded || OutgameBalance.IsLoaded ||
            SelectionCards.IsLoaded || DebuffChart.IsLoaded)
            throw new InvalidOperationException("로드된 서버 차트가 있습니다. 에디터 재시작 후 앱 내장 값으로 계산할 수 있습니다.");
    }

    private static T Load<T>(string path) where T : UnityEngine.Object =>
        AssetDatabase.LoadAssetAtPath<T>(path) ?? throw new InvalidOperationException($"에셋을 찾을 수 없습니다. {path}");

    private static IEnumerable<T> Find<T>(string folder) where T : UnityEngine.Object =>
        AssetDatabase.FindAssets("t:" + typeof(T).Name, new[] { Usw + folder })
            .Select(guid => AssetDatabase.LoadAssetAtPath<T>(AssetDatabase.GUIDToAssetPath(guid))).Where(asset => asset != null);
}

internal sealed class BalanceCalculatorPreview : IDisposable
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly Scene scene = EditorSceneManager.NewPreviewScene();

    private T Create<T>() where T : Component => (T)Create(typeof(T));

    private Component Create(Type type)
    {
        var go = EditorUtility.CreateGameObjectWithHideFlags(type.Name, HideFlags.HideAndDontSave);
        try
        {
            go.SetActive(false);
            SceneManager.MoveGameObjectToScene(go, scene);
            return go.AddComponent(type);
        }
        catch
        {
            UnityEngine.Object.DestroyImmediate(go);
            throw;
        }
    }

    private static void SetProperty(Type type, object target, string name, object value) =>
        type.GetProperty(name, Instance).GetSetMethod(true).Invoke(target, new[] { value });

    private static FieldInfo Field(Type type, string name) =>
        type.GetField(name, Instance) ?? throw new MissingFieldException(type.Name, name);

    internal static int BasicBombCount(UnitBase prefab) =>
        (int)Field(typeof(Drone_Betan), "selfDestructCount").GetValue(prefab);

    internal UnitBase CreateUnit(BalanceCalculatorAssets assets, BalanceRow row, LevelUpRunState cards,
        BalanceOmissions omitted)
    {
        var unit = (UnitBase)Create(assets.Prefab(row.Data).GetType());
        var upgrades = Create<UpgradeManager>();
        Field(typeof(UpgradeManager), "_settings").SetValue(upgrades, assets.Upgrades);
        Field(typeof(UpgradeManager), "_keyOverrides").SetValue(upgrades, assets.UpgradeKeys);
        upgrades.Init();
        string key = upgrades.GetJobType(row.Data.characterId.Get(Tier.Normal));
        if (assets.Upgrades.ContainsTarget(key))
        {
            var levels = (Dictionary<string, int>)Field(typeof(UpgradeManager), "_jobLevel").GetValue(upgrades);
            levels.Add(key, row.UpgradeLevel);
            if (row.UpgradeLevel > 0 && key == UpgradeSettings.ZeltanTarget)
                omitted.Add("인게임 강화 · 드론당 식량", false);
        }
        else if (row.UpgradeLevel > 0)
            omitted.Add("인게임 강화 · 이 유닛에 적용되지 않음", false);

        var reader = new SelectionEffectReader(cards);
        var buffs = Create<TotemBuffManager>();
        buffs.ReplaceSelectionEffects(cards.Current);
        unit.unitData = row.Data;
        unit.Init(new UnitDependencies
        {
            CombatSettings = assets.Combat,
            SelectionCombat = reader,
            DroneEffects = reader,
            GlitchEffects = reader,
            TotemBuffManager = buffs,
            UpgradeManager = upgrades
        });
        // Init uses the live account lookup. Override only the isolated unit with the requested account level.
        var progress = new DeckUpgradeProgress();
        progress.units.Add(new DeckUpgradeProgress.Entry { id = row.Data.name, level = row.AccountLevel });
        SetProperty(typeof(UnitBase), unit, nameof(UnitBase.AccountUpgradeMultiplier), progress.Multiplier(row.Data.name));
        unit.SetBaseLevel(row.BaseLevel);

        // Bind the cell without OnPlaced, which enters the live combat loop and fires placement events.
        var cell = Create<GridCell>();
        SetProperty(typeof(GridCell), cell, nameof(GridCell.Model), new GridCellModel());
        cell.Init(new Vector2Int(0, row.GridRow));
        SetProperty(typeof(UnitBase), unit, nameof(UnitBase.currentCell), cell);
        unit.SetTotemLevelBonus(row.Totems.Sum(totem => totem.LevelIncrease));
        return unit;
    }

    internal DroneUnit CreateDrone(UnitBase owner)
    {
        var drone = Create<DroneUnit>();
        Field(typeof(DroneUnit), "_owner").SetValue(drone, owner);
        return drone;
    }

    internal DroneManager CreateBombCalculator(IDroneEffectReader effects)
    {
        var drones = Create<DroneManager>();
        Field(typeof(DroneManager), "_effects").SetValue(drones, effects);
        return drones;
    }

    public void Dispose() => EditorSceneManager.ClosePreviewScene(scene);
}

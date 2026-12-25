using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using VContainer;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

[InitializeOnLoad]
public static class BalanceCalculatorLiveCheck
{
    private const string ScenePath = "Assets/Scenes/InGame_TotemTestScene.unity";
    private const string ReportPath = "Assets/WorkSpace/HSD/Scripts/Editor/BalanceCalculator/LiveCheck.json";
    private const string SessionKey = "GGD.BalanceCalculator.LiveCheck";
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Serializable]
    private sealed class Entry
    {
        public string name;
        public double calculatedDps;
        public double measuredDps;
        public double seconds;
    }

    [Serializable]
    private sealed class Report
    {
        public string measuredUtc;
        public double defense;
        public double defenseScale;
        public Entry[] entries;
    }

    [Serializable]
    private sealed class Job
    {
        public string startScene;
        public long deadlineTicks;
        public Random.State editRandom;
        public bool stopping;
        public string failure;
        public Report report;
    }

    private sealed class Trial
    {
        internal readonly string Name;
        internal readonly int Level, Betan, Disigman, Deltan, Gamman, Seconds;
        internal Trial(string name, int level, int betan = 0, int disigman = 0, int deltan = 0, int gamman = 0, int seconds = 60)
        {
            Name = name; Level = level;
            Betan = betan; Disigman = disigman; Deltan = deltan; Gamman = gamman; Seconds = seconds;
        }

        internal BalanceComposition Build(Func<string, UnitData> data)
        {
            var composition = new BalanceComposition();
            Add("Betan", Betan);
            Add("Disigman", Disigman);
            Add("Deltan", Deltan);
            Add("Gamman", Gamman);
            return composition;

            void Add(string key, int count)
            {
                if (count > 0)
                    composition.Rows.Add(new BalanceRow { Data = data(key), BaseLevel = Level, Count = count });
            }
        }
    }

    private static readonly Trial[] trials =
    {
        new("베탕 Lv1", 1, betan: 1, seconds: 90),
        new("베탕 Lv12", 12, betan: 1, seconds: 120),
        new("디시그망 Lv1", 1, disigman: 1, seconds: 90),
        new("디시그망 Lv12", 12, disigman: 1, seconds: 90),
        new("델탕 Lv1", 1, deltan: 1),
        new("감망 Lv1 · 스택 0", 1, gamman: 1, seconds: 120),
        new("베탕 3 + 디시그망 2 Lv6", 6, betan: 3, disigman: 2, seconds: 90)
    };

    private static Job job;
    private static LiveRun live;
    private static string cachedReportText;
    private static Report cachedReport;
    private static bool[] changed;

    static BalanceCalculatorLiveCheck()
    {
        string saved = SessionState.GetString(SessionKey, "");
        if (saved.Length > 0) job = JsonUtility.FromJson<Job>(saved);
        EditorApplication.playModeStateChanged += OnPlayState;
        EditorApplication.update += Tick;
    }

    [MenuItem("Tools/Balance/Checks/밸런스 계산기 실제 전투 비교")]
    public static void Run()
    {
        bool batch = Application.isBatchMode;
        try
        {
            if (job != null)
            {
                Debug.LogWarning("실제 전투 비교가 이미 실행 중입니다.");
                return;
            }
            BalanceCalculatorAssets.RequireBundled();
            for (int i = 0; i < SceneManager.sceneCount; i++)
                if (SceneManager.GetSceneAt(i).isDirty)
                    throw new InvalidOperationException("저장하지 않은 씬이 있어 비교를 시작할 수 없습니다.");

            var scene = AssetDatabase.LoadAssetAtPath<SceneAsset>(ScenePath);
            if (scene == null) throw new InvalidOperationException("토템 시험 씬이 없습니다.");
            var assets = new BalanceCalculatorAssets();
            var boss = TargetStats(assets);
            var report = new Report
            {
                defense = boss.Defense,
                defenseScale = boss.DefenseScale.Value,
                entries = trials.Select(trial => new Entry
                {
                    name = trial.Name,
                    calculatedDps = BalanceCalculator.Calculate(assets, trial.Build(key => FindUnit(assets.Units, key)), boss).TotalDps
                }).ToArray()
            };
            job = new Job
            {
                startScene = AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene),
                deadlineTicks = DateTime.UtcNow.AddMinutes(5).Ticks,
                editRandom = Random.state,
                report = report
            };
            SaveJob();
            EditorSceneManager.playModeStartScene = scene;
            EditorApplication.EnterPlaymode();
        }
        catch (Exception error)
        {
            Debug.LogException(error);
            if (job != null && !job.stopping && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                job.failure = error.Message;
                Finish();
            }
            else if (batch) EditorApplication.Exit(1);
        }
    }

    private static UnitData FindUnit(IEnumerable<UnitData> units, string key) =>
        units.FirstOrDefault(unit => unit != null && unit.name == "UnitData_" + key)
        ?? throw new InvalidOperationException($"측정 유닛 에셋 없음 · {key}");

    private static RuntimeBossStats TargetStats(BalanceCalculatorAssets assets)
    {
        if (!BalanceCalculator.TryBoss(assets.Modes[0], 1, out var baseline, out string error))
            throw new InvalidOperationException(error);
        return TargetStats(baseline.Source, baseline.Defense, baseline.DefenseScale ?? assets.Debuffs.DefenseScale);
    }

    private static RuntimeBossStats TargetStats(BossData source, double defense, double scale)
    {
        const int hp = 100000000;
        return new RuntimeBossStats(source, hp, defense, 0f, 1, EndlessBossRole.Breather, scale, hp);
    }

    private static void SaveJob() => SessionState.SetString(SessionKey, JsonUtility.ToJson(job));

    private static void OnPlayState(PlayModeStateChange state)
    {
        if (job == null) return;
        if (state == PlayModeStateChange.EnteredPlayMode)
            Tick();
        else if (state == PlayModeStateChange.ExitingPlayMode)
        {
            if (!job.stopping) job.failure = "측정이 완료되기 전에 Play가 종료됐습니다.";
            CleanupPlay();
            SaveJob();
        }
        else if (state == PlayModeStateChange.EnteredEditMode)
            Finish();
    }

    private static void Tick()
    {
        if (job == null) return;
        try
        {
            if (DateTime.UtcNow.Ticks >= job.deadlineTicks)
            {
                if (job.stopping && Application.isBatchMode)
                {
                    Debug.LogError("밸런스 계산기 실제 전투 비교 · 5분 상한을 넘겼습니다.");
                    EditorApplication.Exit(1);
                    return;
                }
                if (!job.stopping) Stop("실제 시간 5분 안에 측정을 완료하지 못했습니다.");
                return;
            }

            if (!EditorApplication.isPlaying || job.stopping) return;
            live ??= new LiveRun();
            if (live.Advance(job.report)) Stop(null);
        }
        catch (Exception error)
        {
            Debug.LogException(error);
            Stop(error.GetBaseException().Message);
        }
    }

    private static void Stop(string error)
    {
        job.failure = error;
        job.stopping = true;
        CleanupPlay();
        SaveJob();
        if (EditorApplication.isPlayingOrWillChangePlaymode) EditorApplication.ExitPlaymode();
        else Finish();
    }

    private static void CleanupPlay()
    {
        try { live?.Dispose(); }
        catch (Exception error)
        {
            Debug.LogException(error);
            job.failure ??= "측정 중 임시 상태 정리 실패";
        }
        finally { live = null; }
    }

    private static void Finish()
    {
        var finished = job;
        job = null;
        SessionState.EraseString(SessionKey);
        int code = 1;
        try
        {
            Random.state = finished.editRandom;
            EditorSceneManager.playModeStartScene = string.IsNullOrEmpty(finished.startScene) ? null
                : AssetDatabase.LoadAssetAtPath<SceneAsset>(finished.startScene);
            if (!string.IsNullOrEmpty(finished.failure)) throw new InvalidOperationException(finished.failure);
            if (finished.report.entries.Any(entry => entry.seconds <= 0))
                throw new InvalidOperationException("완료되지 않은 측정 구성이 있습니다.");
            finished.report.measuredUtc = DateTime.UtcNow.ToString("O");
            File.WriteAllText(ReportPath, JsonUtility.ToJson(finished.report, true));
            AssetDatabase.ImportAsset(ReportPath);
            Debug.Log($"밸런스 계산기 실제 전투 비교 · {finished.report.entries.Length}개 측정 완료 · {ReportPath}");
            code = 0;
        }
        catch (Exception error) { Debug.LogException(error); }
        if (Application.isBatchMode) EditorApplication.Exit(code);
    }

    private sealed class LiveRun : IDisposable
    {
        private const int Seed = 62121;
        private const double WarmupSeconds = 30;
        private readonly List<UnitBase> units = new();
        private readonly Dictionary<string, UnitData> unitData = new();
        private readonly Random.State oldRandom = Random.state;
        private readonly int oldCapture = Time.captureFramerate;
        private int oldTarget;
        private bool clocksChanged;
        private InGameLifetimeScope scope;
        private GameManager game;
        private WaveManager waves;
        private EndlessRunLog log;
        private BossManager bosses;
        private UnitFactory factory;
        private UnitSpawner spawner;
        private GridManager grid;
        private BossBase boss;
        private RuntimeBossStats target;
        private int index;
        private double placedAt, measureAt;
        private decimal damage;
        private bool counting;

        internal bool Advance(Report report)
        {
            if (scope == null)
            {
                scope = Object.FindFirstObjectByType<InGameLifetimeScope>();
                if (scope == null || scope.Container == null)
                {
                    scope = null;
                    return false;
                }
                if (scope.gameObject.scene.path != ScenePath)
                    throw new InvalidOperationException("오프라인 토템 시험 씬에 연결하지 못했습니다.");
                var resolver = scope.Container;
                game = resolver.Resolve<GameManager>();
                waves = resolver.Resolve<WaveManager>();
                log = (EndlessRunLog)typeof(WaveManager).GetField("_log", PrivateInstance).GetValue(waves);
                game.OnGameStart += SilenceRunLog;
            }

            if (game.CurrentState == GameManager.GameState.Idle) return false;
            if (!game.IsEditorPreview || waves.EndlessMode == null || waves.EndlessMode.RequiresRemoteBalance)
                throw new InvalidOperationException("앱 내장 오프라인 경로의 준비 상태를 확인하지 못했습니다.");
            SilenceRunLog();
            if (game.CurrentState != GameManager.GameState.Playing)
                throw new InvalidOperationException($"측정할 수 없는 전투 상태 · {game.CurrentState}");

            if (!clocksChanged) Initialize(report);
            if (boss == null)
            {
                StartTrial(trials[index]);
                return false;
            }

            if (bosses.CurrentBoss != boss || boss.IsDead || boss.CurrentHp <= 1 || !boss.CanReceiveProjectileImpact)
                throw new InvalidOperationException("측정 보스가 사라지거나 공격 불가 상태입니다.");
            if (units.Any(unit => unit == null))
                throw new InvalidOperationException("측정 유닛이 사라졌습니다.");
            if (units.Any(unit => !unit.isActiveAndEnabled || unit.currentCell == null))
                return false;

            double now = Time.timeAsDouble;
            if (double.IsNaN(placedAt)) placedAt = now;
            if (!counting)
            {
                if (now - placedAt < WarmupSeconds) return false;
                measureAt = now;
                counting = true;
                return false;
            }
            if (now - measureAt < trials[index].Seconds) return false;
            if (damage <= 0) throw new InvalidOperationException($"적용 피해 없음 · {trials[index].Name}");

            var entry = report.entries[index];
            entry.seconds = now - measureAt;
            entry.measuredDps = (double)damage / entry.seconds;
            Debug.Log($"{entry.name} · 계산 {entry.calculatedDps:F2} / 실측 {entry.measuredDps:F2} / {entry.seconds:F2}초");
            RemoveTrial();
            index++;
            return index == trials.Length;
        }

        private void SilenceRunLog() =>
            typeof(EndlessRunLog).GetField("_active", PrivateInstance).SetValue(log, false);

        private void Initialize(Report report)
        {
            // The test scene starts without a wave. Spawn through its registered combat services.
            var resolver = scope.Container;
            bosses = resolver.Resolve<BossManager>();
            factory = resolver.Resolve<UnitFactory>();
            spawner = resolver.Resolve<UnitSpawner>();
            grid = resolver.Resolve<GridManager>();
            if (bosses.CurrentBoss != null)
                throw new InvalidOperationException("시작 시 이미 웨이브 보스가 있습니다.");

            if (!BalanceCalculator.TryBoss(waves.EndlessMode, 1, out var baseline, out string error))
                throw new InvalidOperationException(error);
            if (baseline.Defense != report.defense || baseline.DefenseScale != report.defenseScale)
                throw new InvalidOperationException("편집 모드 계산과 실제 전투의 보스 방어 설정이 다릅니다.");
            target = TargetStats(baseline.Source, report.defense, report.defenseScale);
            foreach (string key in new[] { "Betan", "Disigman", "Deltan", "Gamman" })
            {
                const string root = "Assets/WorkSpace/USW/";
                var source = AssetDatabase.LoadAssetAtPath<UnitData>(root + "Data/DroneUnits/UnitData_" + key + ".asset");
                if (source == null) throw new InvalidOperationException($"측정 유닛 없음 · {key}");
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(root + "Prefab/Unit/DronUnit/" + source.prefabAddress + ".prefab");
                if (prefab == null) throw new InvalidOperationException($"측정 프리팹 없음 · {key}");
                var clone = Object.Instantiate(source);
                clone.name = source.name;
                clone.prefab = prefab;
                clone.hideFlags = HideFlags.DontSave;
                unitData.Add(key, clone);
            }

            oldTarget = Application.targetFrameRate;
            clocksChanged = true;
            Application.targetFrameRate = -1;
            Time.captureFramerate = 60;
            resolver.Resolve<TimerController>().StartTimer(10000f);
        }

        private void StartTrial(Trial trial)
        {
            Random.InitState(Seed);
            if (!bosses.TrySpawnSingleBoss(target, null, out string error)) throw new InvalidOperationException(error);
            boss = bosses.CurrentBoss;
            boss.PreventDeath = true;
            boss.OnDamaged += OnDamage;
            IEnumerator<GridCell> cells = grid.AllCells().Where(cell => cell != null && cell.IsAvailable).GetEnumerator();
            using (cells)
            {
                foreach (var row in trial.Build(key => unitData[key]).Rows)
                for (int i = 0; i < row.Count; i++)
                {
                    if (!cells.MoveNext()) throw new InvalidOperationException("측정 유닛의 배치 칸이 부족합니다.");
                    var unit = factory.CreateUnitFromData(row.Data);
                    if (unit == null) throw new InvalidOperationException($"유닛 생성 실패 · {row.Data.unitName}");
                    units.Add(unit);
                    if (unit.AccountUpgradeMultiplier != 1f)
                        throw new InvalidOperationException("측정 계정 강화가 Lv1 기준과 다릅니다.");
                    unit.SetBaseLevel(row.BaseLevel);
                    spawner.PlaceUnitWithEffect(unit, cells.Current);
                }
            }
            placedAt = double.NaN;
        }

        private void OnDamage(decimal amount, Vector3? position)
        {
            if (counting) damage += amount;
        }

        private void RemoveTrial()
        {
            counting = false;
            damage = 0;
            if (boss != null) boss.OnDamaged -= OnDamage;
            boss = null;
            foreach (var unit in units)
            {
                if (unit == null) continue;
                var cell = unit.currentCell ?? (grid != null ? grid.AllCells().FirstOrDefault(slot => slot?.OccupyingUnit == unit) : null);
                if (cell != null && cell.OccupyingUnit == unit) cell.RemoveUnit();
                if (unit.currentCell != null) unit.OnRemoved();
                Object.Destroy(unit.gameObject);
            }
            units.Clear();
        }

        public void Dispose()
        {
            try
            {
                if (game != null) game.OnGameStart -= SilenceRunLog;
                if (log != null) SilenceRunLog();
                RemoveTrial();
            }
            finally
            {
                foreach (var data in unitData.Values)
                    if (data != null) Object.Destroy(data);
                if (clocksChanged)
                {
                    Time.captureFramerate = oldCapture;
                    Application.targetFrameRate = oldTarget;
                }
                Random.state = oldRandom;
            }
        }
    }

    internal static void DrawReport()
    {
        var file = AssetDatabase.LoadAssetAtPath<TextAsset>(ReportPath);
        if (file == null) return;
        if (cachedReportText != file.text)
        {
            cachedReportText = file.text;
            try
            {
                cachedReport = JsonUtility.FromJson<Report>(cachedReportText);
                var assets = new BalanceCalculatorAssets();
                var target = TargetStats(assets);
                changed = cachedReport.entries.Select(entry =>
                {
                    var trial = trials.FirstOrDefault(item => item.Name == entry.name);
                    if (trial == null) return true;
                    double now = BalanceCalculator.Calculate(assets, trial.Build(key => FindUnit(assets.Units, key)), target).TotalDps;
                    return Math.Abs(now - entry.calculatedDps) > .0001d;
                }).ToArray();
            }
            catch (Exception error)
            {
                cachedReport = null;
                Debug.LogWarning($"실제 전투 비교 표를 읽을 수 없습니다. {error.Message}");
            }
        }
        if (cachedReport == null) return;
        EditorGUILayout.Space(8f);
        EditorGUILayout.LabelField("실제 전투 비교   " + cachedReport.measuredUtc, EditorStyles.boldLabel);
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUILayout.LabelField("구성");
            EditorGUILayout.LabelField("계산", GUILayout.Width(75f));
            EditorGUILayout.LabelField("실제", GUILayout.Width(75f));
            EditorGUILayout.LabelField("차이 %", GUILayout.Width(75f));
            GUILayout.Space(120f);
        }
        for (int i = 0; i < cachedReport.entries.Length; i++)
        {
            var entry = cachedReport.entries[i];
            using var line = new EditorGUILayout.HorizontalScope();
            EditorGUILayout.LabelField(entry.name);
            EditorGUILayout.LabelField($"{entry.calculatedDps:N2}", GUILayout.Width(75f));
            EditorGUILayout.LabelField($"{entry.measuredDps:N2}", GUILayout.Width(75f));
            EditorGUILayout.LabelField(BalanceCalculator.Compare(entry.calculatedDps, entry.measuredDps)?.ToString("P2") ?? "—",
                GUILayout.Width(75f));
            EditorGUILayout.LabelField(changed[i] ? "측정 뒤 값 변경" : "", GUILayout.Width(120f));
        }
    }

    internal static void RefreshReport() => cachedReportText = null;
}

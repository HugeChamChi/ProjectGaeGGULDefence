using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GaeGGUL.DeckUpgrade;
using UnityEditor;
using UnityEngine;

public sealed class BalanceCalculatorWindow : EditorWindow
{
    private static readonly string[] Tiers = { "일반", "희귀", "영웅", "전설" };
    private static readonly string[] GridRows = { "1행", "2행", "3행", "4행" };
    private readonly BalanceComposition a = new(), b = new();
    private BalanceCalculatorAssets assets;
    private string[] unitNames;
    private int mode, round = 1;
    private Vector2 scroll;
    private BalanceResult resultA, resultB;
    private RuntimeBossStats? boss;
    private string bossError, error;

    private void OnEnable() => BalanceCalculatorLiveCheck.RefreshReport();
    private void OnProjectChange() => BalanceCalculatorLiveCheck.RefreshReport();

    [MenuItem("Tools/Balance/밸런스 계산기")]
    public static void Open()
    {
        var window = GetWindow<BalanceCalculatorWindow>("밸런스 계산기");
        window.minSize = new Vector2(820f, 450f);
    }

    private void OnGUI()
    {
        EditorGUILayout.LabelField("값 출처 · 앱 내장 값", EditorStyles.boldLabel);
        EditorGUILayout.LabelField("고정 슬롯 · 셔플 슬롯은 역할별 고정 후보", EditorStyles.miniLabel);
        EditorGUILayout.LabelField("장기 평균 · 첫 발 대기, 투사체 비행, 보스 교체 제외", EditorStyles.miniLabel);
        EditorGUILayout.LabelField("미반영 · 보스 패턴·무적, 알팡 집결·족장 레벨 효과, 런 패널티, 연구", EditorStyles.miniLabel);
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            EditorGUILayout.LabelField("편집 모드에서 사용할 수 있습니다.");
            return;
        }
        if (assets == null)
        {
            try
            {
                assets = new BalanceCalculatorAssets();
                unitNames = assets.Units.Select(unit => unit.unitName).ToArray();
            }
            catch (Exception exception)
            {
                EditorGUILayout.LabelField(exception.Message, EditorStyles.wordWrappedLabel);
                return;
            }
        }

        using var scrolling = new EditorGUILayout.ScrollViewScope(scroll);
        scroll = scrolling.scrollPosition;
        EditorGUI.BeginChangeCheck();
        using (new EditorGUILayout.HorizontalScope())
        {
            mode = EditorGUILayout.Popup(mode, new[] { "NORMAL", "HARD" }, GUILayout.Width(120f));
            EditorGUILayout.LabelField("라운드", GUILayout.Width(45f));
            round = Math.Max(1, EditorGUILayout.DelayedIntField(round, GUILayout.Width(80f)));
        }

        using (new EditorGUILayout.HorizontalScope())
        {
            DrawComposition("구성 A", a);
            DrawComposition("구성 B", b);
        }
        if (EditorGUI.EndChangeCheck()) Invalidate();

        if (GUILayout.Button("계산")) Calculate();
        if (!string.IsNullOrEmpty(error))
            EditorGUILayout.LabelField(error, EditorStyles.wordWrappedLabel);
        if (resultA != null && resultB != null) DrawResults();
        BalanceCalculatorLiveCheck.DrawReport();
    }

    private void DrawComposition(string title, BalanceComposition composition)
    {
        using var column = new EditorGUILayout.VerticalScope(GUILayout.Width((position.width - 40f) * .5f));
        EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
        for (int i = 0; i < composition.Rows.Count; i++)
        {
            var row = composition.Rows[i];
            using (new EditorGUILayout.HorizontalScope())
            {
                int selected = Array.IndexOf(assets.Units, row.Data);
                row.Data = assets.Units[EditorGUILayout.Popup(Math.Max(0, selected), unitNames)];
                if (GUILayout.Button("삭제", GUILayout.Width(48f)))
                {
                    composition.Rows.RemoveAt(i--);
                    GUI.changed = true;
                    continue;
                }
            }
            row.Count = Math.Max(1, EditorGUILayout.DelayedIntField("마리 수", row.Count));
            row.AccountLevel = Mathf.Clamp(EditorGUILayout.DelayedIntField("계정 강화 레벨", row.AccountLevel),
                1, DeckUpgradeProgress.CurrentMaxLevel);
            row.UpgradeLevel = Math.Max(0, EditorGUILayout.DelayedIntField("인게임 강화 횟수", row.UpgradeLevel));
            row.BaseLevel = Math.Max(1, EditorGUILayout.DelayedIntField("합성 레벨 · 토템 전", row.BaseLevel));
            row.GridRow = EditorGUILayout.Popup("카드 적용 행 · 아래부터", row.GridRow, GridRows);
            DrawOptions("수신 레벨 토템", row.Totems, assets.Totems, totem => totem.totemName, false);
            EditorGUILayout.Space(8f);
        }
        if (GUILayout.Button("유닛 추가"))
        {
            composition.Rows.Add(new BalanceRow { Data = assets.Units[0] });
            GUI.changed = true;
        }
        EditorGUILayout.Space(6f);
        DrawOptions("선택지 카드", composition.Cards, assets.Cards, card => card.chooseName, false);
    }

    private static void DrawOptions<T>(string label, List<T> selected, T[] options, Func<T, string> name, bool allowRepeat)
    {
        foreach (var item in selected.ToArray())
        {
            using var line = new EditorGUILayout.HorizontalScope();
            EditorGUILayout.LabelField(name(item));
            if (GUILayout.Button("삭제", GUILayout.Width(48f)))
            {
                selected.Remove(item);
                GUI.changed = true;
            }
        }
        var available = allowRepeat ? options : options.Where(item => !selected.Contains(item)).ToArray();
        using (new EditorGUI.DisabledScope(available.Length == 0))
        {
            string[] labels = new[] { label + " 추가…" }.Concat(available.Select(name)).ToArray();
            int index = EditorGUILayout.Popup(0, labels);
            if (index > 0)
            {
                selected.Add(available[index - 1]);
                GUI.changed = true;
            }
        }
    }

    private void Invalidate()
    {
        resultA = null;
        resultB = null;
        boss = null;
        bossError = null;
        error = null;
    }

    private void Calculate()
    {
        Invalidate();
        try
        {
            if (BalanceCalculator.TryBoss(assets.Modes[mode], round, out var stats, out bossError)) boss = stats;
            resultA = BalanceCalculator.Calculate(assets, a, boss);
            resultB = BalanceCalculator.Calculate(assets, b, boss);
        }
        catch (Exception exception)
        {
            error = "계산 실패 · " + exception.GetBaseException().Message;
        }
    }

    private void DrawResults()
    {
        EditorGUILayout.Space(10f);
        if (boss.HasValue)
        {
            var stats = boss.Value;
            EditorGUILayout.LabelField($"{stats.Source.DisplayName}   HP {stats.MaxHp:N2}    방어 {stats.Defense:N2}", EditorStyles.boldLabel);
        }
        else
            EditorGUILayout.LabelField($"{bossError} 방어 적용 전 DPS입니다.", EditorStyles.wordWrappedLabel);

        var change = BalanceCalculator.Compare(resultA.TotalDps, resultB.TotalDps);
        DrawMetric("A 대비 B DPS  " + (change?.ToString("+0.00%;-0.00%;0.00%") ?? "—"),
            resultA.HasOmittedDamage || resultB.HasOmittedDamage, EditorStyles.boldLabel);
        using (new EditorGUILayout.HorizontalScope())
        {
            DrawResult("구성 A", a, resultA);
            DrawResult("구성 B", b, resultB);
        }
    }

    private void DrawResult(string title, BalanceComposition composition, BalanceResult result)
    {
        using var column = new EditorGUILayout.VerticalScope(GUILayout.Width((position.width - 40f) * .5f));
        DrawMetric($"{title}   총 DPS {Number(result.TotalDps)}", result.HasOmittedDamage, EditorStyles.boldLabel);
        var seconds = result.KillSeconds(boss);
        DrawMetric("처치 시간  " + (seconds.HasValue ? Number(seconds.Value) + "초" : "—"),
            result.HasOmittedDamage, EditorStyles.label);
        for (int i = 0; i < result.Rows.Count; i++)
        {
            var row = composition.Rows[i];
            var value = result.Rows[i];
            EditorGUILayout.Space(5f);
            EditorGUILayout.LabelField($"{row.Data.unitName} ×{row.Count}  ·  합성+토템 Lv.{value.Level} / 성장 {Tiers[(int)value.GrowthTier]}",
                EditorStyles.wordWrappedLabel);
            EditorGUILayout.LabelField($"DPS   일반 {Number(value.BasicDps)}   스킬 {Number(value.SkillDps)}   합계 {Number(value.TotalDps)}",
                EditorStyles.wordWrappedLabel);
            if (value.SkillTimingNote != null)
                EditorGUILayout.LabelField(value.SkillTimingNote, EditorStyles.miniLabel);
            DrawOmitted(value.Omitted);
        }
        DrawOmitted(result.Omitted);
    }

    private static void DrawMetric(string label, bool omittedDamage, GUIStyle style)
    {
        using var line = new EditorGUILayout.HorizontalScope();
        GUILayout.Label(label, style, GUILayout.ExpandWidth(false));
        if (omittedDamage) GUILayout.Label("피해 일부 미반영", EditorStyles.miniButton, GUILayout.ExpandWidth(false));
    }

    private static void DrawOmitted(BalanceOmissions effects)
    {
        if (!effects.Labels.Any()) return;
        EditorGUILayout.LabelField("미반영", EditorStyles.boldLabel);
        foreach (var effect in effects.Labels.OrderBy(value => value, StringComparer.Ordinal))
            EditorGUILayout.LabelField("• " + effect, EditorStyles.wordWrappedMiniLabel);
    }

    private static string Number(double value) => value.ToString("N2", CultureInfo.CurrentCulture);
}

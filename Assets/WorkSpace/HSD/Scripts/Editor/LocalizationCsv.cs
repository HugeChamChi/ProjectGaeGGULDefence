using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using GGD.BackendCharts;
using TMPro;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.Localization;
using UnityEngine;
using UnityEngine.Localization.Tables;

namespace HSD.Editor
{
    /// <summary>
    /// 화면 문구 CSV(Key,ko,en,ja)를 같은 이름의 String Table에 넣는다. 고치는 곳은 CSV이고 String Table은 결과물이다.
    /// </summary>
    public static class LocalizationCsv
    {
        private static readonly string[] Tables = { "Common", "Data" };
        // 서버 차트에만 있는 문구. 에디터가 원문을 알 수 없어 Data.csv에 직접 쓴다.
        private static readonly string[] ChartPrefixes = { "unit_bonus_", "shop_" };

        private static string PathOf(string table) => $"Assets/WorkSpace/HSD/Localization/{table}.csv";

        [MenuItem("Tools/Localization/Import CSV")]
        public static void ImportAll()
        {
            CollectContent();
            foreach (string table in Tables) Import(table);
            AssetDatabase.SaveAssets();
        }

        /// <summary>외부에서 받은 표로 CSV를 바꾸고 String Table에 넣는다. 빠진 키가 있으면 화면 문구가 사라지므로 바꾸지 않는다.</summary>
        internal static void Replace(string table, string csv)
        {
            var rows = Parse(csv);
            var missing = Parse(File.ReadAllText(PathOf(table))).Select(row => row[0]).Except(rows.Select(row => row[0])).ToList();
            if (missing.Count > 0)
            {
                Debug.LogError($"[LocalizationCsv] 받은 {table} 표에 없는 키가 있어 중단했습니다: {string.Join(", ", missing)}");
                return;
            }
            Write(table, rows);
            Import(table);
        }

        /// <summary>에디터에서 만드는 글자에 문구 키를 붙이고, 미리 보이도록 한국어를 넣는다.</summary>
        public static void Attach(TMP_Text text, string key)
        {
            var label = text.TryGetComponent(out LocalizedText existing) ? existing : text.gameObject.AddComponent<LocalizedText>();
            var serialized = new SerializedObject(label);
            serialized.FindProperty("_key").stringValue = key;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            text.text = Parse(File.ReadAllText(PathOf("Common"))).First(row => row[0] == key)[1];
        }

        /// <summary>에셋이 가진 한국어를 Data.csv의 원문 열에 모은다. 번역은 그대로 두고, 에셋에서 없어진 문구는 뺀다.</summary>
        private static void CollectContent()
        {
            var sources = new Dictionary<string, string>();
            var bonuses = UnitTotemLevelBonusChart.Bundled().Values.SelectMany(milestones => milestones);
            foreach (var (key, source) in ShippedContent().Concat(bonuses).SelectMany(content => content.LocalizedTexts))
            {
                if (string.IsNullOrWhiteSpace(source)) continue;
                string text = source.Replace("\r\n", "\n");
                if (!sources.TryAdd(key, text) && sources[key] != text)
                    Debug.LogError($"[LocalizationCsv] {key}: 같은 키의 한국어가 에셋마다 다릅니다. '{sources[key]}' / '{text}'");
            }
            var rows = Parse(File.ReadAllText(PathOf("Data")));
            var byKey = rows.Skip(1).Where(row => sources.ContainsKey(row[0]) || ChartPrefixes.Any(row[0].StartsWith)).ToDictionary(row => row[0]);
            foreach (var pair in sources)
            {
                if (!byKey.TryGetValue(pair.Key, out var row))
                {
                    row = Enumerable.Repeat("", rows[0].Length).ToArray();
                    byKey[row[0] = pair.Key] = row;
                }
                else if (row[1] != pair.Value && row.Skip(2).Any(text => text.Length > 0))
                    Debug.LogWarning($"[LocalizationCsv] {pair.Key}: 한국어가 바뀌었습니다. 번역도 맞는지 확인하세요. '{row[1]}' → '{pair.Value}'");
                row[1] = pair.Value;
            }
            Write("Data", rows.Take(1).Concat(byKey.Values.OrderBy(row => row[0], StringComparer.Ordinal)));
        }

        // 빌드에 들어가는 에셋만 본다. 실험실 에셋은 같은 ID에 다른 글을 쓴다.
        private static IEnumerable<ILocalizedContent> ShippedContent()
        {
            var addressables = new List<AddressableAssetEntry>();
            AddressableAssetSettingsDefaultObject.Settings.GetAllAssets(addressables, false);
            var roots = EditorBuildSettings.scenes.Where(scene => scene.enabled).Select(scene => scene.path)
                .Concat(AssetDatabase.GetAllAssetPaths().Where(path => path.StartsWith("Assets/") && path.Contains("/Resources/")))
                .Concat(addressables.Select(entry => entry.AssetPath));
            return AssetDatabase.GetDependencies(roots.ToArray(), true)
                .Where(path => typeof(ILocalizedContent).IsAssignableFrom(AssetDatabase.GetMainAssetTypeAtPath(path)))
                .Select(AssetDatabase.LoadMainAssetAtPath).Cast<ILocalizedContent>();
        }

        private static void Import(string table)
        {
            var collection = LocalizationEditorSettings.GetStringTableCollection(table);
            var shared = collection.SharedData;
            var rows = Parse(File.ReadAllText(PathOf(table)));
            for (int column = 1; column < rows[0].Length; column++)
            {
                if (collection.GetTable(rows[0][column]) is not StringTable target) continue; // 비고처럼 번역이 아닌 열
                foreach (var row in rows.Skip(1))
                {
                    long id = (shared.GetEntry(row[0]) ?? shared.AddKey(row[0])).Id;
                    string text = row[column];
                    if (text.Length > 0 && !Markers(table, text).SetEquals(Markers(table, row[1])))
                    {
                        // 게임이 읽다가 멈출 수 있어 넣지 않는다. 한국어로 나온다.
                        Debug.LogError($"[LocalizationCsv] {table} {row[0]} {rows[0][column]}: 번역의 표시({{..}}, [..])가 한국어와 다릅니다. '{text}'");
                        text = "";
                    }
                    if (text.Length == 0) target.RemoveEntry(id); // 빈 번역은 한국어로 나온다
                    else target.AddEntry(id, text);
                }
                EditorUtility.SetDirty(target);
            }
            var keys = new HashSet<string>(rows.Select(row => row[0]));
            foreach (var stale in shared.Entries.Where(entry => !keys.Contains(entry.Key)).ToList()) collection.RemoveEntry(stale.Id);
            EditorUtility.SetDirty(shared);
            EditorUtility.SetDirty(collection);
            Debug.Log($"[LocalizationCsv] {table}: 문구 {rows.Count - 1}개");
        }

        // 게임이 값이나 링크로 바꾸는 표시. 짝이 맞지 않는 괄호도 세어 한국어와 달라지게 한다.
        // 코드 문구는 {0:N0}의 형식이 언어마다 달라도 된다. 에셋·차트 문구는 {value}, [해킹]을 글자 그대로 찾아 바꾸므로 통째로 같아야 한다.
        private static HashSet<string> Markers(string table, string text)
        {
            if (table != "Data") text = Regex.Replace(text.Replace("{{", "").Replace("}}", ""), @"\{([^{}:]*):[^{}]*\}", "{$1}");
            return new HashSet<string>(Regex.Matches(text, table == "Data" ? @"\{[^{}]*\}|\[[^\]]*\]|[{}\[\]]" : @"\{[^{}]*\}|[{}]").Select(match => match.Value));
        }

        // 엑셀이 한글을 바로 읽도록 BOM을 붙인다.
        private static void Write(string table, IEnumerable<string[]> rows) =>
            File.WriteAllText(PathOf(table), string.Concat(rows.Select(row => string.Join(",", row.Select(Quote)) + "\n")), new UTF8Encoding(true));

        private static string Quote(string field) =>
            field.IndexOfAny(new[] { ',', '"', '\n' }) < 0 ? field : "\"" + field.Replace("\"", "\"\"") + "\"";

        // 따옴표 안의 쉼표와 줄바꿈을 지원한다. 모든 줄의 칸 수를 머리글에 맞춘다.
        private static List<string[]> Parse(string text)
        {
            var rows = new List<string[]>();
            var row = new List<string>();
            var field = new StringBuilder();
            bool quoted = false;
            text = text.TrimStart('﻿').Replace("\r\n", "\n");
            if (!text.EndsWith("\n")) text += "\n";
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quoted && c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = !quoted;
                else if (quoted || c != ',' && c != '\n') field.Append(c);
                else
                {
                    row.Add(field.ToString());
                    field.Clear();
                    if (c == ',') continue;
                    int width = rows.Count == 0 ? row.Count : rows[0].Length;
                    if (row[0].Length > 0) rows.Add(row.Concat(Enumerable.Repeat("", width)).Take(width).ToArray());
                    row.Clear();
                }
            }
            return rows;
        }
    }
}

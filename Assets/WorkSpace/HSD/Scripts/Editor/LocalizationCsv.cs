using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TMPro;
using UnityEditor;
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

        private static string PathOf(string table) => $"Assets/WorkSpace/HSD/Localization/{table}.csv";

        [MenuItem("Tools/Localization/Import CSV")]
        public static void ImportAll()
        {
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
                    if (row[column].Length == 0) target.RemoveEntry(id); // 빈 번역은 한국어로 나온다
                    else target.AddEntry(id, row[column]);
                }
                EditorUtility.SetDirty(target);
            }
            var keys = new HashSet<string>(rows.Select(row => row[0]));
            foreach (var stale in shared.Entries.Where(entry => !keys.Contains(entry.Key)).ToList()) collection.RemoveEntry(stale.Id);
            EditorUtility.SetDirty(shared);
            EditorUtility.SetDirty(collection);
            Debug.Log($"[LocalizationCsv] {table}: 문구 {rows.Count - 1}개");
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

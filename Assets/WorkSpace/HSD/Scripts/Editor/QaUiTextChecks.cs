using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEditor;
using UnityEditor.Localization;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Localization.Tables;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace HSD.Editor
{
    /// <summary>
    /// 화면 문구 QA(docs/qa/manual-tc.md의 F). LocalizedText 글자를 ko·en·ja로 바꿔 번역 때문에 생긴 칸 넘침과 빠진 글자(□)를 찾고,
    /// 선택지 카드 설명의 용어 링크가 세 언어에서 같은지 본다. 화면은 기준 해상도 1080×1920.
    /// 코드가 글자를 넣는 칸, 터치, 연출은 보지 않는다. 씬은 batchmode에서만 연다(열린 에디터의 씬을 바꾸지 않게).
    /// </summary>
    public static class QaUiTextChecks
    {
        private static readonly string[] Locales = { "ko", "en", "ja" };
        private static readonly Vector2 ScreenSize = new(1080, 1920);
        private const string ReportPath = "outputs/qa/latest/unity-text.md";
        private const string GlossaryPath = "Assets/WorkSpace/USW/Data/UI/TermGlossary.asset";

        [MenuItem("Tools/QA/화면 문구 검사 (프리팹)")]
        public static void RunMenu() => Debug.Log(Run(includeScenes: false));

        /// <summary>batchmode 진입점(-executeMethod HSD.Editor.QaUiTextChecks.RunBatch). 씬도 열어 보고 0(통과)·1(실패)로 끝낸다. 저장하지 않는다.</summary>
        public static void RunBatch()
        {
            // 열린 에디터에서 부르면 저장 안 한 씬을 묻지 않고 바꾸고 에디터를 끈다.
            if (!Application.isBatchMode) throw new InvalidOperationException("RunBatch는 batchmode 전용이다. 열린 에디터에서는 Run(false)를 쓴다.");
            int code = 1;
            try { code = Run(includeScenes: true).StartsWith("# 화면 문구 QA: PASS") ? 0 : 1; }
            catch (Exception e) { Debug.LogException(e); Write("# 화면 문구 QA: ERROR\n\n```\n" + e + "\n```\n"); }
            EditorApplication.Exit(code);
        }

        /// <summary>검사 후 보고서를 outputs/qa/latest/unity-text.md에 쓰고 돌려준다. 첫 줄이 PASS·FAIL.</summary>
        public static string Run(bool includeScenes)
        {
            if (EditorApplication.isPlaying) throw new InvalidOperationException("Play 모드 밖에서 실행하세요.");
            if (includeScenes && !Application.isBatchMode) throw new InvalidOperationException("씬 검사는 batchmode에서만 한다(열린 씬을 저장 없이 바꾸지 않게).");
            var tally = new Tally();
            var service = new TableService();
            int prefabs = 0, scenes = 0;
            try
            {
                L10n.Inject(service);
                string script = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(
                    MonoImporter.GetAllRuntimeMonoScripts().First(s => s.GetClass() == typeof(LocalizedText))));
                foreach (string path in AssetsContaining(script, ".prefab")) { CheckPrefab(path, service, tally); prefabs++; }
                if (includeScenes)
                    foreach (string path in AssetsContaining(script, ".unity")) { CheckScene(path, service, tally); scenes++; }
                CheckTermLinks(service, tally);
            }
            finally { L10n.Inject(new LocalizationService()); }

            bool pass = tally.Failures.Count == 0 && tally.Measured > 0;
            var report = new StringBuilder();
            report.AppendLine($"# 화면 문구 QA: {(pass ? "PASS" : "FAIL")}");
            report.AppendLine();
            report.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm} · 프리팹 {prefabs}개, 씬 {(includeScenes ? scenes + "개" : "제외(에디터 열린 상태)")}, " +
                $"글자 측정 {tally.Measured}회(측정 불가 {tally.Unmeasured}), 카드 {tally.Cards}장 × 3언어 용어 링크");
            report.AppendLine($"실패 {Distinct(tally.Failures)}건, 참고(한국어부터 넘침) {Distinct(tally.Notes)}건(같은 프리팹의 반복 위치는 한 건)");
            if (tally.Measured == 0) report.AppendLine("\n글자를 하나도 측정하지 못했다. TMP가 깨어나지 않았는지 확인한다.");
            AppendTable(report, "실패", tally.Failures);
            AppendTable(report, "참고: 한국어부터 칸보다 큰 글자(번역 문제 아님, 디자인 확인)", tally.Notes);
            if (tally.UnmeasuredAt.Count > 0)
                report.AppendLine().AppendLine("## 측정 불가(글자를 만들지 못함)").AppendLine()
                    .AppendLine(string.Join("\n", tally.UnmeasuredAt.Distinct().Select(w => "- " + w)));
            Write(report.ToString());
            return report.ToString();
        }

        private static void CheckPrefab(string path, TableService service, Tally tally)
        {
            var scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var canvas = new GameObject("QA Canvas", typeof(RectTransform), typeof(Canvas));
                SceneManager.MoveGameObjectToScene(canvas, scene);
                canvas.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
                ((RectTransform)canvas.transform).sizeDelta = ScreenSize;
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path), scene);
                instance.transform.SetParent(canvas.transform, false);
                Measure(path, new[] { canvas.transform }, service, tally);
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
        }

        private static void CheckScene(string path, TableService service, Tally tally)
        {
            var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            var roots = scene.GetRootGameObjects().Select(go => go.transform).ToArray();
            // 화면 캔버스는 batchmode의 화면 크기를 따르므로 기준 해상도 크기의 월드 캔버스로 바꿔 잰다. 씬은 저장하지 않는다.
            foreach (var canvas in roots.SelectMany(r => r.GetComponentsInChildren<Canvas>(true)))
                if (canvas.renderMode != RenderMode.WorldSpace && (canvas.transform.parent == null || canvas.transform.parent.GetComponentInParent<Canvas>(true) == null))
                {
                    canvas.renderMode = RenderMode.WorldSpace;
                    ((RectTransform)canvas.transform).sizeDelta = ScreenSize;
                }
            Measure(path, roots, service, tally);
        }

        private static void Measure(string asset, Transform[] roots, TableService service, Tally tally)
        {
            var texts = roots.SelectMany(r => r.GetComponentsInChildren<LocalizedText>(true))
                .Select(l => (Key: new SerializedObject(l).FindProperty("_key").stringValue, Text: l.GetComponent<TMP_Text>()))
                .Where(t => t.Text != null && !string.IsNullOrEmpty(t.Key)).ToList();
            // 한 번도 켜지지 않은 TMP는 글자를 만들지 않는다. 미리보기·저장하지 않는 씬이라 상위까지 켜서 잰다.
            foreach (var (_, text) in texts)
                for (var t = text.transform; t != null; t = t.parent)
                    if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
            var koreanOverflow = new HashSet<TMP_Text>();
            char missing = TMP_Settings.missingGlyphCharacter == 0 ? '\u25A1' : (char)TMP_Settings.missingGlyphCharacter;
            foreach (string locale in Locales)
            {
                service.ChangeLocale(locale);
                foreach (var (key, text) in texts) text.text = L10n.Get(key);
                RebuildLayouts(roots);
                foreach (var (key, text) in texts)
                {
                    if (string.IsNullOrWhiteSpace(text.text)) continue;
                    text.ForceMeshUpdate(true, true);
                    var info = text.textInfo;
                    string where = $"`{asset}` {PathOf(text.transform)}";
                    if (info == null || info.characterCount == 0) { tally.Unmeasured++; tally.UnmeasuredAt.Add(where); continue; }
                    tally.Measured++;
                    int boxes = info.characterInfo.Take(info.characterCount).Count(c => c.character == missing) - text.text.Count(c => c == missing);
                    if (boxes > 0) tally.Failures.Add(("빠진 글자", where, key, locale, $"□ {boxes}개"));
                    if (!Overflows(text, out string size)) continue;
                    if (locale == "ko") { koreanOverflow.Add(text); tally.Notes.Add(("넘침", where, key, locale, size)); }
                    else if (!koreanOverflow.Contains(text)) tally.Failures.Add(("넘침", where, key, locale, size));
                }
            }
        }

        // 루트에 레이아웃 컴포넌트가 없으면 ForceRebuildLayoutImmediate가 아래를 건너뛴다. 레이아웃 그룹·크기 맞춤이 붙은 칸마다
        // 깊은 것부터 다시 계산한다. 중첩된 크기 맞춤은 한 번에 끝나지 않을 수 있어 두 번 돈다.
        private static void RebuildLayouts(Transform[] roots)
        {
            Canvas.ForceUpdateCanvases();
            var rects = roots.SelectMany(r => r.GetComponentsInChildren<RectTransform>(true))
                .Where(r => r.GetComponent<ILayoutController>() != null)
                .OrderByDescending(r => { int depth = 0; for (var t = r.parent; t != null; t = t.parent) depth++; return depth; })
                .ToList();
            for (int pass = 0; pass < 2; pass++)
                foreach (var rect in rects) LayoutRebuilder.ForceRebuildLayoutImmediate(rect);
        }

        private static bool Overflows(TMP_Text text, out string size)
        {
            Rect rect = text.rectTransform.rect;
            Vector4 margin = text.margin;
            float width = rect.width - margin.x - margin.z, height = rect.height - margin.y - margin.w;
            Vector2 rendered = text.GetRenderedValues(true);
            size = $"글자 {rendered.x:0}×{rendered.y:0}, 칸 {width:0}×{height:0}, 크기 {text.fontSize:0.#}";
            bool cut = text.isTextOverflowing && text.overflowMode != TextOverflowModes.Overflow; // 말줄임·자르기: 글자가 잘렸다
            // 한 줄 글자의 세로 초과는 대체 글꼴의 줄 높이(크기의 약 1.45배) 때문이라 보지 않는다. 줄바꿈된 글이 칸 아래로 넘칠 때만 잡는다.
            bool tall = text.textInfo.lineCount > 1 && rendered.y > height + Mathf.Max(1f, text.fontSize * 0.1f);
            return cut || rendered.x > width + 1f || tall;
        }

        // F4: 한국어 설명에서 링크되는 용어가 영어·일본어 설명에서도 링크되고, 그 용어 설명이 번역돼 있어야 한다.
        private static void CheckTermLinks(TableService service, Tally tally)
        {
            var glossary = AssetDatabase.LoadAssetAtPath<TermGlossary>(GlossaryPath) ?? throw new InvalidOperationException("없음: " + GlossaryPath);
            var linker = new TermLinker(glossary, Color.cyan, Color.yellow);
            var cards = AssetDatabase.FindAssets("t:LevelUpData").Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p)
                .Select(p => (Path: p, Card: AssetDatabase.LoadAssetAtPath<LevelUpData>(p)))
                .Where(c => c.Card != null && c.Card.DescriptionTerms.Length > 0).ToList();
            tally.Cards = cards.Count;
            foreach (var (path, card) in cards)
            {
                var korean = new Dictionary<string, HashSet<string>>();
                foreach (string locale in Locales)
                {
                    service.ChangeLocale(locale);
                    foreach (var (field, text) in new[] { ("자세히", card.DisplayDescription), ("간단히", card.DisplayBrief) })
                    {
                        var ids = new HashSet<string>(TermLinker.LinkedIds(linker.AddLinks(text ?? "", card.DescriptionTerms)));
                        if (locale == "ko") { korean[field] = ids; continue; }
                        string where = $"`{path}` {field}";
                        var lost = korean[field].Except(ids).ToList();
                        var added = ids.Except(korean[field]).ToList();
                        if (lost.Count > 0) tally.Failures.Add(("용어 링크 빠짐", where, card.chooseId.ToString(), locale, string.Join(", ", lost)));
                        if (added.Count > 0) tally.Failures.Add(("용어 링크 추가됨", where, card.chooseId.ToString(), locale, string.Join(", ", added)));
                    }
                    if (locale == "ko") continue;
                    foreach (string id in korean.Values.SelectMany(s => s).Distinct())
                        if (glossary.TryFind(id, out var entry)
                            && (L10n.GetData($"term_{id}_brief", entry.BriefBody) == entry.BriefBody || L10n.GetData($"term_{id}_detail", entry.DetailedBody) == entry.DetailedBody))
                            tally.Failures.Add(("용어 설명 번역 없음", $"`{GlossaryPath}`", id, locale, $"카드 {card.chooseId}에서 링크됨"));
                }
            }
            tally.Failures = tally.Failures.Distinct().ToList();
        }

        private static IEnumerable<string> AssetsContaining(string guid, string extension) =>
            AssetDatabase.GetAllAssetPaths().Where(p => p.StartsWith("Assets/") && p.EndsWith(extension))
                .Where(p => File.ReadAllText(p).Contains(guid)).OrderBy(p => p, StringComparer.Ordinal);

        private static string PathOf(Transform transform)
        {
            var names = new List<string>();
            for (var t = transform; t != null && t.name != "QA Canvas"; t = t.parent) names.Add(t.name);
            names.Reverse();
            return string.Join("/", names);
        }

        private static void AppendTable(StringBuilder report, string title, List<(string Kind, string Where, string Key, string Locale, string Detail)> rows)
        {
            if (rows.Count == 0) return;
            report.AppendLine().AppendLine($"## {title}").AppendLine().AppendLine("| 종류 | 위치 | 키 | 언어 | 내용 |").AppendLine("|---|---|---|---|---|");
            // 같은 프리팹이 여러 씬에 들어 있으면 같은 줄이 반복된다. 첫 위치와 나머지 수만 적는다.
            foreach (var group in rows.GroupBy(r => (r.Kind, r.Key, r.Locale, r.Detail)))
            {
                var places = group.Select(r => r.Where).ToList();
                string where = places.Count == 1 ? places[0] : $"{places[0]} 외 {places.Count - 1}곳";
                report.AppendLine($"| {group.Key.Kind} | {where} | {group.Key.Key} | {group.Key.Locale} | {group.Key.Detail} |");
            }
        }

        private static int Distinct(List<(string Kind, string Where, string Key, string Locale, string Detail)> rows) =>
            rows.Select(r => (r.Kind, r.Key, r.Locale, r.Detail)).Distinct().Count();

        private static void Write(string text)
        {
            string path = Path.Combine(Path.GetDirectoryName(Application.dataPath), ReportPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }

        private sealed class Tally
        {
            public int Measured, Unmeasured, Cards;
            public List<string> UnmeasuredAt = new();
            public List<(string Kind, string Where, string Key, string Locale, string Detail)> Failures = new(), Notes = new();
        }

        /// <summary>게임의 LocalizationService와 같은 규칙으로 에디터의 String Table을 바로 읽는다(번역이 없으면 한국어).</summary>
        private sealed class TableService : ILocalizationService
        {
            private readonly Dictionary<string, string> _korean = Read(Resources.Load<LocalizationBaseTables>(LocalizationBaseTables.ResourcePath)?.Common);
            private Dictionary<ELocTable, Dictionary<string, string>> _translated = new();
            public string CurrentLocale { get; private set; } = "ko";
            public event Action<string> OnLocaleChanged;

            public UniTask InitializeAsync() => UniTask.CompletedTask;
            public string Get(ELocTable table, string key) =>
                _translated.TryGetValue(table, out var t) && t.TryGetValue(key, out var text) ? text
                : table == ELocTable.Common && _korean.TryGetValue(key, out text) ? text : key;
            public string GetFormatted(ELocTable table, string key, params object[] args) => string.Format(Get(table, key), args);
            public string GetData(string key, string source) => _translated.TryGetValue(ELocTable.Data, out var t) && t.TryGetValue(key, out var text) ? text : source;
            public string GetSource(string key) => _korean.TryGetValue(key, out var text) ? text : key;

            public void ChangeLocale(string code)
            {
                _translated = code == "ko" ? new()
                    : new() { [ELocTable.Common] = Read(Table("Common", code)), [ELocTable.Data] = Read(Table("Data", code)) };
                CurrentLocale = code;
                OnLocaleChanged?.Invoke(code);
            }

            private static StringTable Table(string collection, string code) =>
                LocalizationEditorSettings.GetStringTableCollection(collection)?.GetTable(code) as StringTable
                ?? throw new InvalidOperationException($"String Table 없음: {collection} {code}");

            private static Dictionary<string, string> Read(StringTable table) =>
                table == null ? throw new InvalidOperationException("한국어 기본 표 없음: Resources/" + LocalizationBaseTables.ResourcePath)
                : table.Values.Where(e => !string.IsNullOrEmpty(e.LocalizedValue)).ToDictionary(e => e.Key, e => e.LocalizedValue);
        }
    }
}

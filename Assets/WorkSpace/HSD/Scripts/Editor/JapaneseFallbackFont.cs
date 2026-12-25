using System;
using System.Collections.Generic;
using System.IO;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;

namespace HSD.Editor
{
    /// <summary>일본어 대체 글꼴(Noto Sans JP Bold, OFL)을 동적 TMP 글꼴로 만들어 TMP Settings 대체 목록에 넣고, 번역표의 일본어 글자가 모두 있는지 확인한다.</summary>
    public static class JapaneseFallbackFont
    {
        private const string SourcePath = "Assets/WorkSpace/HSD/Fonts/NotoSansJP-Bold.otf";
        private const string AssetPath = "Assets/WorkSpace/HSD/Fonts/NotoSansJP-Bold SDF.asset";
        private static readonly string[] Csvs = { "Assets/WorkSpace/HSD/Localization/Common.csv", "Assets/WorkSpace/HSD/Localization/Data.csv" };

        [MenuItem("Tools/Localization/Register Japanese Fallback Font")]
        public static void Register()
        {
            var font = AssetDatabase.LoadAssetAtPath<Font>(SourcePath) ?? throw new InvalidOperationException("Missing " + SourcePath);
            var asset = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(AssetPath);
            if (asset == null)
            {
                asset = TMP_FontAsset.CreateFontAsset(font, 90, 9, GlyphRenderMode.SDFAA, 2048, 2048, AtlasPopulationMode.Dynamic, true);
                asset.name = Path.GetFileNameWithoutExtension(AssetPath);
                AssetDatabase.CreateAsset(asset, AssetPath);
                asset.material.name = asset.name + " Material";
                AssetDatabase.AddObjectToAsset(asset.material, asset);
                asset.atlasTexture.name = asset.name + " Atlas";
                AssetDatabase.AddObjectToAsset(asset.atlasTexture, asset);
                var assetObject = new SerializedObject(asset);
                var clear = assetObject.FindProperty("m_ClearDynamicDataOnBuild");
                if (clear != null) { clear.boolValue = true; assetObject.ApplyModifiedPropertiesWithoutUndo(); }
            }

            if (asset.atlasPopulationMode != AtlasPopulationMode.Dynamic || asset.sourceFontFile != font)
                throw new InvalidOperationException($"[JapaneseFallbackFont] {AssetPath}의 Atlas Population Mode를 Dynamic으로 설정하고 {SourcePath}를 원본으로 연결하세요.");

            var settings = new SerializedObject(TMP_Settings.instance);
            var list = settings.FindProperty("m_fallbackFontAssets");
            bool listed = false;
            for (int i = 0; i < list.arraySize; i++) listed |= list.GetArrayElementAtIndex(i).objectReferenceValue == asset;
            if (!listed)
            {
                list.InsertArrayElementAtIndex(list.arraySize);
                list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = asset;
                settings.ApplyModifiedPropertiesWithoutUndo();
            }
            AssetDatabase.SaveAssets();

            var missing = MissingCharacters(font);
            if (missing.Count > 0) throw new InvalidOperationException("[JapaneseFallbackFont] 글꼴에 없는 글자: " + string.Join(" ", missing));
            Debug.Log("[JapaneseFallbackFont] PASS: 대체 글꼴 등록, 번역표 일본어 글자 모두 있음");
        }

        // 번역표의 가나·한자·전각 문자 중 글꼴에 없는 것.
        private static List<string> MissingCharacters(Font font)
        {
            FontEngine.InitializeFontEngine();
            if (FontEngine.LoadFontFace(font, 90) != FontEngineError.Success) throw new InvalidOperationException("Font load failed: " + SourcePath);
            var seen = new HashSet<int>();
            var missing = new List<string>();
            foreach (var csv in Csvs)
            {
                string text = File.ReadAllText(csv);
                for (int i = 0; i < text.Length; i++)
                {
                    int code = char.ConvertToUtf32(text, i);
                    if (char.IsHighSurrogate(text[i])) i++;
                    if (!IsJapanese(code) || !seen.Add(code)) continue;
                    if (!FontEngine.TryGetGlyphIndex((uint)code, out uint glyph) || glyph == 0) missing.Add(char.ConvertFromUtf32(code));
                }
            }
            return missing;
        }

        private static bool IsJapanese(int code) =>
            code is >= 0x3000 and <= 0x30FF or >= 0x4E00 and <= 0x9FFF or >= 0xFF00 and <= 0xFFEF;
    }
}

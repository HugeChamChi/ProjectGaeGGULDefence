using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Localization;
using UnityEngine.Localization.Settings;
using UnityEngine.Localization.Tables;

/// <summary>
/// ILocalizationService 구현체.
/// 한국어 표는 생성할 때 바로 읽고(LocalizationBaseTables), 다른 언어는 Unity Localization의 String Table을 받아 위에 덮는다.
/// 번역이 비었거나 표를 받지 못하면 한국어가 나온다.
/// </summary>
public class LocalizationService : ILocalizationService, IDisposable
{
    const string BaseLocale = "ko";

    static readonly Dictionary<ELocTable, string> TableNames = new()
    {
        { ELocTable.Common, "Common" },
        { ELocTable.Data, "Data" }
    };

    readonly Dictionary<string, string> _korean;
    Dictionary<ELocTable, Dictionary<string, string>> _translated = new(); // 한국어면 비어 있다
    int _request;

    public string CurrentLocale { get; private set; } = BaseLocale;
    public event Action<string> OnLocaleChanged;

    public LocalizationService()
    {
        var tables = Resources.Load<LocalizationBaseTables>(LocalizationBaseTables.ResourcePath);
        if (tables == null) Debug.LogError($"[LocalizationService] Resources/{LocalizationBaseTables.ResourcePath}가 없습니다.");
        _korean = Read(tables != null ? tables.Common : null);
        LocalizationSettings.SelectedLocaleChanged += OnSelectedLocaleChanged;
    }

    public void Dispose() => LocalizationSettings.SelectedLocaleChanged -= OnSelectedLocaleChanged;

    public async UniTask InitializeAsync()
    {
        await LocalizationSettings.InitializationOperation.Task;
        await ApplyAsync(LocalizationSettings.SelectedLocale);
    }

    public string Get(ELocTable table, string key)
    {
        if (TryTranslate(table, key, out string text)) return text;
        if (table == ELocTable.Common && _korean.TryGetValue(key, out text)) return text;
        Debug.LogWarning($"[LocalizationService] 키를 찾을 수 없습니다 — Table: {table}, Key: {key}");
        return key;
    }

    public string GetFormatted(ELocTable table, string key, params object[] args)
    {
        string raw = Get(table, key);
        try
        {
            return string.Format(raw, args);
        }
        catch (FormatException e)
        {
            Debug.LogWarning($"[LocalizationService] Format 오류 — Key: {key}, Error: {e.Message}");
            return raw;
        }
    }

    public string GetSource(string key) => _korean.TryGetValue(key, out string text) ? text : key;

    public string GetData(string key, string source) => TryTranslate(ELocTable.Data, key, out string text) ? text : source;

    public void ChangeLocale(string localeCode)
    {
        var locale = LocalizationSettings.AvailableLocales.GetLocale(localeCode);
        if (locale == null)
        {
            Debug.LogWarning($"[LocalizationService] 지원하지 않는 Locale: {localeCode}");
            return;
        }
        LocalizationSettings.SelectedLocale = locale;
    }

    bool TryTranslate(ELocTable table, string key, out string text)
    {
        text = null;
        return _translated.TryGetValue(table, out var entries) && entries.TryGetValue(key, out text);
    }

    // 설정 화면과 저장된 언어 복원은 LocalizationSettings를 바꾼다. 어디서 바꿔도 여기로 모인다.
    void OnSelectedLocaleChanged(Locale locale) => ApplyAsync(locale).Forget();

    async UniTask ApplyAsync(Locale locale)
    {
        int request = ++_request;
        string code = locale != null ? locale.Identifier.Code : BaseLocale;
        var translated = new Dictionary<ELocTable, Dictionary<string, string>>();
        if (code != BaseLocale)
        {
            foreach (var pair in TableNames)
            {
                try { translated[pair.Key] = Read(await LocalizationSettings.StringDatabase.GetTableAsync(pair.Value, locale).Task); }
                catch (Exception e) { Debug.LogWarning($"[LocalizationService] '{pair.Value}' 번역표를 받지 못해 한국어로 표시합니다: {e.Message}"); }
            }
        }
        if (request != _request) return; // 받는 사이 언어가 다시 바뀌었다
        bool changed = code != CurrentLocale;
        _translated = translated;
        CurrentLocale = code;
        if (changed) OnLocaleChanged?.Invoke(code);
    }

    // 빈 번역은 넣지 않는다. 조회가 한국어로 넘어간다.
    static Dictionary<string, string> Read(StringTable table)
    {
        var entries = new Dictionary<string, string>();
        if (table == null) return entries;
        foreach (var entry in table.Values)
            if (!string.IsNullOrEmpty(entry.LocalizedValue)) entries[entry.Key] = entry.LocalizedValue;
        return entries;
    }
}

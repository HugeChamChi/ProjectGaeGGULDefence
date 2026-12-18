using System;
using Cysharp.Threading.Tasks;

/// <summary>
/// 화면 문구를 키로 읽는 창구. 문구 원본은 Assets/WorkSpace/HSD/Localization의 CSV이고 String Table(Common, Data)로 들어간다.
/// <para>코드와 프리팹 문구: L10n.Get("mail_box_empty"), L10n.GetFormatted("time_hours_minutes", hours, minutes)</para>
/// <para>에셋·차트 문구: L10n.GetData("unit_1000_name", unitName). 에셋의 한국어가 원문이고 표에는 번역만 쓴다(ILocalizedContent).</para>
/// <para>번역이 비어 있으면 한국어를 돌려준다. 필드·정적 초기화식에서는 부르지 않는다(Unity가 Resources 읽기를 막는다).</para>
/// </summary>
public static class L10n
{
    static ILocalizationService _service;

    // RootLifetimeScope가 없는 씬(실험실, 씬 직접 실행)에서도 한국어 문구는 읽혀야 한다.
    static ILocalizationService Service
    {
        get
        {
            if (_service == null) Inject(new LocalizationService());
            return _service;
        }
    }

    /// <summary>화면 언어가 바뀌어 새 문구를 읽을 수 있을 때. 인자는 언어 코드다.</summary>
    public static event Action<string> OnLocaleChanged;

    /// <summary>RootLifetimeScope가 DI로 만든 서비스를 넣는다.</summary>
    public static void Inject(ILocalizationService service)
    {
        if (_service != null)
        {
            _service.OnLocaleChanged -= RaiseLocaleChanged;
            (_service as IDisposable)?.Dispose();
        }
        _service = service;
        _service.OnLocaleChanged += RaiseLocaleChanged;
    }

    /// <summary>고른 언어의 번역표를 받는다. 끝나기 전이나 실패했을 때는 한국어가 나온다.</summary>
    public static UniTask InitializeAsync() => Service.InitializeAsync();

    /// <summary>코드·프리팹 문구(Common).</summary>
    public static string Get(string key) => Service.Get(ELocTable.Common, key);

    /// <summary>값이 들어가는 코드 문구(Common). 표의 {0}, {1:N0}에 순서대로 넣는다.</summary>
    public static string GetFormatted(string key, params object[] args) => Service.GetFormatted(ELocTable.Common, key, args);

    /// <summary>번역하지 않은 한국어 원문(Common). 번역이 아직 없는 에셋·차트 문구에서 낱말을 찾을 때 쓴다.</summary>
    public static string GetSource(string key) => Service.GetSource(key);

    /// <summary>에셋이 가진 문구(Data). 번역이 없으면 에셋의 한국어 <paramref name="source"/>를 돌려준다.</summary>
    public static string GetData(string key, string source) => Service.GetData(key, source);

    /// <summary><see cref="ILocalizedContent"/>가 내놓는 키와 원문으로 읽는다.</summary>
    public static string GetData((string Key, string Source) text) => GetData(text.Key, text.Source);

    /// <summary>설명에서 용어를 찾는 표기들. 번역의 표기(표에 |로 이어 쓴다)를 원문 표기에 더한다. 번역이 덜 된 설명에서도 찾는다.</summary>
    public static string[] GetAliases((string Key, string Source) text)
    {
        string translated = GetData(text);
        return (translated == text.Source ? text.Source : text.Source + "|" + translated).Split('|');
    }

    public static string Get(ELocTable table, string key) => Service.Get(table, key);

    public static string GetFormatted(ELocTable table, string key, params object[] args) => Service.GetFormatted(table, key, args);

    /// <summary>현재 문구 언어 코드(ko, en, ja).</summary>
    public static string CurrentLocale => Service.CurrentLocale;

    /// <summary>언어를 바꾼다. 표를 받은 뒤 OnLocaleChanged가 온다.</summary>
    public static void ChangeLocale(string localeCode) => Service.ChangeLocale(localeCode);

    static void RaiseLocaleChanged(string localeCode) => OnLocaleChanged?.Invoke(localeCode);
}

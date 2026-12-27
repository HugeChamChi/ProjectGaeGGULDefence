using System;
using Cysharp.Threading.Tasks;

/// <summary>
/// 로컬라이제이션 서비스 인터페이스.
/// 즉시 조회, Locale 변경, 변경 이벤트를 제공합니다.
/// </summary>
public interface ILocalizationService
{
    /// <summary>
    /// 고른 언어의 번역표를 받습니다. 그 전에도 한국어 조회는 됩니다.
    /// </summary>
    UniTask InitializeAsync();

    /// <summary>
    /// key에 해당하는 문자열을 즉시 반환합니다. 번역이 없으면 한국어, 한국어도 없으면 key를 반환합니다.
    /// </summary>
    string Get(ELocTable table, string key);

    /// <summary>
    /// 포맷 인자를 포함하여 번역 문자열을 반환합니다.
    /// 내부적으로 string.Format을 사용합니다.
    /// </summary>
    string GetFormatted(ELocTable table, string key, params object[] args);

    /// <summary>
    /// 에셋이 가진 문구의 번역(Data 표)을 반환합니다. 번역이 없으면 에셋의 원문 source를 반환합니다.
    /// </summary>
    string GetData(string key, string source);

    /// <summary>
    /// 번역하지 않은 한국어 원문(Common 표)을 반환합니다.
    /// </summary>
    string GetSource(string key);

    /// <summary>
    /// Locale을 변경합니다. (예: "ko", "en", "ja")
    /// 변경 후 OnLocaleChanged 이벤트가 발생합니다.
    /// </summary>
    void ChangeLocale(string localeCode);

    /// <summary>
    /// 현재 문구에 적용된 Locale 코드를 반환합니다.
    /// </summary>
    string CurrentLocale { get; }

    /// <summary>
    /// Locale 변경 시 호출되는 이벤트.
    /// 인자: 변경된 localeCode
    /// </summary>
    event Action<string> OnLocaleChanged;
}

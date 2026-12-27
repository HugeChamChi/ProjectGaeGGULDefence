using System.Collections.Generic;

/// <summary>
/// 화면에 나오는 한국어를 직접 들고 있는 데이터. 그 한국어가 원문이고 번역만 Data.csv에 쓴다.
/// Tools/Localization/Import CSV가 빌드에 들어가는 에셋에서 이 목록을 모아 Data.csv의 원문 열을 채운다.
/// </summary>
public interface ILocalizedContent
{
    /// <summary>문구 키와 한국어 원문. 화면에 나오는 것만 넣는다.</summary>
    IEnumerable<(string Key, string Source)> LocalizedTexts { get; }
}

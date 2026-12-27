using UnityEngine;
using UnityEngine.Localization.Tables;

/// <summary>첫 화면부터 바로 읽는 한국어 표. Addressables를 기다리지 않으며, 번역이 비었을 때도 이 표를 쓴다.</summary>
public sealed class LocalizationBaseTables : ScriptableObject
{
    public const string ResourcePath = "Data/LocalizationBaseTables";
    public StringTable Common;
}

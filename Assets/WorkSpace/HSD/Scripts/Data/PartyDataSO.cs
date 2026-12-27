using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Serialization;

[CreateAssetMenu(fileName = "PartyData", menuName = "Game/PartyData")]
public class PartyDataSO : ScriptableObject
{
    [Tooltip("덱 이름의 문구 키 (Common.csv)")]
    [FormerlySerializedAs("partyName")] public string NameKey;
    public string DisplayName => L10n.Get(NameKey);
    public int DeckId;
    public bool IsUnlocked => isUnlock || (DeckId > 0 && Player.PlayerData.IsReady
        && Player.PlayerData.Data.RewardInventory.Count(RewardType.DeckUnlock, DeckId) > 0);
    public bool isUnlock = true;
    public List<UnitData> unitDataList;
    /// <summary>Draw normal summons uniformly from this authored roster instead of G01 character weights.</summary>
    public bool UseUniformSummonPool;

    [Header("족장 데이터")]
    /// <summary>Deck card pool and independent chief skill, separate from combat units.</summary>
    public ChieftainData Chieftain;

    [HideInInspector] // 이전 자산 이관용으로 보존. 런타임에서는 더 이상 합산하지 않는다.
    public List<LevelUpData> exclusiveLevelUpChoices;
}

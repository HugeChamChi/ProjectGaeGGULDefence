using UnityEngine;
using UnityEngine.Serialization;

public abstract class ProfileItemDataSO : ScriptableObject, IProfileItem
{
    public abstract ProfileItemType Type { get; }
    public int Id => id;
    public Sprite Sprite => sprite;
    public string Name => L10n.Get(nameKey);
    public string UnlockCondition => unlockDescription;
    public bool IsUnlocked => isUnlocked;

    [SerializeField] int id;
    [SerializeField] Sprite sprite;
    [Tooltip("이름의 문구 키 (Common.csv)")]
    [SerializeField, FormerlySerializedAs("key")] string nameKey;
    [SerializeField] string unlockDescription;
    [SerializeField] bool isUnlocked;

    public void Unlock() => isUnlocked = true;
}

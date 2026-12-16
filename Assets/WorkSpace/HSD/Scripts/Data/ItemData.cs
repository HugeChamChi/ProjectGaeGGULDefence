using UnityEngine;
using UnityEngine.Serialization;

[CreateAssetMenu(fileName = "ItemData", menuName = "Data/ItemData", order = 1)]
public class ItemData : ScriptableObject, IItemData
{
    [SerializeField] private int id;
    [Tooltip("이름의 문구 키 (Common.csv)")]
    [SerializeField, FormerlySerializedAs("itemName")] private string nameKey;
    [SerializeField] private Sprite icon;
    [SerializeField] private Rarity rarity;
    [SerializeField, TextArea] private string description;

    public int Id => id;
    public string Name => L10n.Get(nameKey);
    public Sprite Icon => icon;
    public Rarity Rarity => rarity;
    public string Description => description;
}

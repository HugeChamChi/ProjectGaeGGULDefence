using TMPro;
using UnityEngine;

/// <summary>프리팹·씬의 고정 문구에 키를 연결한다. 코드가 글자를 바꾸는 TMP에는 붙이지 않는다.</summary>
[RequireComponent(typeof(TMP_Text))]
public sealed class LocalizedText : MonoBehaviour
{
    [SerializeField] private string _key;

    private void OnEnable()
    {
        Apply(null);
        L10n.OnLocaleChanged += Apply;
    }

    private void OnDisable() => L10n.OnLocaleChanged -= Apply;

    /// <summary>같은 키를 꺼져 있는 다른 글자에도 붙인다. 켜질 때 적용된다.</summary>
    public void CopyTo(GameObject inactiveText) => inactiveText.AddComponent<LocalizedText>()._key = _key;

    private void Apply(string locale) => GetComponent<TMP_Text>().text = L10n.Get(_key);
}

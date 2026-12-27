using UnityEngine;
using UnityEngine.UI;
using HSD.UI.Upgrade;

/// <summary>Enchant 버튼을 누르면 강화창을 연다.</summary>
[RequireComponent(typeof(Button))]
public class EnchantButtonOpener : MonoBehaviour
{
    [VContainer.Inject] private UpgradePresenter _presenter;

    private void Awake() => GetComponent<Button>().onClick.AddListener(() => _presenter.Open());
}

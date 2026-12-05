using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using DG.Tweening;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>보상 획득 팝업: 프레임 안의 아이콘과 수량을 하나씩 튀어나오게 보여 준다. 창 모양은 확인 팝업과 같다.</summary>
public sealed class UI_Popup_Reward : UI_Base
{
    [SerializeField] private TMP_Text txt_Title;
    [SerializeField] private Button btn_Confirm;
    [SerializeField] private RectTransform slotRoot;
    [Tooltip("비활성 슬롯 원본. 자식 Icon(Image)과 Amount(TMP_Text)를 가진다.")]
    [SerializeField] private RectTransform slotTemplate;
    [SerializeField] private Sprite staminaIcon;

    private readonly List<RectTransform> _slots = new();
    private UniTaskCompletionSource _closed;

    public Sprite StaminaIcon => staminaIcon;

    protected override void Awake()
    {
        base.Awake();
        BindCloseButton(btn_Confirm, btn_BackgroundClose);
    }

    public UniTask ShowAsync(string title, IReadOnlyList<(Sprite Icon, string Amount)> rewards)
    {
        _closed?.TrySetResult();
        _closed = new UniTaskCompletionSource();
        txt_Title.text = title;
        foreach (var slot in _slots) Destroy(slot.gameObject);
        _slots.Clear();
        for (int i = 0; i < rewards.Count; i++)
        {
            var slot = Instantiate(slotTemplate, slotRoot, false);
            var icon = slot.Find("Icon").GetComponent<Image>();
            icon.sprite = rewards[i].Icon;
            icon.enabled = rewards[i].Icon != null;
            slot.Find("Amount").GetComponent<TMP_Text>().text = rewards[i].Amount;
            slot.gameObject.SetActive(true);
            slot.localScale = Vector3.zero;
            slot.DOScale(Vector3.one, 0.3f).SetEase(Ease.OutBack).SetDelay(0.15f + i * 0.08f).SetUpdate(true).SetLink(slot.gameObject);
            _slots.Add(slot);
        }
        Open();
        return _closed.Task;
    }

    public override async UniTask CloseAsync()
    {
        await base.CloseAsync();
        _closed?.TrySetResult();
    }
}

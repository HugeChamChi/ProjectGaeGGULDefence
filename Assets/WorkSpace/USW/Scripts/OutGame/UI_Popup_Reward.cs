using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using DG.Tweening;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 보상 획득 팝업: 화면 가로로 긴 띠가 Y 스케일로 펼쳐지는 동안 보상 슬롯이 겹쳐 튀어나온다.
/// 슬롯이 모두 나온 뒤 화면을 터치하면 닫힌다.
/// </summary>
public sealed class UI_Popup_Reward : UI_Base
{
    [SerializeField] private CanvasGroup dim;
    [SerializeField] private RectTransform band;
    [SerializeField] private TMP_Text txt_Title;
    [SerializeField] private RectTransform slotRoot;
    [Tooltip("비활성 슬롯 원본. 자식 Icon(Image)과 Amount(TMP_Text)를 가진다.")]
    [SerializeField] private RectTransform slotTemplate;
    [SerializeField] private TMP_Text txt_Hint;
    [SerializeField] private Sprite staminaIcon;

    private readonly List<RectTransform> _slots = new();
    private UniTaskCompletionSource _closed;
    private int _version; // ShowAsync마다 증가: 이전 열기·닫기 애니메이션이 새 팝업을 건드리지 않게 한다.

    public Sprite StaminaIcon => staminaIcon;

    public UniTask ShowAsync(string title, IReadOnlyList<(Sprite Icon, int Amount)> rewards)
    {
        _closed?.TrySetResult();
        _closed = new UniTaskCompletionSource();
        _version++;
        txt_Title.text = title;
        foreach (var slot in _slots) Destroy(slot.gameObject);
        _slots.Clear();
        foreach (var (icon, amount) in rewards)
        {
            var slot = Instantiate(slotTemplate, slotRoot, false);
            var image = slot.Find("Icon").GetComponent<Image>();
            image.sprite = icon;
            image.enabled = icon != null;
            slot.Find("Amount").GetComponent<TMP_Text>().text = amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            slot.gameObject.SetActive(true);
            _slots.Add(slot);
        }
        Open();
        return _closed.Task;
    }

    protected override async UniTask OpenAnimationAsync()
    {
        int version = _version;
        if (btn_BackgroundClose != null) { btn_BackgroundClose.gameObject.SetActive(true); btn_BackgroundClose.interactable = false; }
        DOTween.Kill(this);
        dim.alpha = 0f;
        band.localScale = new Vector3(1f, 0f, 1f);
        txt_Hint.alpha = 0f;
        foreach (var slot in _slots) slot.localScale = Vector3.zero;

        var sequence = DOTween.Sequence().SetUpdate(true).SetId(this).SetLink(gameObject);
        sequence.Append(dim.DOFade(1f, 0.15f));
        sequence.Join(band.DOScaleY(1f, 0.3f).SetEase(Ease.OutBack));
        // 띠가 펼쳐지는 동안 슬롯도 시작하고, 앞 슬롯이 커지는 중에 다음 슬롯이 겹쳐 시작한다.
        for (int i = 0; i < _slots.Count; i++)
            sequence.Insert(i * 0.07f, _slots[i].DOScale(Vector3.one, 0.22f).SetEase(Ease.OutBack));
        sequence.Append(txt_Hint.DOFade(1f, 0.2f));
        await sequence.AsyncWaitForCompletion();
        if (version == _version && btn_BackgroundClose != null) btn_BackgroundClose.interactable = true;
    }

    protected override async UniTask CloseAnimationAsync()
    {
        if (btn_BackgroundClose != null) btn_BackgroundClose.interactable = false;
        DOTween.Kill(this);
        var sequence = DOTween.Sequence().SetUpdate(true).SetId(this).SetLink(gameObject);
        sequence.Append(band.DOScaleY(0f, 0.15f).SetEase(Ease.InBack));
        sequence.Join(dim.DOFade(0f, 0.15f));
        sequence.Join(txt_Hint.DOFade(0f, 0.15f));
        await sequence.AsyncWaitForCompletion();
    }

    // 닫는 도중 새 보상이 열리면(_version 변경) 새 팝업을 끄거나 새 대기를 끝내지 않는다.
    public override async UniTask CloseAsync()
    {
        int version = _version;
        var closed = _closed;
        await CloseAnimationAsync();
        if (version != _version) return;
        if (btn_BackgroundClose != null) btn_BackgroundClose.gameObject.SetActive(false);
        gameObject.SetActive(false);
        OnClosed?.Invoke();
        closed?.TrySetResult();
    }
}

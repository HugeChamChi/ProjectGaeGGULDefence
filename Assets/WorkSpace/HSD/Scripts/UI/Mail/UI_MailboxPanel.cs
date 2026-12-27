using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>One scene-authored mailbox with inline mail. MailboxPresenter loads, claims and synchronizes it.</summary>
public class UI_MailboxPanel : UI_Base
{
    [SerializeField] private RectTransform _listContent;
    [SerializeField] private UI_MailItem _itemTemplate;
    [SerializeField] private TextMeshProUGUI _emptyText;
    [SerializeField] private TextMeshProUGUI _statusText;
    [SerializeField] private Button _receiveAllButton;
    private readonly List<UI_MailItem> _rows = new();
    private MailboxPresenter _presenter;

    /// <inheritdoc />
    protected override void Awake()
    {
        base.Awake();
        if (_itemTemplate != null) _itemTemplate.gameObject.SetActive(false);
        _presenter = new MailboxPresenter(this);
        _receiveAllButton?.onClick.AddListener(_presenter.ClaimAll);
    }
    /// <inheritdoc />
    public override async UniTask OpenAsync()
    {
        gameObject.SetActive(true);
        if (_listContent == null || _itemTemplate == null) { Debug.LogError("[Mailbox] Authored view is missing."); return; }
        await _presenter.OpenAsync();
    }
    /// <summary>여는 연출. 끝난 뒤 목록을 채운다.</summary>
    public UniTask PlayOpenAsync() => base.OpenAsync();
    /// <summary>Web-coupon entry uses the same unified mailbox.</summary>
    public UniTask OpenCouponAsync() => OpenAsync();
    /// <inheritdoc />
    public override async UniTask CloseAsync()
    { _presenter.Close(); await base.CloseAsync(); gameObject.SetActive(false); }
    private void OnDisable() => _presenter.Close();
    private void OnDestroy() => _receiveAllButton?.onClick.RemoveListener(_presenter.ClaimAll);
    private void OnApplicationFocus(bool focused) { if (focused) _presenter.ReloadOnReturn(); }
    private void OnApplicationPause(bool paused) { if (!paused) _presenter.ReloadOnReturn(); }
    private void Update() => _presenter.Tick();

    /// <summary>받은 우편을 줄마다 채우고 남는 줄은 숨긴다.</summary>
    public void ShowPosts(IReadOnlyList<Post> posts, string status, bool busy)
    {
        _statusText.text = status;
        _emptyText.gameObject.SetActive(posts.Count == 0);
        _emptyText.text = L10n.Get("mail_box_empty");
        for (int i = 0; i < posts.Count; i++)
        {
            if (i >= _rows.Count) _rows.Add(Instantiate(_itemTemplate, _listContent));
            var post = posts[i]; var row = _rows[i]; row.gameObject.SetActive(true);
            row.Bind(post, busy, () => _presenter.MarkRead(post), () => _presenter.Claim(post));
        }
        for (int i = posts.Count; i < _rows.Count; i++) _rows[i].gameObject.SetActive(false);
    }
    /// <summary>만료와 수령 가능 여부만 다시 쓴다.</summary>
    public void RefreshAvailability(bool busy)
    {
        foreach (var row in _rows) if (row.gameObject.activeSelf) row.RefreshAvailability(busy);
    }
    public void SetReceiveAllEnabled(bool enabled) => _receiveAllButton.interactable = enabled;
}

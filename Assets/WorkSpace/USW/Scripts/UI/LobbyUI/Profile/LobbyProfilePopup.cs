using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using DG.Tweening;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using VContainer;

/// <summary>Reference-style profile sheet, cosmetic preview and free nickname editor. LobbyProfilePresenter supplies values and runs every action.</summary>
public sealed class LobbyProfilePopup : UI_Base
{
    private const float MainHeight = 1000;
    private const float AppearanceHeight = 1440;
    [SerializeField] private RectTransform _panel;
    [SerializeField] private Button _close;
    [SerializeField] private Button _dim;
    [SerializeField] private GameObject _mainPage;
    [SerializeField] private GameObject _appearancePage;
    [SerializeField] private GameObject _nicknameOverlay;
    [SerializeField] private Button _portraitButton;
    [SerializeField] private Button _editName;
    [SerializeField] private Button _copyName;
    [SerializeField] private Button _copyUid;
    [SerializeField] private TMP_Text _nickname;
    [SerializeField] private TMP_Text _memberCode;
    [SerializeField] private TMP_Text _level;
    [SerializeField] private TMP_Text _experience;
    [SerializeField] private Image _experienceFill;
    [SerializeField] private TMP_Text _bestRound;
    [SerializeField] private TMP_Text _normalRecord;
    [SerializeField] private TMP_Text _message;
    [SerializeField] private Image _portrait;
    [SerializeField] private Image _frame;
    [SerializeField] private Image _previewPortrait;
    [SerializeField] private Image _previewFrame;
    [SerializeField] private TMP_Text _previewName;
    [SerializeField] private TMP_Text _selectionName;
    [SerializeField] private TMP_Text _appearanceMessage;
    [SerializeField] private Button _iconTab;
    [SerializeField] private Button _frameTab;
    [SerializeField] private Button _apply;
    [SerializeField] private ScrollRect _catalogScroll;
    [SerializeField] private ProfileCatalogSlot[] _slots;
    [SerializeField] private TMP_InputField _nameInput;
    [SerializeField] private TMP_Text _nameGuide;
    [SerializeField] private TMP_Text _nameMessage;
    [SerializeField] private Button _confirmName;
    [SerializeField] private Button _cancelName;

    private LobbyProfilePresenter _presenter;
    private Tween _motion;
    private int _motionVersion;

    /// <summary>Scene popup instances receive their scoped services through LobbyPopupHost.</summary>
    [Inject] public void Construct(ProfileNicknameService names, ProfilePopupConfig config)
    { _presenter = new LobbyProfilePresenter(this, config, names); }

    protected override void Awake()
    {
        base.Awake();
        _close.onClick.AddListener(Back);
        _dim.onClick.AddListener(Dismiss);
        _portraitButton.onClick.AddListener(_presenter.OpenAppearance);
        _editName.onClick.AddListener(_presenter.OpenNickname);
        _copyName.onClick.AddListener(_presenter.CopyName);
        _copyUid.onClick.AddListener(_presenter.CopyUid);
        _iconTab.onClick.AddListener(_presenter.ShowIcons);
        _frameTab.onClick.AddListener(_presenter.ShowFrames);
        _apply.onClick.AddListener(_presenter.Apply);
        _confirmName.onClick.AddListener(ConfirmName);
        _cancelName.onClick.AddListener(_presenter.CancelNickname);
    }

    /// <inheritdoc />
    public override async UniTask OpenAsync()
    {
        ShowMain(); _message.text = ""; _presenter.Open();
        _canvas.enabled = true;
        int version = ++_motionVersion; _motion?.Kill();
        _panel.localScale = Vector3.one * .88f;
        _motion = _panel.DOScale(1, .22f).SetEase(Ease.OutBack).SetUpdate(true);
        _presenter.LoadAsync().Forget();
        try { await _motion.ToUniTask(cancellationToken: this.GetCancellationTokenOnDestroy()); }
        catch (OperationCanceledException) { return; }
        if (version == _motionVersion) OnOpened?.Invoke();
    }

    /// <inheritdoc />
    public override async UniTask CloseAsync()
    {
        if (_presenter.IsBusy) return;
        int version = ++_motionVersion; _motion?.Kill();
        _motion = _panel.DOScale(.92f, .14f).SetEase(Ease.InCubic).SetUpdate(true);
        try { await _motion.ToUniTask(cancellationToken: this.GetCancellationTokenOnDestroy()); }
        catch (OperationCanceledException) { return; }
        if (version != _motionVersion) return;
        _canvas.enabled = false; _nicknameOverlay.SetActive(false); OnClosed?.Invoke();
    }

    /// <summary>Refreshes every display from the same real account snapshot.</summary>
    public void Render(PlayerData data, string memberCode, int? normalBest, Sprite portrait, Sprite frame)
    {
        _nickname.text = data == null ? "—" : string.IsNullOrEmpty(data.PlayerName) ? L10n.Get("profile_default_player") : data.PlayerName;
        _previewName.text = _nickname.text;
        _memberCode.text = string.IsNullOrEmpty(memberCode) ? "—" : memberCode;
        _level.text = data == null ? "—" : data.PlayerLevel.ToString();
        _experience.text = data == null ? "— / —" : data.MaxExp <= 0 ? L10n.Get("ui_max") : $"{data.PlayerExp:N0} / {data.MaxExp:N0}";
        _experienceFill.fillAmount = data == null ? 0 : data.MaxExp <= 0 ? 1 : Mathf.Clamp01((float)data.PlayerExp / data.MaxExp);
        _bestRound.text = normalBest.HasValue ? normalBest.Value.ToString("N0") : "—";
        _normalRecord.text = _bestRound.text;
        SetImage(_portrait, portrait);
        SetImage(_frame, frame);
    }
    public string ShownNickname => _nickname.text;
    public bool IsAppearanceOpen => _appearancePage.activeSelf;
    private static void SetImage(Image image, Sprite sprite) { image.sprite = sprite; image.enabled = sprite != null; }
    private void Back() { if (_presenter.IsBusy) return; if (_appearancePage.activeSelf) ShowMain(); else Dismiss(); }
    private void Dismiss() { if (!_presenter.IsBusy) Close(); }
    private void ShowMain()
    { _mainPage.SetActive(true); _appearancePage.SetActive(false); _nicknameOverlay.SetActive(false); SetHeight(MainHeight); }
    private void SetHeight(float height) => _panel.sizeDelta = new Vector2(_panel.sizeDelta.x, height);
    public void ShowMessage(string message) => _message.text = message;
    public void ShowAppearance()
    {
        _mainPage.SetActive(false); _appearancePage.SetActive(true);
        _appearanceMessage.text = ""; SetHeight(AppearanceHeight);
    }
    public void ShowAppearanceMessage(string message) => _appearanceMessage.text = message;
    public void ShowSelectionName(string itemName) => _selectionName.text = itemName;
    public void SetApplyEnabled(bool enabled) => _apply.interactable = enabled;
    public void ShowPreview(Sprite portrait, Sprite frame) { SetImage(_previewPortrait, portrait); SetImage(_previewFrame, frame); }
    public void ResetScroll() { _catalogScroll.StopMovement(); _catalogScroll.verticalNormalizedPosition = 1; }
    /// <summary>고르는 칸을 채운다. 남는 칸은 빈 자리로 둔다.</summary>
    public void RenderCatalog(bool frames, IReadOnlyList<IProfileItem> items, int selected, int equipped)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            var item = i < items.Count ? items[i] : null;
            _slots[i].Render(item, _presenter.Artwork(item), _presenter.IsOwned(item), item != null && item.Id == selected,
                item != null && item.Id == equipped, _presenter.Select);
        }
        _iconTab.image.color = frames ? LobbyUtilityVisuals.Card : LobbyUtilityVisuals.CardFeatured;
        _frameTab.image.color = !frames ? LobbyUtilityVisuals.Card : LobbyUtilityVisuals.CardFeatured;
    }
    public void ShowNicknameEditor(string nickname, string guide)
    {
        _nameInput.SetTextWithoutNotify(nickname);
        _nameGuide.text = guide; _nameMessage.text = ""; _nicknameOverlay.SetActive(true);
        _nameInput.Select(); _nameInput.ActivateInputField();
    }
    public void CloseNicknameEditor() => _nicknameOverlay.SetActive(false);
    public void ShowNicknameMessage(string message) => _nameMessage.text = message;
    public void SetNicknameInputEnabled(bool enabled)
    { _confirmName.interactable = enabled; _cancelName.interactable = enabled; _nameInput.interactable = enabled; }
    private void ConfirmName() => _presenter.ChangeNickname(_nameInput.text);
    private void OnDestroy()
    {
        _motion?.Kill(); _presenter.Dispose();
        _close.onClick.RemoveListener(Back); _dim.onClick.RemoveListener(Dismiss);
        _portraitButton.onClick.RemoveListener(_presenter.OpenAppearance); _editName.onClick.RemoveListener(_presenter.OpenNickname);
        _copyName.onClick.RemoveListener(_presenter.CopyName); _copyUid.onClick.RemoveListener(_presenter.CopyUid);
        _iconTab.onClick.RemoveListener(_presenter.ShowIcons); _frameTab.onClick.RemoveListener(_presenter.ShowFrames); _apply.onClick.RemoveListener(_presenter.Apply);
        _confirmName.onClick.RemoveListener(ConfirmName); _cancelName.onClick.RemoveListener(_presenter.CancelNickname);
    }
}

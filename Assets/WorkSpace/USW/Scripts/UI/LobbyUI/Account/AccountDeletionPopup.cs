using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using VContainer;

/// <summary>Explicit account deletion confirmation, separate from the account information popup.</summary>
public sealed class AccountDeletionPopup : UI_Base
{
    [Inject] private AccountDeletionService _service;
    [SerializeField] private Button _confirm;
    [SerializeField] private TMP_Text _confirmLabel;
    [SerializeField] private TMP_Text _message;
    private string _owner;
    private bool _waiting;
    protected override void Awake() { base.Awake(); _confirm.onClick.AddListener(Confirm); }
    /// <inheritdoc />
    public override void Open()
    {
        _owner = _service.Owner;
        _message.text = L10n.Get("account_delete_confirm");
        Refresh(); base.Open();
    }
    /// <inheritdoc />
    public override UniTask CloseAsync() => _waiting || _service.IsBusy || _service.IsDeleted ? UniTask.CompletedTask : base.CloseAsync();
    private void Confirm()
    {
        if (_service.IsDeleted) { Application.Quit(); return; }
        if (_waiting || _service.IsBusy) return;
        DeleteAsync().Forget();
    }
    private async UniTaskVoid DeleteAsync()
    {
        _waiting = true; Refresh(); _message.text = L10n.Get("account_delete_requesting");
        try { _message.text = await _service.DeleteAsync(_owner, this.GetCancellationTokenOnDestroy()); }
        finally { _waiting = false; if (this != null) Refresh(); }
    }
    private void Update()
    {
        // A late server response still completes cleanup even after the UI's wait timed out.
        if (_service.IsDeleted && _confirmLabel.text != L10n.Get("account_btn_quit"))
        { _message.text = L10n.Get("account_delete_restart"); Refresh(); }
        else if (!_waiting && _confirm.interactable == _service.IsBusy) Refresh();
    }
    private void Refresh()
    {
        bool blocked = _waiting || _service.IsBusy;
        _confirm.interactable = !blocked;
        _confirmLabel.text = _service.IsDeleted ? L10n.Get("account_btn_quit") : L10n.Get("account_btn_delete");
        if (btn_Close != null) btn_Close.interactable = !blocked && !_service.IsDeleted;
        if (btn_BackgroundClose != null) btn_BackgroundClose.interactable = !blocked && !_service.IsDeleted;
    }
    private void OnDestroy() { _confirm.onClick.RemoveListener(Confirm); }
}

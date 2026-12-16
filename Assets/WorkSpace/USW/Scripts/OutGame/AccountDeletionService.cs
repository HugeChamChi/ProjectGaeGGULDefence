using System;
using System.Threading;
using Cysharp.Threading.Tasks;

/// <summary>Owns withdrawal independently of popup lifetime; duplicate taps share one request.</summary>
public sealed class AccountDeletionService
{
    private readonly AccountDeletionGateway _gateway;
    private UniTaskCompletionSource<bool> _operation;
    /// <summary>True while a submitted request has not returned.</summary>
    public bool IsBusy => _operation != null;
    /// <summary>True after this service receives confirmed withdrawal success.</summary>
    public bool IsDeleted { get; private set; }
    /// <summary>Current account used to bind a confirmation to its owner.</summary>
    public string Owner => _gateway.Owner;
    /// <summary>Creates the service with its backend boundary.</summary>
    public AccountDeletionService(AccountDeletionGateway gateway) { _gateway = gateway; }
    /// <summary>Submits only for the account displayed on the confirmation. Cancellation never cancels server cleanup.</summary>
    public async UniTask<string> DeleteAsync(string confirmedOwner, CancellationToken token)
    {
        if (IsDeleted) return L10n.Get("account_delete_accepted");
        if (!_gateway.CanWithdraw) return L10n.Get("account_delete_android_only");
        if (string.IsNullOrEmpty(confirmedOwner) || confirmedOwner != _gateway.Owner || !_gateway.LoggedIn)
            return L10n.Get("account_delete_changed");
        var operation = _operation;
        if (operation == null)
        {
            operation = _operation = new UniTaskCompletionSource<bool>();
            var pending = operation;
            try
            {
                _gateway.Withdraw(success =>
                {
                    // Backend may clear the owner on successful withdrawal; a different nonempty owner is never cleared.
                    bool sameOwner = string.IsNullOrEmpty(_gateway.Owner) || _gateway.Owner == confirmedOwner;
                    if (success && sameOwner)
                    {
                        IsDeleted = true;
                        try { _gateway.ClearConfirmedSession(); }
                        catch (Exception error) { UnityEngine.Debug.LogException(error); }
                    }
                    pending.TrySetResult(success && sameOwner);
                    if (ReferenceEquals(_operation, pending)) _operation = null;
                });
            }
            catch (Exception) { _operation = null; pending.TrySetResult(false); }
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(20), DelayType.Realtime);
        try
        {
            bool success = await operation.Task.AttachExternalCancellation(timeout.Token);
            return success ? L10n.Get("account_delete_done")
                : L10n.Get("account_delete_unconfirmed");
        }
        catch (OperationCanceledException)
        {
            return L10n.Get("account_delete_waiting");
        }
    }
}

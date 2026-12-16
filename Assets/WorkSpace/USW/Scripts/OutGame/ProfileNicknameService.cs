using System;
using System.Globalization;
using System.Threading;
using Cysharp.Threading.Tasks;

/// <summary>Free nickname changes; validates input and serializes requests per popup scope.</summary>
public sealed class ProfileNicknameService
{
    private const int RequestTimeoutSeconds = 15;
    private readonly ProfileNicknameGateway _gateway;
    private readonly ProfilePopupConfig _config;
    private bool _busy;
    /// <summary>Uses an explicit account boundary and authored rules.</summary>
    public ProfileNicknameService(ProfileNicknameGateway gateway, ProfilePopupConfig config)
    { _gateway = gateway; _config = config; }
    /// <summary>True while either the caller or a timed-out SDK mutation is still running.</summary>
    public bool IsBusy => _busy || _gateway.IsChanging;
    /// <summary>Displayed input guidance, with no currency cost.</summary>
    public string Guide => L10n.GetFormatted("nickname_guide", _config.MinimumNicknameLength, _config.MaximumNicknameLength);

    /// <summary>Returns an empty string for valid names; preserves intentional internal spaces.</summary>
    public string Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim()) return L10n.Get("nickname_no_blank");
        foreach (char value in name) if (char.IsControl(value)) return L10n.Get("nickname_bad_character");
        int length = new StringInfo(name).LengthInTextElements;
        return length < _config.MinimumNicknameLength || length > _config.MaximumNicknameLength ? Guide : "";
    }

    /// <summary>Confirms the backend result before reporting success; rejects duplicate submissions.</summary>
    public async UniTask<string> ChangeAsync(string name, CancellationToken token)
    {
        if (IsBusy) return L10n.Get("nickname_busy");
        string invalid = Validate(name); if (invalid.Length > 0) return invalid;
        if (!_gateway.IsReady) return L10n.Get("nickname_need_account");
        if (name == _gateway.Nickname) return L10n.Get("nickname_same");
        token.ThrowIfCancellationRequested();
        _busy = true; string owner = _gateway.Owner;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(RequestTimeoutSeconds), DelayType.Realtime);
        try
        {
            int status = await _gateway.ChangeAsync(name, timeout.Token);
            if (owner != _gateway.Owner) return L10n.Get("nickname_account_changed");
            if (status >= 200 && status < 300)
            {
                bool saved = await _gateway.SaveAsync();
                if (owner != _gateway.Owner) return L10n.Get("nickname_account_changed");
                return saved ? L10n.Get("nickname_changed") : L10n.Get("nickname_changed_save_pending");
            }
            return status == 409 ? L10n.Get("nickname_taken") : status == 400 ? L10n.Get("nickname_not_allowed") : L10n.Get("nickname_failed");
        }
        catch (OperationCanceledException) { return L10n.Get("nickname_checking"); }
        catch (Exception) { return L10n.Get("nickname_unknown"); }
        finally { _busy = false; }
    }

    /// <summary>Loads the authoritative nickname without a mutation.</summary>
    public async UniTask RefreshAsync(CancellationToken token)
    {
        if (IsBusy) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(RequestTimeoutSeconds), DelayType.Realtime);
        try { await _gateway.RefreshAsync(timeout.Token); }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }
}

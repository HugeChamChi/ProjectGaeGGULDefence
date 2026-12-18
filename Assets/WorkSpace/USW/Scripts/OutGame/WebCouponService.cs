using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;

/// <summary>UID-bound web coupon launch and return flow. Registration and mail dispatch belong to BACKND.</summary>
public sealed class WebCouponService
{
    private readonly WebCouponConfig _config;
    private readonly WebCouponGateway _gateway;
    private string _openedOwner, _openedUid;
    private float _lastLaunch = float.NegativeInfinity;
    private bool _awaitingReturn, _refreshing, _checkingRegistration;
    private const float LaunchCooldownSeconds = 2;
    /// <summary>Creates the app service from authored configuration and platform boundary.</summary>
    public WebCouponService(WebCouponConfig config, WebCouponGateway gateway) { _config = config; _gateway = gateway; }
    /// <summary>Current public account code.</summary>
    public string Uid => IsAuthenticated ? _gateway.Uid : "";
    /// <summary>Current account display name.</summary>
    public string Nickname => IsAuthenticated ? _gateway.Nickname : "";
    /// <summary>Prevents opening under a stale or missing account.</summary>
    public bool IsAuthenticated => _gateway.LoggedIn && !string.IsNullOrEmpty(_gateway.Owner) && !string.IsNullOrEmpty(_gateway.Uid);
    /// <summary>True while a pending-mail refresh is in progress.</summary>
    public bool IsBusy => _refreshing || _checkingRegistration || _gateway.MailBusy;

    /// <summary>Validates the official page URL and replaces any previous UID, preserving language.</summary>
    public static bool TryBuildUrl(string pageUrl, string uid, out string url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(uid)) return false;
        try
        {
            if (!Uri.TryCreate(pageUrl?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || !string.Equals(uri.Host, "storage.thebackend.io", StringComparison.OrdinalIgnoreCase)
                || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) || !uri.AbsolutePath.EndsWith("/coupon.html", StringComparison.Ordinal)
                || !string.IsNullOrEmpty(uri.Fragment)) return false;
            var query = new List<string>();
            foreach (string pair in uri.Query.TrimStart('?').Split('&'))
            {
                if (string.IsNullOrEmpty(pair)) continue;
                string key = Uri.UnescapeDataString(pair.Split('=')[0]);
                if (!string.Equals(key, "uid", StringComparison.OrdinalIgnoreCase)) query.Add(pair);
            }
            query.Add("uid=" + Uri.EscapeDataString(uid));
            url = new UriBuilder(uri) { Query = string.Join("&", query) }.Uri.AbsoluteUri;
            return true;
        }
        catch (Exception) { return false; }
    }
    /// <summary>Opens the browser exactly once per tap interval; never submits a coupon or reports success.</summary>
    public bool TryOpen(out string message)
    {
        if (EconomyGateway.Enabled) { message = L10n.Get("webcoupon_check_first"); return false; }
        return TryOpenCore(out message);
    }

    public async UniTask<string> OpenAsync(CancellationToken token)
    {
        if (!EconomyGateway.Enabled)
        {
            TryOpen(out string legacyMessage);
            return legacyMessage;
        }
        if (!IsAuthenticated) return L10n.Get("webcoupon_need_login");
        if (IsBusy) return L10n.Get("webcoupon_mail_busy");
        if (_gateway.Now - _lastLaunch < LaunchCooldownSeconds) return L10n.Get("webcoupon_opening");
        string owner = _gateway.Owner, uid = _gateway.Uid;
        _checkingRegistration = true;
        try
        {
            string status = await _gateway.CheckRegistrationAsync().AttachExternalCancellation(token);
            if (!IsAuthenticated || owner != _gateway.Owner || uid != _gateway.Uid)
                return L10n.Get("webcoupon_account_changed");
            if (status is "coupon_disabled" or "coupon_not_configured") return L10n.Get("coupon_preparing");
            if (status != "ready") return L10n.Get("webcoupon_status_failed");
            TryOpenCore(out string message);
            return message;
        }
        catch (OperationCanceledException) { return null; }
        finally { _checkingRegistration = false; }
    }

    private bool TryOpenCore(out string message)
    {
        if (!IsAuthenticated) { message = L10n.Get("webcoupon_need_login"); return false; }
        if (_gateway.Now - _lastLaunch < LaunchCooldownSeconds) { message = L10n.Get("webcoupon_opening"); return false; }
        if (_config == null || !TryBuildUrl(_config.PageUrl, _gateway.Uid, out string url))
        { message = L10n.Get("webcoupon_page_preparing"); return false; }
        string owner = _gateway.Owner, uid = _gateway.Uid;
        try { _gateway.OpenUrl(url); }
        catch (Exception) { message = L10n.Get("webcoupon_browser_failed"); return false; }
        _lastLaunch = _gateway.Now; _openedOwner = owner; _openedUid = uid; _awaitingReturn = true;
        message = L10n.Get("webcoupon_check_web");
        return true;
    }
    /// <summary>Refreshes on browser return only for the account that opened the page; duplicate focus/pause events coalesce.</summary>
    public async UniTask<string> ReturnAsync(CancellationToken token)
    {
        if (!_awaitingReturn) return null;
        if (!IsAuthenticated || _openedOwner != _gateway.Owner || _openedUid != _gateway.Uid)
        { _awaitingReturn = false; return L10n.Get("webcoupon_account_changed"); }
        if (IsBusy) return L10n.Get("webcoupon_mail_busy");
        _awaitingReturn = false;
        return await RefreshAsync(token);
    }
    /// <summary>Loads pending mail and recovers previously captured legacy receipts; never submits a coupon.</summary>
    public async UniTask<string> RefreshAsync(CancellationToken token)
    {
        if (!IsAuthenticated) return L10n.Get("webcoupon_mail_need_login");
        if (IsBusy) return L10n.Get("webcoupon_mail_busy_retry");
        _refreshing = true; string owner = _gateway.Owner;
        try
        {
            string legacy = await _gateway.RecoverLegacyAsync().AttachExternalCancellation(token);
            if (owner != _gateway.Owner || !IsAuthenticated) return L10n.Get("webcoupon_mail_changed");
            await _gateway.ReloadMailAsync().AttachExternalCancellation(token);
            if (owner != _gateway.Owner || !IsAuthenticated) return L10n.Get("webcoupon_mail_changed");
            string status = string.IsNullOrEmpty(_gateway.MailStatus) ? L10n.Get("webcoupon_mail_checked") : _gateway.MailStatus;
            return string.IsNullOrEmpty(legacy) ? status : L10n.GetFormatted("webcoupon_previous", legacy, status);
        }
        catch (OperationCanceledException) { return L10n.Get("webcoupon_mail_stopped"); }
        catch (Exception) { return L10n.Get("webcoupon_mail_failed"); }
        finally { _refreshing = false; }
    }
}

using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>Coupon request/result journal and account receipt persistence; the backend validates the code.</summary>
public sealed class CouponManager
{
    [VContainer.Inject] private BackendSession _session;
    private bool _busy;
    private const string JournalPrefix = "Coupon.Pending.v1.";
    /// <summary>Current request status.</summary>
    public bool IsBusy => _busy;
    /// <summary>Compatibility callback boundary for existing callers.</summary>
    public void UseCoupon(string code, Action<bool, string> callback = null) => UseWithCallbackAsync(code, callback).Forget();
    private async UniTaskVoid UseWithCallbackAsync(string code, Action<bool, string> callback)
    { var result = await RedeemAsync(code); callback?.Invoke(result.Success, result.Message); }

    /// <summary>Validates input, prevents overlapping requests and confirms reward saving before reporting completion.</summary>
    public async UniTask<(bool Success, string Message)> RedeemAsync(string code)
    {
        if (EconomyGateway.Enabled) return (false, L10n.Get("coupon_preparing"));
        code = code?.Trim();
        if (string.IsNullOrEmpty(code)) return (false, L10n.Get("coupon_enter_code"));
        if (code.Length > 256 || ContainsControl(code)) return (false, L10n.Get("coupon_bad_code"));
        if (_busy) return (false, L10n.Get("coupon_busy"));
        if (_session?.IsLoggedIn() != true || !Player.PlayerData.IsReady) return (false, L10n.Get("coupon_need_login"));
        _busy = true;
        string owner = Backend.UserInDate;
        string key = JournalPrefix + owner;
        try
        {
            if (SignedPrefs.HasKey(key)) return await RecoverAsync(owner, key);
            if (Player.PlayerData.Data.CouponHistory?.Exists(item => item.CodeFingerprint == Fingerprint(code)) == true)
                return (false, L10n.Get("coupon_already_used"));
            if (!await Player.PlayerData.TrySaveAsync()) return (false, L10n.Get("coupon_save_first"));
            if (Backend.UserInDate != owner) return (false, L10n.Get("account_changed"));
            var journal = new CouponRedemptionJournal { Fingerprint = Fingerprint(code) };
            Persist(key, journal);
            using var timeout = new CancellationTokenSource();
            using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(15), DelayType.Realtime);
            var completion = new UniTaskCompletionSource<BackendReturnObject>();
            Backend.Coupon.UseCoupon(code, response =>
            {
                // Persist even if the waiting UI timed out or the user switched accounts.
                if (response.IsSuccess()) { journal.Response = response.GetReturnValuetoJSON().ToJson(); Persist(key, journal); }
                else if (response.StatusCode >= 400 && response.StatusCode < 500 && response.StatusCode != 408 && response.StatusCode != 429)
                { SignedPrefs.DeleteKey(key); PlayerPrefs.Save(); }
                completion.TrySetResult(response);
            });
            var response = await completion.Task.AttachExternalCancellation(timeout.Token);
            if (Backend.UserInDate != owner) return (false, L10n.Get("coupon_changed_account"));
            if (!response.IsSuccess()) return (false, FailureMessage(response.StatusCode, response.GetMessage()));
            return await RecoverAsync(owner, key);
        }
        catch (Exception error)
        { Debug.LogWarning("[Coupon] " + error.GetType().Name); return (false, L10n.Get("coupon_result_unknown")); }
        finally { _busy = false; }
    }
    /// <summary>Replays a captured response only; never submits the coupon again.</summary>
    public async UniTask<(bool Success, string Message)> RecoverPendingAsync()
    {
        if (EconomyGateway.Enabled) return (false, "");
        if (_busy || !Player.PlayerData.IsReady) return (false, L10n.Get("coupon_account_loading"));
        string owner = Backend.UserInDate;
        string key = JournalPrefix + owner;
        if (!SignedPrefs.HasKey(key)) return (true, "");
        _busy = true;
        try { return await RecoverAsync(owner, key); }
        catch (Exception) { return (false, L10n.Get("coupon_stored_check")); }
        finally { _busy = false; }
    }
    private static async UniTask<(bool Success, string Message)> RecoverAsync(string owner, string key)
    {
        var journal = JsonUtility.FromJson<CouponRedemptionJournal>(SignedPrefs.GetString(key));
        if (journal == null || string.IsNullOrEmpty(journal.Response)) return (false, L10n.Get("coupon_result_check"));
        if (!CouponRewardParser.TryParse(journal.Response, out var receipt, out string error)) return (false, L10n.GetFormatted("coupon_response_kept", error));
        receipt.CodeFingerprint = journal.Fingerprint;
        if (Backend.UserInDate != owner || !Player.PlayerData.TryApplyCoupon(receipt)) return (false, L10n.Get("coupon_reward_held"));
        if (!await Player.PlayerData.TrySaveAsync()) return (false, L10n.Get("coupon_reward_save_pending"));
        if (Backend.UserInDate != owner) return (false, L10n.Get("coupon_original_account"));
        SignedPrefs.DeleteKey(key); PlayerPrefs.Save();
        return (true, L10n.GetFormatted("coupon_reward_done", receipt.Gold, receipt.Diamond, receipt.Stamina));
    }
    /// <summary>Backend 404 combines expiry/invalid/used cases; do not invent a more precise reason.</summary>
    public static string FailureMessage(int status, string message)
    {
        if (status == 404 && message != null && message.Contains("이미 사용하신")) return L10n.Get("coupon_already_used");
        if (status == 404 && message != null && message.Contains("전부 사용")) return L10n.Get("coupon_sold_out");
        return status switch
        {
            400 => L10n.Get("coupon_status_bad_input"),
            401 or 403 => L10n.Get("coupon_status_forbidden"),
            404 => L10n.Get("coupon_status_unavailable"),
            409 => L10n.Get("coupon_status_duplicate"),
            429 => L10n.Get("coupon_status_too_many"),
            _ => L10n.Get("coupon_status_unknown")
        };
    }
    private static bool ContainsControl(string code) { foreach (char c in code) if (char.IsControl(c)) return true; return false; }
    private static string Fingerprint(string code) { using var hash = SHA256.Create(); return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(code))).Replace("-", ""); }
    private static void Persist(string key, CouponRedemptionJournal journal) { SignedPrefs.SetString(key, JsonUtility.ToJson(journal)); PlayerPrefs.Save(); }
}

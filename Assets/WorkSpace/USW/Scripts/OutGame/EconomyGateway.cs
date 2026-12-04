using System;
using System.Globalization;
using BackEnd;
using Cysharp.Threading.Tasks;
using GaeGGUL.IAP;
using Newtonsoft.Json.Linq;
using UnityEngine;

internal static class EconomyGateway
{
// GGD_SERVER_ECONOMY는 서버 경제 빌드 메뉴만 지정한다. 차트·펑션 환경은 빌드 종류(DEV/LIVE)를 따른다.
#if GGD_SERVER_ECONOMY && UNITY_ANDROID && !UNITY_EDITOR
    internal static readonly bool Enabled = true;
#else
    internal static readonly bool Enabled = false;
#endif

    [Serializable]
    private sealed class PendingExchange
    {
        public int OfferId;
        public string Day;
        public string Quote;
        public string RequestId;
    }

    internal static string Quote(int id, string section, CurrencyType cost, int price, CurrencyType reward, int amount, int limit) =>
        string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}:{4}:{5}:{6}", id, section, cost, price, reward, amount, limit);

    internal static async UniTask<JArray> LoadAdminMailAsync(PlayerDataController balances)
    {
        int generation = balances.SessionGeneration;
        var result = await DiamondPurchaseService.InvokeServerAsync(Request("mail_list"));
        return (string)result?["status"] == "ready" && balances.ApplyEconomySnapshot(generation, result["snapshot"] as JObject)
            ? result["posts"] as JArray : null;
    }

    internal static async UniTask<string> ClaimAdminMailAsync(PlayerDataController balances, string postId)
    {
        int generation = balances.SessionGeneration;
        var request = Request("mail_claim");
        request.Add("postType", "Admin");
        request.Add("postId", postId);
        request.Add("requestId", DiamondPurchaseService.AccountHash("mail_claim:" + Backend.UserInDate + ":" + postId).Substring(0, 32));
        var result = await DiamondPurchaseService.InvokeServerAsync(request);
        if (!balances.OwnsSession(generation)) return "retry";
        string status = (string)result?["status"];
        if (status != "committed") return status ?? "retry";
        return balances.ApplyEconomySnapshot(generation, result["snapshot"] as JObject)
            ? (string)result["mailOutcome"] ?? "retry" : "retry";
    }

    internal static async UniTask RefreshAsync(PlayerDataController balances)
    {
        if (!Enabled || !Backend.IsLogin) return;
        int generation = balances.SessionGeneration;
        string owner = Backend.UserInDate;
        string key = PendingKey(owner);
        if (SignedPrefs.HasKey(key))
        {
            var pending = ReadPending(key);
            if (pending != null) await SubmitAsync(balances, generation, key, pending);
        }
        if (!balances.OwnsSession(generation)) return;
        await RefreshAttendanceAsync(balances);
        if (balances.OwnsSession(generation)) await ResearchUpgradeQueue.FlushAsync(balances);
    }

    internal static async UniTask<bool> RefreshAttendanceAsync(PlayerDataController balances)
    {
        int generation = balances.SessionGeneration;
        var response = await DiamondPurchaseService.InvokeServerAsync(Request("economy_snapshot"));
        if ((string)response?["status"] != "ready"
            || !balances.ApplyEconomySnapshot(generation, response["snapshot"] as JObject)) return false;
        return balances.ApplyAttendanceRewards(generation, response["attendanceRewards"] as JArray);
    }

    internal static async UniTask<string> ClaimAttendanceAsync(PlayerDataController balances, int claimNumber)
    {
        int generation = balances.SessionGeneration;
        var request = Request("attendance_claim");
        request.Add("claimNumber", claimNumber);
        string target = claimNumber.ToString(CultureInfo.InvariantCulture);
        request.Add("requestId", DiamondPurchaseService.AccountHash("attendance_claim:" + Backend.UserInDate + ":" + target).Substring(0, 32));
        var result = await DiamondPurchaseService.InvokeServerAsync(request);
        if (!balances.OwnsSession(generation)) return "retry";
        string status = (string)result?["status"];
        return status == "committed" && !balances.ApplyEconomySnapshot(generation, result["snapshot"] as JObject)
            ? "retry" : status ?? "retry";
    }

    internal static async UniTask<string> BuyShopAsync(PlayerDataController balances, int offerId, string quote, string day)
    {
        if (!Enabled || !Backend.IsLogin || !balances.HasEconomySnapshot) return "account_not_ready";
        if (offerId <= 0 || string.IsNullOrEmpty(quote)) return "invalid_request";
        int generation = balances.SessionGeneration;
        string key = PendingKey(Backend.UserInDate);
        if (SignedPrefs.HasKey(key))
        {
            var pending = ReadPending(key);
            if (pending == null) return "retry";
            bool same = pending.OfferId == offerId && pending.Quote == quote && pending.Day == day;
            string outcome = await SubmitAsync(balances, generation, key, pending);
            if (same || outcome == "offer_changed") return outcome;
            return SignedPrefs.HasKey(key) ? "previous_purchase_pending" : "previous_purchase_checked";
        }
        var pendingRequest = new PendingExchange { OfferId = offerId, Day = day, Quote = quote, RequestId = Guid.NewGuid().ToString("N") };
        SignedPrefs.SetString(key, JsonUtility.ToJson(pendingRequest));
        PlayerPrefs.Save();
        return await SubmitAsync(balances, generation, key, pendingRequest);
    }

    private static async UniTask<string> SubmitAsync(PlayerDataController balances, int generation, string key, PendingExchange pending)
    {
        var request = Request(string.IsNullOrEmpty(pending.Day) ? "buy_exchange" : "buy_daily");
        request.Add("offerId", pending.OfferId);
        if (!string.IsNullOrEmpty(pending.Day)) request.Add("day", pending.Day);
        request.Add("quote", pending.Quote);
        request.Add("requestId", pending.RequestId);
        var response = await DiamondPurchaseService.InvokeServerAsync(request);
        if (!balances.OwnsSession(generation)) return "retry";
        string status = (string)response?["status"];
        if (status == "committed" && !balances.ApplyEconomySnapshot(generation, response["snapshot"] as JObject))
            return "retry";
        if ((status is "committed" or "offer_changed" or "insufficient_balance" or "operation_conflict"
            or "economy_limit" or "inventory_limit" or "purchase_history_limit" or "invalid_request" or "purchase_limit") && SignedPrefs.HasKey(key)
            && ReadPending(key)?.RequestId == pending.RequestId)
        {
            SignedPrefs.DeleteKey(key);
            PlayerPrefs.Save();
            if (status == "offer_changed") Table.Shop.Catalog.Invalidate();
        }
        return status ?? "retry";
    }

    internal static Param Request(string operation)
    {
        var request = new Param();
        request.Add("operation", operation);
        request.Add("economyVersion", 1);
        return request;
    }

    private static PendingExchange ReadPending(string key)
    {
        try
        {
            var pending = JsonUtility.FromJson<PendingExchange>(SignedPrefs.GetString(key));
            return pending != null && pending.OfferId > 0 && !string.IsNullOrEmpty(pending.Quote)
                && Guid.TryParseExact(pending.RequestId, "N", out _) ? pending : null;
        }
        catch (ArgumentException) { return null; }
    }

    private static string PendingKey(string owner) => "GGD.Economy.Exchange." + DiamondPurchaseService.AccountHash(owner);
}

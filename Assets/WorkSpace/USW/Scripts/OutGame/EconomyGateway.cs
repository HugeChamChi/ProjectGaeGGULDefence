using System;
using System.Globalization;
using BackEnd;
using Cysharp.Threading.Tasks;
using GaeGGUL.IAP;
using Newtonsoft.Json.Linq;
using UnityEngine;

internal static class EconomyGateway
{
#if GGD_SERVER_ECONOMY && INTERNAL_TEST_BUILD && UNITY_ANDROID && !UNITY_EDITOR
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
        var request = Request("economy_snapshot");
        var result = await DiamondPurchaseService.InvokeServerAsync(request);
        if ((string)result?["status"] == "ready") balances.ApplyEconomySnapshot(generation, result["snapshot"] as JObject);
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
            return same ? outcome : "previous_purchase_checked";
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
        }
        return status ?? "retry";
    }

    private static Param Request(string operation)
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

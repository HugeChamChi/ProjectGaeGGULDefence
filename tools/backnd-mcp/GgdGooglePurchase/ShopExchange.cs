using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using BackEnd;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal static class ShopExchange
{
    internal sealed record PackageOffer(string Period, int Limit, BFunc.Payout Payout)
    {
        internal string PeriodKey(DateTimeOffset purchaseTime)
        {
            if (Period == "Account") return "account";
            DateTime day = purchaseTime.UtcDateTime.AddHours(4).Date;
            return day.AddDays(-((int)day.DayOfWeek + 6) % 7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    internal static string PackageCountKey(string productId, string period) => $"{productId}:{period}";

    internal sealed record Offer(int Id, string Section, int Price, int Amount, string Cost, string Reward, int Limit)
    {
        internal string Quote => string.Create(CultureInfo.InvariantCulture, $"{Id}:{Section}:{Cost}:{Price}:{Reward}:{Amount}:{Limit}");
    }

    /// <summary>환경별 상점 차트 이름. LIVE는 LIVE_ 차트만 읽는다.</summary>
    internal static (string Daily, string Catalog) ChartNames(string environment) =>
        environment == "LIVE" ? ("LIVE_ShopDailyList", "LIVE_ShopCatalog") : ("DEV_ShopDailyList", "DEV_ShopCatalog");

    internal static async Task<JObject> BuyAsync(EconomyService economy, string owner, JObject request, bool daily, string environment)
    {
        string action = daily ? "shop_daily" : "shop_exchange";
        string day = daily ? (string)request["day"] : "";
        if (request["offerId"]?.Type != JTokenType.Integer || (long?)request["offerId"] is not (> 0 and <= int.MaxValue)
            || !Guid.TryParseExact((string)request["requestId"], "N", out var id) || id == Guid.Empty
            || request["quote"]?.Type != JTokenType.String || ((string)request["quote"]).Length is < 1 or > 96
            || (daily && !DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            return EconomyService.Status("invalid_request");
        int offerId = (int)request["offerId"];
        string quote = (string)request["quote"];
        string key = EconomyService.RequestKey(owner, id);
        string input = EconomyService.HashParts(offerId.ToString(CultureInfo.InvariantCulture), quote, day);
        var previous = await economy.ReadOperationAsync(key);
        if (previous != null) return await economy.ReplayAsync(previous, owner, action, input);
        if (daily && day != DailyShopPurchase.DayAt(DateTimeOffset.UtcNow))
            return await economy.RecordOutcomeAsync(owner, key, action, input, "offer_changed");

        var offers = ReadOffers(environment, daily);
        if (offers == null) return EconomyService.Status("catalog_unavailable");
        if (!offers.TryGetValue(offerId, out var offer) || offer.Quote != quote)
            return await economy.RecordOutcomeAsync(owner, key, action, input, "offer_changed");
        int Delta(string currency) => (offer.Reward == currency ? offer.Amount : 0) - (offer.Cost == currency ? offer.Price : 0);
        return await economy.CommitAsync(owner, new EconomyPlan(key, action, input, Diamond: Delta("Diamond"),
            Gold: Delta("Gold"), Essence: Delta("Essence"),
            DailyShop: daily ? new DailyShopPurchase(day, offerId, offer.Limit, offer.Cost, offer.Price, () => DateTimeOffset.UtcNow) : null));
    }

    internal static (string Status, PackageOffer Offer) FindPackageOffer(string environment, string productId, BFunc.Payout expected)
    {
        var packages = new Dictionary<string, PackageOffer>(StringComparer.Ordinal);
        if (ReadOffers(environment, false, packages) == null) return ("catalog_unavailable", null);
        if (!packages.TryGetValue(productId, out var offer) || offer.Payout != expected) return ("review_required", null);
        return (null, offer);
    }

    private static Dictionary<int, Offer> ReadOffers(string environment, bool daily, Dictionary<string, PackageOffer> packages = null)
    {
        var names = ChartNames(environment);
        var list = Backend.CDN.Content.Table.Get();
        if (!list.IsSuccess()) return null;
        var tables = list.GetContentTableItemList()
            .Where(x => x.chartName == names.Daily || x.chartName == names.Catalog).ToList();
        if (tables.Count != 2 || tables[0].chartName == tables[1].chartName
            || tables.Any(x => string.IsNullOrEmpty(x.selectedChartFileId) || x.selectedChartFileId == "0"))
            return null;
        var download = Backend.CDN.Content.Get(tables);
        if (!download.IsSuccess()) return null;
        var charts = download.GetContentDictionarySortByChartId();
        var ids = new HashSet<int>();
        var stores = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<int, Offer> selected = null;
        foreach (var table in tables)
        {
            if (!charts.TryGetValue(table.chartId, out var chart) || chart.selectedChartFileId != table.selectedChartFileId
                || !string.IsNullOrEmpty(chart.errorString)) return null;
            bool isDaily = table.chartName == names.Daily;
            var offers = Parse(JArray.Parse(chart.contentJson.ToJson()), isDaily, ids, stores, packages);
            if (offers == null) return null;
            if (isDaily == daily) selected = offers;
        }
        return selected;
    }

    internal static Dictionary<int, Offer> Parse(JArray rows, bool daily = false, HashSet<int> ids = null, HashSet<string> stores = null,
        Dictionary<string, PackageOffer> packages = null)
    {
        var offers = new Dictionary<int, Offer>();
        ids ??= new HashSet<int>();
        stores ??= new HashSet<string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row is not JObject data) return null;
            string Field(string name) => (data[name]?.Type is JTokenType.String or JTokenType.Integer ? (string)data[name] : "").Trim();
            bool Read(string name, out int value) => int.TryParse(Field(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            if (!Read("ShopID", out int id) || id <= 0 || !ids.Add(id)
                || !Read("Enabled", out int enabled) || enabled is not (0 or 1)
                || !Read("Price", out int price) || price < 0 || !Read("Amount", out int amount) || amount <= 0
                || !Read("Limit", out int limit) || limit < 0 || !Read("SortOrder", out int order) || order < 0)
                return null;
            string section = Field("Section"), store = Field("StoreID"), cost = Field("CurrencyType");
            string reward = Field("RewardCurrency"), period = Field("LimitPeriod"), extras = Field("ExtraRewards");
            if (daily != (section == "Daily") || reward is not ("Gold" or "Diamond" or "Essence")
                || (store.Length > 0 && !stores.Add(store))) return null;
            bool valid = section switch
            {
                "Daily" => store == "" && limit >= 1 && (cost switch
                {
                    "Free" or "Ad" => price == 0,
                    "Gold" or "Diamond" => price > 0,
                    _ => false
                }),
                "Gold" or "Essence" => cost == "Diamond" && price > 0 && reward == section && limit == 0 && store == "",
                "InApp" => cost == "Cash" && price == 0 && reward == "Diamond" && limit == 0 && store != "",
                "Package" => cost == "Cash" && price > 0 && limit > 0 && period is "Account" or "Weekly" && Field("Tag") != "",
                _ => false
            };
            if (!valid || (section != "Package" && (period != "" || extras != ""))) return null;
            var packagePayout = section == "Package" ? ReadPackagePayout(reward, amount, extras) : null;
            if (section == "Package" && packagePayout == null) return null;
            if (enabled == 0) continue;
            counts[section] = counts.GetValueOrDefault(section) + 1;
            if (counts[section] > (section == "Package" ? 2 : 3)) return null;
            // 광고 상품은 서버가 시청을 확인할 수 없어 하루 한도로만 묶는다(2026-12-04 사용자 결정).
            if (section is "Gold" or "Essence" or "Daily")
                offers.Add(id, new Offer(id, section, price, amount, cost, reward, limit));
            if (packagePayout != null && store != "" && packages != null)
                packages.Add(store, new PackageOffer(period, limit, packagePayout));
        }
        return offers;
    }

    private static BFunc.Payout ReadPackagePayout(string reward, int amount, string extras)
    {
        var amounts = new Dictionary<string, int> { [reward] = amount };
        var entries = extras == "" ? Array.Empty<string>() : extras.Split(';');
        if (entries.Length > 2) return null;
        foreach (string entry in entries)
        {
            var parts = entry.Split(':');
            if (parts.Length != 2 || parts[0].Trim() is not ("Gold" or "Diamond" or "Essence")
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count <= 0) return null;
            string currency = parts[0].Trim();
            long combined = (long)amounts.GetValueOrDefault(currency) + count;
            if (combined > int.MaxValue) return null;
            amounts[currency] = (int)combined;
        }
        return new BFunc.Payout(amounts.GetValueOrDefault("Diamond"), amounts.GetValueOrDefault("Gold"), amounts.GetValueOrDefault("Essence"));
    }
}

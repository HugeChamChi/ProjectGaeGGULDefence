using System;
using System.Collections.Generic;
using System.Linq;
using BackEnd;

namespace BackendFunction;

// Applied chart content, kept for a short time in a warm function instance. Each request otherwise lists and
// downloads the charts (two CDN calls) before it can price anything. A chart applied in the console reaches
// every instance within CacheSeconds. Until then shop exchanges are refused by their quote check (offer_changed);
// research costs, battle rewards, stamina refill and package grants use the previous values.
internal static class Charts
{
    internal const int CacheSeconds = 60;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (DateTime At, string Json)> Cache = new(StringComparer.Ordinal);
    internal static Func<DateTime> Now = () => DateTime.UtcNow;

    // Raw chart JSON by name, or null when any chart is missing, unapplied or unreadable.
    internal static Dictionary<string, string> Read(params string[] names)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string>();
        lock (Gate)
        {
            DateTime now = Now();
            foreach (string name in names.Distinct())
            {
                if (Cache.TryGetValue(name, out var entry) && now - entry.At < TimeSpan.FromSeconds(CacheSeconds)) result[name] = entry.Json;
                else missing.Add(name);
            }
        }
        if (missing.Count == 0) return result;
        var downloaded = Download(missing);
        if (downloaded == null) return null;
        lock (Gate)
        {
            DateTime now = Now();
            foreach (var chart in downloaded)
            {
                Cache[chart.Key] = (now, chart.Value);
                result[chart.Key] = chart.Value;
            }
        }
        return result;
    }

    private static Dictionary<string, string> Download(List<string> names)
    {
        var list = Backend.CDN.Content.Table.Get();
        if (!list.IsSuccess()) return null;
        var tables = list.GetContentTableItemList().Where(x => names.Contains(x.chartName)).ToList();
        if (tables.Count != names.Count || tables.Select(x => x.chartName).Distinct().Count() != names.Count
            || tables.Any(x => string.IsNullOrEmpty(x.selectedChartFileId) || x.selectedChartFileId == "0")) return null;
        var download = Backend.CDN.Content.Get(tables);
        if (!download.IsSuccess()) return null;
        var charts = download.GetContentDictionarySortByChartId();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            if (!charts.TryGetValue(table.chartId, out var chart) || chart.selectedChartFileId != table.selectedChartFileId
                || !string.IsNullOrEmpty(chart.errorString)) return null;
            result[table.chartName] = chart.contentJson.ToJson();
        }
        return result;
    }
}

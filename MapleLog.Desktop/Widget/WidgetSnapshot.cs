using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MapleLog.Desktop.Widget;

/// <summary>Position 是采样时间在可见窗口中的相对位置，0 为最左，1 为最右。</summary>
public readonly record struct TrendPoint(double Position, double Value);

/// <summary>
/// 小组件显示用数据快照。WidgetDataProbe 优先读取实时统计，兼容旧版站点的画中画文本。
/// </summary>
public sealed record WidgetSnapshot
{
    /// <summary>站点状态：idle/确认中/记录中/正在结束…</summary>
    public string Status { get; init; } = "";

    /// <summary>平均经验/小时。</summary>
    public string ExpPerHour { get; init; } = "--";

    /// <summary>实时经验/小时。</summary>
    public string ExpRealtime { get; init; } = "--";

    /// <summary>趋势：1 上升 / -1 下降 / 0 无。</summary>
    public int ExpTrend { get; init; }

    /// <summary>金币/小时。</summary>
    public string MesosPerHour { get; init; } = "--";

    /// <summary>净金币变化。</summary>
    public string MesosNet { get; init; } = "--";

    /// <summary>期间经验，如 "+1,234"。</summary>
    public string ExpGained { get; init; } = "--";

    /// <summary>距升级时间。</summary>
    public string EtaToLevel { get; init; } = "--";

    /// <summary>记录时长，如 "00:12:34"。</summary>
    public string Elapsed { get; init; } = "00:00";

    /// <summary>趋势折线采样。</summary>
    public IReadOnlyList<TrendPoint> TrendPoints { get; init; } = Array.Empty<TrendPoint>();

    public string PrimaryAction { get; init; } = "";
    public bool CanPrimary { get; init; }
    public bool CanStop { get; init; }

    public static readonly WidgetSnapshot Empty = new();
}

/// <summary>
/// 解析注入脚本回传的 widgetData 消息 → WidgetSnapshot。
/// 消息结构：{ type:'widgetData', status, fields:{...}, series:{expChart:[...], expChartX:[...]} }
/// </summary>
public static class WidgetSnapshotParser
{
    public static WidgetSnapshot Parse(IReadOnlyDictionary<string, string>? fields,
                                       IReadOnlyDictionary<string, double[]>? series,
                                       string? status)
    {
        if (fields == null) return WidgetSnapshot.Empty;

        string Get(string key) =>
            fields.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : "";

        var trend = 0;
        var trendRaw = Get("expTrend");
        if (trendRaw.Contains('▲') || trendRaw.Contains('↑') || trendRaw.StartsWith('+')) trend = 1;
        else if (trendRaw.Contains('▼') || trendRaw.Contains('↓') || trendRaw.StartsWith('-')) trend = -1;

        var pts = Array.Empty<TrendPoint>();
        if (series != null && series.TryGetValue("expChart", out var values) && values.Length > 0)
        {
            pts = new TrendPoint[values.Length];
            series.TryGetValue("expChartX", out var positions);
            // 旧版消息缺少时间时，按网页每 10 秒一次、5 分钟共 30 个间隔靠右排列。
            var intervals = Math.Max(30, values.Length - 1);
            for (var i = 0; i < values.Length; ++i)
            {
                var x = positions?.Length == values.Length && double.IsFinite(positions[i])
                    ? Math.Clamp(positions[i], 0, 1)
                    : 1.0 - (double)(values.Length - 1 - i) / intervals;
                pts[i] = new TrendPoint(x, values[i]);
            }
        }

        return new WidgetSnapshot
        {
            Status = status ?? Get("status"),
            ExpPerHour = Clean(Get("average")),
            ExpRealtime = Clean(Get("realtime")),
            ExpTrend = trend,
            MesosPerHour = Clean(Get("mesosRate")),
            MesosNet = Clean(Get("mesosNet")),
            ExpGained = Clean(Get("expGained")),
            EtaToLevel = Clean(Get("eta")),
            Elapsed = Clean(Get("elapsed"), "00:00"),
            TrendPoints = pts,
            PrimaryAction = Get("primaryAction"),
            CanPrimary = Get("canPrimary") == "true",
            CanStop = Get("canStop") == "true"
        };
    }

    /// <summary>清理站点文本：去掉 /h 后缀、标签残留，保留纯数值表达。</summary>
    private static string Clean(string v, string dflt = "--")
    {
        if (string.IsNullOrWhiteSpace(v)) return dflt;
        var t = v.Trim();
        // 去掉末尾的 /h、/ 小时
        t = Regex.Replace(t, @"\s*/\s*h\s*$", "", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\s*/\s*小时\s*$", "");
        t = t.Trim();
        if (t.Length == 0 || t == "--" || t == "-" || t == "/h") return dflt;
        return t;
    }
}

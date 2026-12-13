using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace MapleLog.Desktop.Widget;

/// <summary>
/// 小组件数据采集。
///
/// WPF 在主文档上触发采样。统计数据优先取自网页的 live store，
/// 画中画只负责窗口标记、操作按钮和旧版站点兼容。
/// </summary>
public sealed class WidgetDataProbe
{
    private readonly CoreWebView2 _core;
    private readonly Action<string> _log;

    public WidgetSnapshot Current { get; private set; } = WidgetSnapshot.Empty;
    public event Action<WidgetSnapshot, string>? SnapshotUpdated;

    public WidgetDataProbe(CoreWebView2 core, Action<string> log)
    {
        _core = core;
        _log = log;
    }

    public void Reset() => Current = WidgetSnapshot.Empty;

    public Task InjectAsync() => _core.AddScriptToExecuteOnDocumentCreatedAsync(ProbeScript);

    private int _msgCount;

    /// <summary>处理页面回传的 widgetData（UI 线程）。</summary>
    public void HandleMessage(JsonElement msg)
    {
        try
        {
            if (!msg.TryGetProperty("windowMarker", out var tag) || tag.ValueKind != JsonValueKind.String ||
                tag.GetString() is not { Length: 65 } marker ||
                marker[0] != '\u2063' || marker.Skip(1).Any(c => c != '\u200B' && c != '\u200C')) return;

            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var series = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
            string? status = null;

            if (msg.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                status = st.GetString();

            if (msg.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in f.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String)
                        fields[p.Name] = p.Value.GetString() ?? "";
            }

            if (msg.TryGetProperty("series", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in s.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.Array) continue;
                    var list = new List<double>();
                    foreach (var v in p.Value.EnumerateArray())
                        if (v.ValueKind == JsonValueKind.Number) list.Add(v.GetDouble());
                    if (list.Count > 0) series[p.Name] = list.ToArray();
                }
            }

            if (fields.Count == 0) return;

            var snap = WidgetSnapshotParser.Parse(fields, series, status);
            Current = snap;

            _msgCount++;
            if (_msgCount <= 3 || _msgCount % 60 == 0)
            {
                var source = msg.TryGetProperty("live", out var live) && live.ValueKind == JsonValueKind.True ? "live" : "DOM";
                _log($"widgetData#{_msgCount} source={source} status={status} avg={snap.ExpPerHour} rt={snap.ExpRealtime} " +
                     $"mesos={snap.MesosPerHour} net={snap.MesosNet} gained={snap.ExpGained} " +
                     $"eta={snap.EtaToLevel} elapsed={snap.Elapsed} pts={snap.TrendPoints.Count}");
            }

            SnapshotUpdated?.Invoke(snap, marker);
        }
        catch (Exception ex)
        {
            _log("widgetData 解析失败: " + ex.Message);
        }
    }

    // 由主文档读取网页实时统计和画中画按钮，并通过 WebView2 桥回传。
    private const string ProbeScript = @"
(function(){
  if (window.top !== window || location.origin !== 'https://fj.need.run' || window.__mapleWidgetProbe) return;
  window.__mapleWidgetProbe = true;

  function log(m){
    try { window.chrome.webview.postMessage(JSON.stringify({type:'debug', msg:'[widgetProbe] ' + m})); } catch(e){}
  }
  function send(o){
    try { window.chrome.webview.postMessage(JSON.stringify(o)); } catch(e){}
  }

  // 精确选择器（基于实测 outerHTML 结构）
  const SEL = {
    average:    '.daily-average .daily-value, .daily-average strong',
    realtime:   '.exp-live .daily-value, .exp-live strong',
    trendArrow: '.exp-rate-trend',
    progress:   '.daily-progress-label strong',
    meta:       '.daily-exp-meta',
    moneyRow:   '.daily-money-row',
    net:        '.daily-net',
    elapsed:    '.widget-elapsed b',
    status:     '.daily-status-state',
    plot:       '.exp-chart-plot',
    panel:      '.daily-panel'
  };

  function txt(doc, sel){
    try {
      const el = doc.querySelector(sel);
      if (!el) return '';
      return (el.innerText || el.textContent || '').trim().replace(/\s+/g, ' ');
    } catch(e){ return ''; }
  }

  // 从元素里取出「可读数值」：优先带 data-exp-rate 的 strong，其次 .daily-value，其次 .pulse-value
  function rateText(doc, scopeSel){
    try {
      const scope = doc.querySelector(scopeSel);
      if (!scope) return '';
      const cands = [
        scope.querySelector('strong[data-exp-rate]'),
        scope.querySelector('[data-stream-exp]'),
        scope.querySelector('.daily-value'),
        scope.querySelector('.pulse-value'),
        scope.querySelector('strong')
      ];
      for (const el of cands) {
        if (!el) continue;
        const t = (el.innerText || el.textContent || '').trim().replace(/\s+/g,' ');
        if (t && t !== '--') return t;
      }
      // 最后兜底：整个 scope 文本里挑出含数字的片段
      const all = (scope.innerText || '').replace(/\s+/g,' ');
      const m = all.match(/[+\-]?[\d,\.]+[万亿]?\s*\/?\s*[hH]?/);
      return m ? m[0].trim() : '';
    } catch(e){ return ''; }
  }

  // 从 .daily-exp-meta 的结构取：<span><span>距升级</span><b>值</b></span>
  function readMeta(doc){
    const o = { eta: '', expGained: '' };
    try {
      const root = doc.querySelector(SEL.meta);
      if (!root) return o;
      // 结构：两个 span，各自含 <b> 值
      const groups = root.querySelectorAll(':scope > span');
      if (groups && groups.length >= 2) {
        const b1 = groups[0].querySelector('b');
        const b2 = groups[1].querySelector('b');
        if (b1) o.eta = (b1.innerText || b1.textContent || '').trim();
        if (b2) o.expGained = (b2.innerText || b2.textContent || '').trim();
      }
      // 兜底：直接取所有 b
      if (!o.eta || !o.expGained) {
        const bs = root.querySelectorAll('b');
        if (bs[0] && !o.eta) o.eta = (bs[0].innerText || '').trim();
        if (bs[1] && !o.expGained) o.expGained = (bs[1].innerText || '').trim();
      }
      // 兜底：用 data 属性
      if (!o.eta) {
        const e = root.querySelector('[data-exp-eta]');
        if (e) o.eta = (e.innerText || '').trim();
      }
    } catch(e){}
    return o;
  }

  function moneyRate(doc){
    try {
      const rows = doc.querySelectorAll(SEL.moneyRow);
      for (const r of rows) {
        const label = (r.querySelector('.daily-label') || r).innerText || '';
        if (label.indexOf('金币') >= 0) {
          const v = r.querySelector('.daily-value, b, strong');
          let t = v ? (v.innerText || '').trim() : '';
          if (!t) { t = (r.innerText || '').replace(/金币\s*\/\s*小时/g, '').trim(); }
          if (t && t !== '--') return t;
        }
      }
      // 退化：第一行
      if (rows.length) {
        let t = (rows[0].innerText || '').trim().replace(/\s+/g,' ');
        t = t.replace(/金币\s*\/\s*小时/g, '').trim();
        return t;
      }
      return '';
    } catch(e){ return ''; }
  }

  function net(doc){
    try {
      const el = doc.querySelector(SEL.net);
      if (!el) return '';
      let t = (el.innerText || '').trim().replace(/\s+/g, ' ');
      t = t.replace(/净金币/g, '').trim();
      return t;
    } catch(e){ return ''; }
  }

  // 保留横坐标。旧版画中画里直接沿用 SVG 的时间轴，避免将短折线拉满。
  function series(doc) {
    const line = doc.querySelector('.exp-chart-plot .exp-chart-line');
    if (!line) return null;
    const box = line.ownerSVGElement?.viewBox?.baseVal;
    const samples = [];
    const points = line.getAttribute('points');
    const path = line.getAttribute('d');
    const isStraightPath = path && !/[a-z]/i.test(path.replace(/[ML]/g, '').replace(/e[+-]?\d+/gi, ''));
    if (!points && !isStraightPath) {
      const length = line.getTotalLength?.();
      if (!Number.isFinite(length) || length <= 0) return null;
      for (let i = 0; i < 40; ++i) samples.push(line.getPointAtLength(length * i / 39));
    } else {
      const coords = (points || path).match(/[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d+)?/gi);
      if (!coords || coords.length < 4 || coords.length % 2 !== 0) return null;
      for (let i = Math.max(0, coords.length - 80); i < coords.length; i += 2)
        samples.push({x:Number(coords[i]),y:Number(coords[i+1])});
    }
    return {expChart:samples.map(p => -p.y),
      expChartX:box?.width > 0 ? samples.map(p => (p.x - box.x) / box.width) : undefined};
  }

  function liveSeries(chart) {
    if (!Array.isArray(chart?.points)) return null;
    if (!chart.points.length) return {};
    // 网页的常规窗口是最近 5 分钟。起步时仅有右侧的几个点，窗口随数据时间推进。
    const span = 5 * 60 * 1000;
    const to = Number.isFinite(chart.to) ? chart.to : chart.points.at(-1)?.at;
    if (!Number.isFinite(to))
      return {expChart:chart.points.map(p => p?.value).filter(Number.isFinite).slice(-40)};
    const from = to - span;
    const start = Number.isFinite(chart.from) ? Math.max(chart.from, from) : from;
    const valid = p => Number.isFinite(p?.at) && Number.isFinite(p.value) &&
      p.at >= start && p.at <= to;
    const samples = chart.points.filter(valid).slice(-40);
    const recent = chart.recent;
    if (recent?.status === 'ready' && valid(recent) && (!samples.length || recent.at > samples.at(-1).at))
      samples.push(recent);
    return {expChart:samples.map(p => p.value), expChartX:samples.map(p => (p.at - from) / span)};
  }

  function getPiP() {
    const pip = window.documentPictureInPicture?.window;
    return pip && !pip.closed ? pip : null;
  }

  function getControls(doc) {
    const primary = doc.querySelector('button[data-action=""primary""]');
    const end = doc.querySelector('button[data-action=""end""]');
    const primaryAction = ['start', 'pause', 'resume'].find(action =>
      primary?.classList.contains('action-' + action)) || '';
    return { primary, end, primaryAction };
  }

  function canClick(button) {
    return !!button && !button.disabled && !button.hidden &&
      button.getAttribute('aria-disabled') !== 'true' && button.getAttribute('aria-busy') !== 'true';
  }

  window.__mapleWidgetAction = function(action) {
    const pip = getPiP();
    if (!pip) return false;
    const controls = getControls(pip.document);
    const button = action === 'stop' ? controls.end :
      controls.primaryAction && action === controls.primaryAction ? controls.primary : null;
    if (!canClick(button)) return false;
    button.click();
    return true;
  };

  const compact = new Intl.NumberFormat('zh-CN', { notation:'compact', maximumFractionDigits:1 });
  function number(value, signed = false) {
    if (!Number.isFinite(value)) return '--';
    return (signed && value > 0 ? '+' : '') + compact.format(value);
  }
  function elapsed(ms) {
    const seconds = Math.max(0, Math.floor(ms / 1000));
    const pad = n => String(n).padStart(2, '0');
    return (seconds >= 3600 ? pad(Math.floor(seconds / 3600)) + ':' : '') +
      pad(Math.floor(seconds / 60) % 60) + ':' + pad(seconds % 60);
  }
  function eta(ms) {
    if (!Number.isFinite(ms) || ms < 0) return '--';
    const minutes = Math.ceil(ms / 60000);
    return minutes >= 60 ? Math.floor(minutes / 60) + '小时' + minutes % 60 + '分' : minutes + '分钟';
  }

  // PiP 被移出屏幕后，网页的 ExpRateChart 会在 document.hidden 时冻结旧模型。
  // 取网页已算好的速率点，不用累计经验去近似时速，也不跨会话保留旧曲线。
  function liveSnapshot() {
    const stores = window.Pinia?.getActivePinia?.()?._s;
    const live = stores?.get('live');
    const session = live?.session;
    const rates = live?.liveRates;
    if (!session || !rates || !session.aggregate) return null;
    const app = stores.get('app');
    const agg = session.aggregate, chart = rates.expChart;
    const recent = chart?.recent, read = rates.expReadout;
    const pct = rates.percentageExp ?? agg.percentageExp;
    const partial = rates.partialExp ?? agg.partialExp;
    const pending = read?.status === 'updating';
    const recovery = read?.scope === 'recovery';
    const stale = read ? ['stale','recovering'].includes(read.status) :
      ['pending-transition','unresolved-level'].includes(rates.expPerHour?.calculationStatus);
    let avg = rates.expPerHour?.value ?? agg.expPerHour;
    let gain = agg.expGained;
    if (pct) {
      avg = recent?.status === 'stale' && session.status === 'running' ? null : pct.perHour;
      gain = pct.gained;
    } else if (partial && !recovery) {
      avg = agg.expPerHour;
      gain = partial.gained;
    } else if (stale) {
      avg = gain = null;
    } else if (pending) {
      avg = read.lastConfirmed?.value;
      gain = read.lastConfirmed?.netGain;
    } else if (recovery) {
      avg = rates.expRecovery?.value;
      gain = null;
    } else if (rates.expPerHour?.status === 'unavailable') avg = null;
    const realtime = recent ? (recent.status === 'ready' ? recent.value : null) : rates.expRealtime?.value;
    const rate = app?.levelEtaMode !== 'average' && Number.isFinite(realtime) ? realtime : avg;
    const point = read?.lastConfirmed?.point ?? live.gameState?.exp ?? session.endState?.exp;
    const etaMs = pct ? (avg == null ? null : pct.etaMs) :
      !stale && !partial?.waitingForLevel && rate > 0 && Number.isFinite(point?.requiredExp) &&
      Number.isFinite(point?.absolute) ? (point.requiredExp - point.absolute) * 3600000 / rate : null;
    const direction = session.status === 'running' && !pct && !partial && !stale && !pending &&
      !recovery && Number.isFinite(realtime) ? rates.expRealtime?.direction : null;
    const unit = pct ? ' pp' : '';
    const exp = (v, signed) => Number.isFinite(v) ? number(v, signed) + unit : '--';
    const status = live.isEnding ? '正在结束' : live.isStarting ? '确认中' :
      ({running:'记录中', paused:'已暂停', ended:'已结束', interrupted:'已中断', idle:'空闲'})[session.status];
    const fields = {
      average:exp(avg), realtime:exp(realtime), expGained:exp(gain, true), eta:eta(etaMs),
      expTrend:direction === 'up' ? '▲' : direction === 'down' ? '▼' : '',
      mesosRate:number(rates.mesosPerHour?.value ?? agg.mesosPerHour),
      mesosNet:number(agg.mesosDelta, true),
      elapsed:elapsed(session.activeDurationMs ?? agg.durationMs ?? 0)
    };
    return {fields, status, trend:liveSeries(chart)};
  }

  function collect(doc){
    const controls = getControls(doc);
    let direct;
    try { direct = liveSnapshot(); } catch(e) { log('统计数据不可用，使用网页组件'); }
    const meta = direct ? null : readMeta(doc);
    const fields = direct?.fields ?? {
      average:   rateText(doc, SEL.average),
      realtime:  rateText(doc, SEL.realtime),
      expTrend:  txt(doc, SEL.trendArrow),
      progress:  txt(doc, SEL.progress),
      eta:       meta.eta,
      expGained: meta.expGained,
      mesosRate: moneyRate(doc),
      mesosNet:  net(doc),
      elapsed:   txt(doc, '[data-elapsed], ' + SEL.elapsed)
    };
    Object.assign(fields, {
      primaryAction: controls.primaryAction,
      canPrimary: String(canClick(controls.primary)),
      canStop: String(canClick(controls.end))
    });
    const out = {
      type: 'widgetData',
      live: !!direct,
      status: direct?.status ?? txt(doc, '[data-status], ' + SEL.status),
      fields: fields,
      series: direct?.trend ?? series(doc) ?? {}
    };
    return out;
  }

  let currentPiP = null;
  let windowMarker = '';
  let previousSnapshot = '';
  function disconnect() {
    if (!currentPiP) return;
    currentPiP = null;
    windowMarker = '';
    previousSnapshot = '';
    send({ type: 'widgetUnavailable' });
  }

  // 由 WPF 的 DispatcherTimer 唤起，主页面在全屏游戏后面时不依赖浏览器定时器。
  window.__mapleWidgetTick = function(nativeMarker) {
    try {
      const pip = getPiP();
      if (pip !== currentPiP) disconnect();
      window.__mapleCheckFinalization?.(pip && pip === currentPiP && windowMarker === nativeMarker ? pip : null);
      const doc = pip?.document;
      if (!doc || doc.readyState === 'loading' || !doc.querySelector(SEL.panel)) {
        disconnect();
        return;
      }
      if (pip !== currentPiP) {
        currentPiP = pip;
        // 用标题中的零宽字符关联 Win32 窗口，避免把同进程的其他窗口认成这个 PiP。
        windowMarker = '\u2063' + Array.from(crypto.getRandomValues(new Uint8Array(8)),
          b => b.toString(2).padStart(8, '0')).join('').replace(/0/g, '\u200b').replace(/1/g, '\u200c');
      }
      if (!doc.title.endsWith(windowMarker)) doc.title += windowMarker;
      const data = collect(doc);
      data.windowMarker = windowMarker;
      const snapshot = JSON.stringify(data);
      if (snapshot === previousSnapshot) return;
      window.chrome.webview.postMessage(snapshot);
      previousSnapshot = snapshot;
    } catch (e) {
      if (currentPiP) log('读取 PiP 文档失败: ' + e.message);
      disconnect();
    }
  };
  window.documentPictureInPicture?.addEventListener?.('enter', () => window.__mapleWidgetTick(null));
})();
";
}

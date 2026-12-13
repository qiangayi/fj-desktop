using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace MapleLog.Desktop.Widget;

/// <summary>
/// 小组件数据采集。
///
/// 关键点（踩坑实证）：脚本运行在 PiP 文档内部时没有 window.chrome.webview（桥只在主文档），
/// 所以 send() 会静默失败。正确做法：脚本注入主文档，在主文档里轮询读取 PiP 的文档
/// （Document PiP 与 opener 同源，可直接访问 window.documentPictureInPicture.window.document）。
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
                _log($"widgetData#{_msgCount} status={status} avg={snap.ExpPerHour} rt={snap.ExpRealtime} " +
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

    // 脚本注入主文档；在主文档里轮询 PiP 文档并抓数据（主文档才有 webview 桥）
    private const string ProbeScript = @"
(function(){
  if (window.top !== window || window.__mapleWidgetProbe) return;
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

  function series(doc) {
    const line = doc.querySelector('.exp-chart-plot .exp-chart-line');
    if (!line) return null;
    const points = line.getAttribute('points');
    const path = line.getAttribute('d');
    const isStraightPath = path && !/[a-z]/i.test(path.replace(/[ML]/g, '').replace(/e[+-]?\d+/gi, ''));
    if (!points && !isStraightPath) {
      const length = line.getTotalLength?.();
      if (!Number.isFinite(length) || length <= 0) return null;
      return Array.from({ length: 40 }, (_, i) => -line.getPointAtLength(length * i / 39).y);
    }

    const coords = (points || path).match(/[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d+)?/gi);
    if (!coords || coords.length < 4 || coords.length % 2 !== 0) return null;

    const values = [];
    for (let i = 1; i < coords.length; i += 2) values.push(-Number(coords[i]));
    return values.slice(-40);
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

  function collect(doc){
    const controls = getControls(doc);
    const meta = readMeta(doc);
    const fields = {
      average:   rateText(doc, SEL.average),
      realtime:  rateText(doc, SEL.realtime),
      expTrend:  txt(doc, SEL.trendArrow),
      progress:  txt(doc, SEL.progress),
      eta:       meta.eta,
      expGained: meta.expGained,
      mesosRate: moneyRate(doc),
      mesosNet:  net(doc),
      elapsed:   txt(doc, '[data-elapsed], ' + SEL.elapsed),
      primaryAction: controls.primaryAction,
      canPrimary: String(canClick(controls.primary)),
      canStop: String(canClick(controls.end))
    };
    const out = {
      type: 'widgetData',
      status: txt(doc, '[data-status], ' + SEL.status),
      fields: fields,
      series: {}
    };
    const ys = series(doc);
    if (ys) out.series.expChart = ys;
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

  setInterval(function() {
    try {
      const pip = getPiP();
      if (pip !== currentPiP) disconnect();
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
  }, 1000);
})();
";
}

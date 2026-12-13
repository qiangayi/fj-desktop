using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using MapleLog.Desktop.Widget;
using Microsoft.Web.WebView2.Core;

internal static class WidgetChecks
{
    internal const string LiveUrl = "https://fj.need.run/assets/live-testBuild_42.js";
    internal const string Module = """
        export const W = {video:window.live.video};
        export const B = name => window.users.has(name);
        export const t = Object.assign(()=>window.live, {$id:'live'});
        """;

    public static async Task CheckSite(CoreWebView2 core)
    {
        for (int i = 0; i < 80; ++i)
        {
            var state = await core.ExecuteScriptAsync("""
                (() => {
                  const live=window.Pinia?.getActivePinia?.()?._s.get('live');
                  const url=performance.getEntriesByType('resource').map(x=>new URL(x.name)).find(u=>
                    u.origin===location.origin && /^\/assets\/live-[\w-]+\.js$/.test(u.pathname));
                  if (live && url && !window.checkingSite) {
                    window.checkingSite=true;
                    import(url.href).then(m=>window.siteResult={
                      module:url.pathname, store:m.t?.$id==='live' && m.t()===live,
                      fields:['session','liveRates','gameState','video','isStarting','isCapturing','isEnding',
                        'hasPendingFinalization','isSelectingWindow','isInitializingCalibration','isPreparingForReload']
                        .every(k=>k in live) && typeof live.stopCapture==='function' && typeof window.Vue?.watch==='function',
                      video:!!live.video && m.W?.video===live.video,
                      users:typeof m.B==='function' && m.W?.video===live.video &&
                        ['buffs','world-navigation','statistics'].every(k=>typeof m.B(k)==='boolean')
                    });
                  }
                  return window.siteResult??{live:!!live,url:url?.pathname,ready:document.readyState};
                })()
                """);
            if (state.Contains("\"module\""))
            {
                if (state.Contains("false")) throw new Exception("站点接口发生变化 " + state);
                Console.WriteLine("PASS widget site " + state);
                return;
            }
            if (i==79) throw new Exception("未能确认站点接口 " + state);
            await Task.Delay(250);
        }
    }

    public static async Task Run(CoreWebView2 core)
    {
        var probe = new WidgetDataProbe(core, Console.WriteLine);
        var timer = Stopwatch.StartNew();
        var updates = new List<(long At, WidgetSnapshot Data, string Marker)>();
        probe.SnapshotUpdated += (s, marker) => updates.Add((timer.ElapsedMilliseconds, s, marker));
        void Received(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
            var msg = doc.RootElement;
            if (msg.GetProperty("type").GetString() == "widgetData") probe.HandleMessage(msg);
        }
        core.WebMessageReceived += Received;
        async Task WaitFor(string condition)
        {
            for (int i = 0; i < 100; ++i)
            {
                if (await core.ExecuteScriptAsync("!!(" + condition + ")") == "true") return;
                await Task.Delay(50);
            }
            throw new Exception($"等待失败 {condition}");
        }
        var widget = new WidgetWindow();
        try
        {
            await core.ExecuteScriptAsync($$$"""
                // 画中画故意一直显示空数据，关掉网页 interval，采样只能由 WPF 主动触发。
                window.setInterval = () => 0;
                const doc = document.implementation.createHTMLDocument('fixture');
                doc.body.innerHTML = '<div class="daily-panel"><div class="daily-chart-empty">等待开始记录</div>' +
                  '<b data-elapsed>00:00</b><button data-action="primary" class="action-pause"></button>' +
                  '<button data-action="end"></button></div>';
                window.pipFixture={document:doc,closed:false};
                Object.defineProperty(window,'documentPictureInPicture',{value:{window:pipFixture}});
                window.users=new Set(['statistics']);
                window.stops=0;
                window.live={$id:'live',video:document.querySelector('video'),isEnding:false,
                  isSelectingWindow:false,isCapturing:true,isStarting:false,isPreparingForReload:false,
                  hasPendingFinalization:false,
                  session:{id:'test',status:'running',activeDurationMs:65000,aggregate:{expGained:8000,mesosDelta:350}},
                  liveRates:{expChart:{from:1,to:4,points:[{at:0,value:8},{at:1,value:5},{at:2,value:0},
                    {at:3,value:7},{at:4,value:null}],recent:{status:'ready',value:3000}},
                    expPerHour:{value:2500},expRealtime:{direction:'up'}},
                  stopCapture(){stops++; live.video.srcObject.getTracks().forEach(t=>t.stop()); live.video.srcObject=null}
                };
                const stores = new Map([['live',live],['app',{performanceConfig:{captureFpsLimit:4}}]]);
                window.Pinia={getActivePinia:()=>({_s:stores})};
                window.Vue={watch(read,callback){
                  if(typeof read()!=='boolean')return ()=>{};
                  window.watchEnd=callback;
                  return ()=>window.watchEnd=null;
                }};
                window.finish=()=>{live.isEnding=true;watchEnd(true,false);live.session.status='ended';
                  live.isEnding=false;watchEnd(false,true)};
                import('{{{LiveUrl}}}').then(()=>window.loadedModule=true);
                beginTest('rgba',4);
                """);
            await WaitFor("window.loadedModule && window.live?.video.srcObject && window.watchEnd");
            for (int i = 0; i < 4; i++)
            {
                await core.ExecuteScriptAsync($$"""
                    live.liveRates.expChart.points[3].value={{7+i}};
                    live.session.activeDurationMs={{65000+i*1000}};
                    live.session.aggregate.expGained={{8000+i}};
                    """);
                for (int n = 0; n < 40 && probe.Current.Elapsed != $"01:0{5+i}"; ++n) await Task.Delay(50);
                var snap = probe.Current;
                if (!snap.TrendPoints.SequenceEqual(new double[] {5, 0, 7+i}) || snap.ExpPerHour != "2500" || snap.ExpRealtime != "3000" ||
                    snap.ExpGained != $"+{8000+i}" || snap.Elapsed != $"01:0{5+i}")
                    throw new Exception($"实时数据不匹配 {snap}");
                widget.Apply(snap, false);
                if (widget.TrendLine.Visibility != Visibility.Visible || widget.TrendLine.Points.Count != 3 ||
                    widget.TrendHint.Visibility != Visibility.Collapsed)
                    throw new Exception("WPF 未绘制曲线");
            }
            if (updates.Count < 4 || updates[^1].At - updates[^4].At > 5000) throw new Exception("刷新被节流");
            Console.WriteLine($"PASS WPF refresh without web intervals, 4 snapshots in {updates[^1].At-updates[^4].At}ms");
            await core.ExecuteScriptAsync("""
                live.liveRates.expChart={points:[],recent:{status:'warming'}};
                live.session.activeDurationMs=69000;
                """);
            for (int n = 0; n < 40 && probe.Current.Elapsed != "01:09"; ++n) await Task.Delay(50);
            widget.Apply(probe.Current, false);
            if (probe.Current.Elapsed != "01:09" || probe.Current.ExpRealtime != "--" || probe.Current.ExpTrend != 0 ||
                widget.TrendHint.Visibility != Visibility.Visible || widget.TrendLine.Visibility != Visibility.Collapsed ||
                widget.TrendLine.Points.Count != 0) throw new Exception("等待采样时残留旧曲线或时速");
            Console.WriteLine("PASS sampling hint and stale chart cleared");
            // 有可见画中画或其他画面使用方时保留截屏。
            await core.ExecuteScriptAsync("finish();window.__mapleWidgetTick(null)");
            await Task.Delay(300);
            await WaitFor("stops===0 && live.video.srcObject.active");
            await core.ExecuteScriptAsync("""
                documentPictureInPicture.window=null;
                const preview = document.createElement('video');
                preview.width=240; preview.height=120; preview.srcObject=live.video.srcObject;
                document.body.append(preview);
                finish();window.__mapleWidgetTick(null);
                """);
            await Task.Delay(300);
            await WaitFor("stops===0 && preview.srcObject.active && preview.getBoundingClientRect().width>=16");
            await core.ExecuteScriptAsync("preview.remove(); preview.srcObject=null");
            foreach (var key in new[] { "buffs", "world-navigation" })
            {
                await core.ExecuteScriptAsync($"users.add('{key}');finish();window.__mapleWidgetTick(null)");
                await Task.Delay(300);
                if (await core.ExecuteScriptAsync("stops") != "0") throw new Exception($"误停 {key}");
                await core.ExecuteScriptAsync($"users.delete('{key}')");
            }
            await core.ExecuteScriptAsync("""
                finish();live.session={...live.session,id:'replacement',status:'running'};
                window.__mapleWidgetTick(null);
                """);
            await Task.Delay(300);
            await WaitFor("stops===0 && live.video.srcObject.active");
            var previousMarker = updates[^1].Marker;
            await core.ExecuteScriptAsync("""
                documentPictureInPicture.window=pipFixture;live.session.status='running';
                live.hasPendingFinalization=true;finish();window.__mapleWidgetTick(null);
                """);
            for (int n = 0; n < 40 && updates[^1].Marker == previousMarker; ++n) await Task.Delay(50);
            if (updates[^1].Marker == previousMarker) throw new Exception("重新打开画中画时标识未更新");
            var marker = JsonSerializer.Serialize(updates[^1].Marker);
            await core.ExecuteScriptAsync($"window.__mapleWidgetTick({marker})");
            await Task.Delay(1300);
            if (await core.ExecuteScriptAsync("stops") != "0") throw new Exception("保存未完成即停截");
            await core.ExecuteScriptAsync($"live.hasPendingFinalization=false;window.__mapleWidgetTick({marker})");
            await WaitFor("stops===1 && !live.video.srcObject");
            Console.WriteLine("PASS pip, preview, buffs, navigation, session change, pending save, mirrored pip shutdown");
            await core.ExecuteScriptAsync("""
                documentPictureInPicture.window=null;
                live.session={...live.session,id:'next',status:'running'};
                beginTest('rgba',4);
                """);
            await WaitFor("window.watchEnd && live.video.srcObject?.active");
            await core.ExecuteScriptAsync("finish()");
            await WaitFor("stops===2 && !live.video.srcObject");
            Console.WriteLine("PASS native timer stopped next capture after save without pip");
        }
        finally
        {
            core.WebMessageReceived -= Received;
            widget.Close();
        }
    }
}

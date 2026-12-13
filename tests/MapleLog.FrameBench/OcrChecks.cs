using System.IO;
using System.Text.Json;
using MapleLog.Desktop.Bridge;
using Microsoft.Web.WebView2.Core;

internal static class OcrChecks
{
    internal const string WorkerUrl = "https://fj.need.run/assets/worker-entry-C9UNuyOJ-EhIzhVdm.js";

    // 在真实 Worker 中模拟协议，只确认原图已交回网页，不运行网页推理。
    internal const string Worker = """
        let initialized = false;
        self.onmessage = ({data:m}) => {
          if (m.type === 'init') initialized = true;
          const bitmap = m.payload?.sources?.[0]?.imageBitmap;
          const ok = initialized && (m.type === 'init' || bitmap?.width === 320);
          bitmap?.close();
          postMessage({kind:'worker-transport-response', requestId:m.requestId,
            status: ok ? 'success' : 'error', payload: { fallback: true }});
        };
        """;

    private static int LoadCount() =>
        File.ReadLines(BridgeLog.LogPath).Count(line => line.Contains("开始加载原生 OCR"));

    internal static void AssertNoPreload()
    {
        if (Environment.GetEnvironmentVariable("MAPLELOG_LAZY_NATIVE_OCR") != "0" && LoadCount() != 0)
            throw new Exception("尚无识别请求就加载了模型");
    }

    private static async Task<JsonElement> Evaluate(CoreWebView2 core, string expression)
    {
        await core.ExecuteScriptAsync("window.result = null; (" + expression +
            ").then(x => window.result=x, e => window.result={error:String(e)})");
        for (int i = 0; i < 240; i++)
        {
            var result = await core.ExecuteScriptAsync("window.result");
            if (result != "null")
            {
                var value = JsonSerializer.Deserialize<JsonElement>(result);
                if (value.TryGetProperty("error", out var error)) throw new Exception(error.GetString());
                return value;
            }
            await Task.Delay(50);
        }
        throw new TimeoutException("OCR 测试没有收到响应");
    }

    internal static async Task Initialize(CoreWebView2 core)
    {
        await core.ExecuteScriptAsync($$"""
            window.worker = new Worker('{{WorkerUrl}}');
            window.send = (requestId,type,payload) => new Promise((resolve,reject) => {
              function receive({data}) {
                if (data.requestId !== requestId) return;
                worker.removeEventListener('message',receive);
                if (data.status === 'success') resolve(data.payload);
                else reject(new Error(data.error || 'worker failed'));
              }
              worker.addEventListener('message',receive);
              worker.postMessage({kind:'worker-transport-request',requestId,type,payload});
            });
            window.predict = async (id,text) => {
              const canvas=document.createElement('canvas');
              canvas.width=320; canvas.height=96;
              const ctx=canvas.getContext('2d');
              ctx.fillStyle='white'; ctx.fillRect(0,0,320,96);
              ctx.fillStyle='black'; ctx.font='bold 56px Arial'; ctx.fillText(text,32,68);
              const payload=await send(id,'predict',{sources:[{imageBitmap:await createImageBitmap(canvas)}]});
              if (payload.fallback) return 'web';
              return payload[0].items.map(item=>item.text).join('').replace(/\s/g,'');
            };
            """);
        var init = await Evaluate(core, """
            send(1,'init',{options:{pipelineConfig:{
              pipelineName:'OCR',raw:{use_doc_preprocessor:false,use_textline_orientation:false},
              pipelineBatchSize:1,textDetectionBatchSize:1,textRecognitionBatchSize:1,
              modelSelection:{textDetectionModelName:'PP-OCRv6_tiny_det',textRecognitionModelName:'PP-OCRv6_small_rec'},
              assets:{det:{url:'blob:'+location.origin+'/det'},rec:{url:'blob:'+location.origin+'/rec'}}
            }}}).then(r=>({backend:r.summary?.backend,dict:r.modelConfig?.rec?.charDict?.length}))
            """);
        if (init.GetProperty("backend").GetString() != "native" || init.GetProperty("dict").GetInt32() != 18709)
            throw new Exception("网页初始化元数据不匹配");
        AssertNoPreload();
    }

    internal static async Task Run(CoreWebView2 core, bool fallback)
    {
        await Initialize(core);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var pair = await Evaluate(core, """
            Promise.all([predict(2,'123456'),predict(3,'789012')]).then(([a,b])=>({a,b}))
            """);
        timer.Stop();
        await core.ExecuteScriptAsync("worker.terminate()");
        if (LoadCount() != 1 || pair.GetProperty("a").GetString() != (fallback ? "web" : "123456") ||
            pair.GetProperty("b").GetString() != (fallback ? "web" : "789012"))
            throw new Exception($"首批请求异常 {pair}，加载次数 {LoadCount()}");
        Console.WriteLine($"PASS OCR init, one model load, two requests {pair}, {timer.ElapsedMilliseconds} ms");
    }
}

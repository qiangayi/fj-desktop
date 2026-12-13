using System;
using System.Threading;
using System.Windows;

namespace MapleLog.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 线程池收敛：OCR/抓帧任务爆发时会自动扩容大量线程，
        // 之后长期保持不收缩（143 线程的来源）。设最小值=CPU 数，
        // 限制并发扩张，超出部分排队执行。
        var cores = Environment.ProcessorCount;
        ThreadPool.SetMinThreads(cores, cores);
    }
}

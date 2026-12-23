using System.Windows.Forms;

namespace CursorFade;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = SelfTest.Run();
            return;
        }

        // 诊断用：检查 GitHub 更新通道是否可用（写日志后退出）
        if (args.Any(a => a.Equals("--updatecheck", StringComparison.OrdinalIgnoreCase)))
        {
            var info = Updater.FetchLatestAsync().GetAwaiter().GetResult();
            if (info == null)
            {
                Log.Write($"[更新检查] 失败（当前 v{Updater.CurrentVersionText}）");
                Environment.ExitCode = 1;
            }
            else
            {
                Log.Write($"[更新检查] 当前 v{Updater.CurrentVersionText}，最新 {info.Tag}（{info.AssetName ?? "无资源"}）");
                Environment.ExitCode = 0;
            }
            return;
        }

        // 单实例：优先用 Global\ 阻止跨会话重复运行（Local\ 只在同一会话内互斥）
        Mutex mutex;
        bool created;
        try
        {
            mutex = new Mutex(true, @"Global\CursorFade.SingleInstance", out created);
        }
        catch (UnauthorizedAccessException)
        {
            mutex = new Mutex(true, @"Local\CursorFade.SingleInstance", out created);
        }
        if (!created)
        {
            Log.Write("已有实例在运行，本次启动跳过");
            mutex.Dispose();
            return;
        }

        using (mutex)
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            AppDomain.CurrentDomain.ProcessExit += (_, _) => SafeRestore();
            AppDomain.CurrentDomain.UnhandledException += (_, _) => SafeRestore();

            Log.Write($"启动 v{Updater.CurrentVersionText}（光标尺寸 {CursorMetrics.DesiredSize}px）");
            Application.Run(new TrayContext());
            SafeRestore();
        }
    }

    private static void SafeRestore()
    {
        try
        {
            CursorFader.Restore();
        }
        catch
        {
            // 退出路径
        }
    }
}

using System.Threading;
using System.Windows;

namespace CampusAP.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    /// <summary>单实例信号：第二个实例 Set 它并退出；首实例后台等待并唤醒窗口</summary>
    public static EventWaitHandle? RestoreSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 全局异常钩子：任何崩溃先落日志（此前只能靠 Windows 事件日志 1026 反查）
        DispatcherUnhandledException += (_, e) =>
            Core.Logging.Log.Error("UI未处理异常: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Core.Logging.Log.Error("致命异常: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Core.Logging.Log.Error("未观察任务异常: " + e.Exception);
            e.SetObserved();
        };

        Core.Logging.Log.Trim();
        Core.Logging.Log.Info($"应用启动 v{GetType().Assembly.GetName().Version}（管理员={new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)}）");
        Services.ThemeManager.Apply(Services.AppSettings.Load().DarkMode);

        // 提权重启（--start-engine / --repair-wlan）时旧实例可能还在退出中：短暂等待接管，
        // 否则会撞上"信号已存在"而 Set+退出，表现为"以管理员重启后什么都没发生"。
        // 普通双开：立即唤醒已有实例并退出。
        var args = Environment.GetCommandLineArgs();
        var isAdminRestart = args.Contains("--start-engine") || args.Contains("--repair-wlan");
        for (var attempt = 0; ; attempt++)
        {
            RestoreSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "CampusAP_RestoreSignal", out var createdNew);
            if (createdNew) break; // 成为首实例

            if (!isAdminRestart || attempt >= 25) // 等了 5 秒仍接管失败：按普通双开处理
            {
                RestoreSignal.Set();
                Shutdown();
                return;
            }
            RestoreSignal.Dispose();
            Thread.Sleep(200);
        }

        // 提权修复：重启 WLAN AutoConfig 服务，复位睡眠导致的 SoftAP 状态机卡死（8010/1168）
        if (args.Contains("--repair-wlan"))
        {
            Core.Logging.Log.Info("提权实例：执行 WLAN 服务复位");
            RunWlanServiceRepair();
        }

        // 这里直接 Shutdown 且不创建主窗口——StartupUri 已移除，主窗口只在首实例路径手动创建，
        // 否则会出现"未显示就被关闭"的窗口，OnClosing 里的对话框设置 Owner 会崩。
        base.OnStartup(e);
        new MainWindow().Show();
    }

    /// <summary>提权实例执行：重启 WLAN/热点相关服务，复位卡死的 SoftAP 状态机。
    /// 实测（2026-11-28）：仅重启 WlanSvc 不清 InTransition——状态机在 icssvc（移动热点服务）里，
    /// 必须三件套一起重启。</summary>
    private static void RunWlanServiceRepair()
    {
        try
        {
            Core.Logging.Log.Info("提权修复：开始重启 icssvc / SharedAccess / WlanSvc");
            // 停止顺序：先热点与 ICS，再 WLAN 底层
            StopServiceIfExists("icssvc", 15);
            StopServiceIfExists("SharedAccess", 10);
            StopServiceIfExists("WlanSvc", 15);

            // 启动顺序：底层先行，依赖自动拉起
            StartServiceAndWait("WlanSvc", 20);
            StartServiceAndWait("SharedAccess", 15);
            StartServiceAndWait("icssvc", 20);
            Thread.Sleep(3000); // 驱动重初始化
            Core.Logging.Log.Info("提权修复：服务三件套已重启完成");
        }
        catch (Exception ex)
        {
            Core.Logging.Log.Error("提权修复 WLAN 失败：" + ex);
        }
    }

    private static void StopServiceIfExists(string name, int timeoutSec)
    {
        try
        {
            using var sc = new System.ServiceProcess.ServiceController(name);
            if (sc.Status != System.ServiceProcess.ServiceControllerStatus.Running) return;
            sc.Stop();
            sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(timeoutSec));
            Core.Logging.Log.Info($"提权修复：{name} 已停止");
        }
        catch (Exception ex)
        {
            Core.Logging.Log.Warn($"停止服务 {name} 未成功（继续流程）：{ex.Message}");
        }
    }

    private static void StartServiceAndWait(string name, int timeoutSec)
    {
        try
        {
            using var sc = new System.ServiceProcess.ServiceController(name);
            if (sc.Status == System.ServiceProcess.ServiceControllerStatus.Running) return;
            sc.Start();
            sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, TimeSpan.FromSeconds(timeoutSec));
            Core.Logging.Log.Info($"提权修复：{name} 已启动");
        }
        catch (Exception ex)
        {
            Core.Logging.Log.Warn($"启动服务 {name} 未成功（继续流程）：{ex.Message}");
        }
    }
}

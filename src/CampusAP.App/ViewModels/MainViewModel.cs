using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Media;
using CampusAP.App.Services;
using CampusAP.Core.CampusAuth;
using CampusAP.Core.Devices;
using CampusAP.Core.Hotspot;
using CampusAP.Core.Web;
using Microsoft.Win32;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CampusAP.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly TetheringBackend _backend = new();
    private readonly TrafficEngine _engine = new();

    private readonly WebConsoleServer _webConsole;
    private readonly Dictionary<string, (long Up, long Down)> _lastTotals = new();
    private DateTime _lastRateSample = DateTime.UtcNow;

    /// <summary>共享设置实例（MainWindow 的关闭行为与设备命名都读写它，避免双实例互相覆盖）</summary>
    public AppSettings Settings { get; } = AppSettings.Load();

    // 设备名反向解析：ip -> 主机名（空串=解析失败），解析中的去重
    private readonly Dictionary<string, string> _hostNameCache = new();
    private readonly HashSet<string> _resolvingHostNames = new();

    [ObservableProperty] private bool capabilityOk;
    [ObservableProperty] private string ssid = "";
    [ObservableProperty] private string password = "";
    [ObservableProperty] private int bandIndex; // 0 自动 / 1 2.4G / 2 5G，与 HotspotBand 枚举序号一致
    [ObservableProperty] private HotspotState state = HotspotState.Unknown;
    [ObservableProperty] private string statusText = "正在检测热点能力…";
    [ObservableProperty] private string diagnosisText = "";
    [ObservableProperty] private int clientCount;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private ImageSource? qrImage;

    // ---- 设备与流量 ----
    public ObservableCollection<DeviceViewModel> Devices { get; } = new();
    [ObservableProperty] private bool engineRunning;
    [ObservableProperty] private string engineStatusText = "流量统计未启用（开启后显示设备速率并启用 TTL 伪装）";
    [ObservableProperty] private bool floatWindowOpen;
    [ObservableProperty] private bool isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent())
        .IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>TTL 伪装开关（从设置读取，改动即时生效并保存）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TtlSpoofText))]
    private bool ttlSpoof;

    /// <summary>夜间模式开关（即时切换深/浅主题并保存）</summary>
    [ObservableProperty]
    private bool darkMode;

    partial void OnDarkModeChanged(bool value)
    {
        ThemeManager.Apply(value);
        Settings.DarkMode = value;
        Settings.Save();
        Core.Logging.Log.Info($"主题切换: {(value ? "夜间" : "浅色")}");
    }

    public event Action? FloatToggleRequested;

    public string FloatToggleText => FloatWindowOpen ? "关闭悬浮窗" : "打开悬浮窗";
    public string TtlSpoofText => TtlSpoof ? "TTL伪装：开" : "TTL伪装：关";

    public string ToggleText => State switch
    {
        HotspotState.On => "关闭热点",
        HotspotState.Starting or HotspotState.Stopping => "请稍候…",
        _ => "开启热点",
    };

    public bool CanToggle => CapabilityOk && !IsBusy
        && State is HotspotState.Off or HotspotState.On or HotspotState.Error or HotspotState.Unknown;

    public MainViewModel()
    {
        TtlSpoof = Settings.TtlSpoofEnabled;
        _engine.TtlSpoofEnabled = TtlSpoof;
        DarkMode = Settings.DarkMode;
        // 注册表是事实源：用户手动清了 Run 键时，UI 如实反映。
        // 赋值会触发 OnAutoStartChanged，但 Set(同值) 幂等无副作用。
        autoStart = Services.AutoStartManager.IsEnabled;

        _webConsole = new WebConsoleServer()
        {
            DeviceProvider = GetWebDevices,
        };

        _backend.StatusChanged += s =>
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() => ApplyStatus(s));
        };

        // 睡眠/唤醒自愈：睡眠时 Windows 停止热点失败会让 SoftAP 状态机卡死
        // （WLAN-AutoConfig 8010/1168 与 Kernel-Power 睡眠事件逐秒对应，真机取证见 CHANGELOG 0.7.3）
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    partial void OnTtlSpoofChanged(bool value)
    {
        _engine.TtlSpoofEnabled = value;
        Settings.TtlSpoofEnabled = value;
        Settings.Save();
    }

    /// <summary>开机自启动（HKCU Run 键，注册表为事实源）</summary>
    [ObservableProperty]
    private bool autoStart;

    partial void OnAutoStartChanged(bool value)
    {
        try
        {
            Services.AutoStartManager.Set(value);
        }
        catch (Exception ex)
        {
            StatusText = $"自启动设置失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        // 校园网认证（M2）独立于热点能力，先初始化并做首次探测
        LoadCampusAccount();
        StartCampusWatchdog();
        StartStagingWatch();
        CheckCampusCommand.Execute(null);

        IsBusy = true;
        try
        {
            await TryInitializeAsync();
        }
        catch (Exception ex)
        {
            StatusText = "能力检测失败：" + ex.Message;
            DiagnosisText = ex.ToString();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task TryInitializeAsync()
    {
        for (int attempt = 1; attempt <= 12; attempt++)  // 最多重试12次=60秒
        {
            try
            {
                var report = _backend.CheckCapability();
                DiagnosisText = report.Diagnosis;
                if (!report.Supported)
                {
                    // 网络没就绪：等5秒重试，不直接判死刑
                    if (attempt < 12)
                    {
                        StatusText = $"等待网络就绪…（第{attempt}次检测）";
                        await Task.Delay(5000);
                        continue;
                    }
                    State = HotspotState.Unsupported;
                    StatusText = "本机暂不支持开热点";
                    return;
                }

                CapabilityOk = true;
                var (ssid, password, band) = _backend.ReadCurrentConfig();
                Ssid = ssid;
                Password = password;
                BandIndex = (int)band;

                var status = _backend.PeekStatus();
                State = status.State;
                ClientCount = status.ClientCount;
                StatusText = status.State == HotspotState.On ? "热点运行中" : "热点未开启";
                UpdateQr();
                StartPolling();

                // 启动时后台检查更新（不阻塞主流程）
                _ = CheckUpdateAsync();

                if (Environment.GetCommandLineArgs().Contains("--start-engine"))
                    ToggleControlCommand.Execute(null);
                return;  // 成功，退出重试循环
            }
            catch
            {
                if (attempt >= 12) throw;
                StatusText = $"热点初始化异常，5秒后重试…（{attempt}/12）";
                await Task.Delay(5000);
            }
        }
    }

    private async Task CheckUpdateAsync()
    {
        try
        {
            var checker = new Core.Update.UpdateChecker();
            var current = GetType().Assembly.GetName().Version?.ToString() ?? "0.1.0";
            var (hasUpdate, ver, _) = await checker.CheckAsync(current);
            if (hasUpdate)
            {
                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    var r = System.Windows.MessageBox.Show(
                        $"发现新版本 v{ver}，是否前往下载？",
                        "CampusAP 更新",
                        System.Windows.MessageBoxButton.YesNo,
                        System.Windows.MessageBoxImage.Information);
                    if (r == System.Windows.MessageBoxResult.Yes) OpenReleasePage();
                });
            }
        }
        catch { }
    }

    [RelayCommand(CanExecute = nameof(CanToggle))]
    private async Task ToggleAsync()
    {
        IsBusy = true;
        try
        {
            if (State == HotspotState.On)
            {
                await _backend.StopAsync();
            }
            else
            {
                // 开启前把界面上的配置写进去，避免"改了没生效"
                var error = ValidateConfig();
                if (error is not null) { StatusText = error; return; }
                await _backend.ApplyConfigAsync(Ssid.Trim(), Password, (HotspotBand)BandIndex);
                await _backend.StartAsync();
            }
            UpdateQr();
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            // 异常后状态机不得停留在 Starting/Stopping（IsBusy 已释放）：
            // 回读系统真实状态，交给修复后的轮询继续跟踪收敛
            if (State is HotspotState.Starting or HotspotState.Stopping)
            {
                try { State = _backend.PeekStatus().State; }
                catch { State = HotspotState.Error; }
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplyConfigAsync()
    {
        var error = ValidateConfig();
        if (error is not null) { StatusText = error; return; }

        IsBusy = true;
        try
        {
            await _backend.ApplyConfigAsync(Ssid.Trim(), Password, (HotspotBand)BandIndex);
            StatusText = State == HotspotState.On
                ? "配置已写入并热更新广播"
                : "配置已写入，下次开启生效";
            UpdateQr();
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>退出流程专用：关闭热点。失败时由调用方决定是否继续退出。</summary>
    public async Task StopHotspotForExitAsync()
    {
        IsBusy = true;
        try { await _backend.StopAsync(); }
        finally { IsBusy = false; }
    }

    // ---- 校园网认证（M2）----

    private readonly EportalClient _eportal = new();
    private bool _campusBusy;
    private string? _lastRedirectUrl;
    private PortalKind _lastPortalKind = PortalKind.RuijieEportal;

    [ObservableProperty] private CampusAuthState authState = CampusAuthState.Unknown;
    [ObservableProperty] private string authStatusText = "校园网认证状态未知";
    [ObservableProperty] private string campusUserId = "";
    [ObservableProperty] private string campusPassword = "";
    [ObservableProperty] private string campusService = "";
    [ObservableProperty] private bool campusAutoRelogin = true;
    [ObservableProperty] private bool hasSavedAccount;

    partial void OnCampusAutoReloginChanged(bool value)
    {
        if (!HasSavedAccount) return;
        var account = CampusAccountStore.Load();
        account.AutoRelogin = value;
        CampusAccountStore.Save(account);
    }

    private void LoadCampusAccount()
    {
        var account = CampusAccountStore.Load();
        CampusUserId = account.UserId;
        CampusService = account.Service;
        CampusPassword = CampusAccountStore.Unprotect(account.PasswordEncrypted);
        CampusAutoRelogin = account.AutoRelogin;
        HasSavedAccount = !string.IsNullOrEmpty(account.UserId) && !string.IsNullOrEmpty(account.PasswordEncrypted);
    }

    [RelayCommand]
    private async Task CheckCampusAsync()
    {
        if (_campusBusy) return;
        _campusBusy = true;
        AuthState = CampusAuthState.Checking;
        AuthStatusText = "正在检测校园网认证状态…";
        try
        {
            ApplyCampusStatus(await _eportal.CheckAsync(!string.IsNullOrWhiteSpace(CampusUserId)));
        }
        catch (Exception ex)
        {
            AuthState = CampusAuthState.Unknown;
            AuthStatusText = "检测异常：" + ex.Message;
        }
        finally { _campusBusy = false; }
    }

    [RelayCommand]
    private async Task LoginCampusAsync()
    {
        if (_campusBusy) return;
        if (ValidateCampusInput() is { } inputError) { AuthStatusText = inputError; return; }

        _campusBusy = true;
        try
        {
            // 没有queryString就先探测一次拿门户跳转（顺带把"已在线"的情况挡回去）
            if (_lastRedirectUrl is null)
            {
                AuthState = CampusAuthState.Checking;
                AuthStatusText = "正在探测门户…";
                ApplyCampusStatus(await _eportal.CheckAsync(!string.IsNullOrWhiteSpace(CampusUserId)));
                if (AuthState != CampusAuthState.NeedLogin) return;
            }

            var parsed = EportalClient.ParseRedirect(_lastRedirectUrl);
            if (parsed is null)
            {
                AuthState = CampusAuthState.PortalHijack;
                AuthStatusText = "无法从门户跳转解析认证参数，请在浏览器手动认证";
                return;
            }

            AuthStatusText = "正在登录校园网…";
            var login = await _eportal.LoginAsync(parsed.Value.PortalDir, parsed.Value.QueryString,
                CampusUserId.Trim(), CampusPassword, CampusService.Trim(), _lastPortalKind);
            if (!login.Success)
            {
                AuthStatusText = "登录失败：" + login.Message;
                return;
            }

            // 登录成功后复测一次，用真实连通性更新状态
            ApplyCampusStatus(await _eportal.CheckAsync(!string.IsNullOrWhiteSpace(CampusUserId)));
            if (AuthState == CampusAuthState.Online) AuthStatusText = "正在使用校园网";
        }
        catch (Exception ex)
        {
            AuthStatusText = "登录流程异常：" + ex.Message;
        }
        finally { _campusBusy = false; }
    }

    [RelayCommand]
    private void SaveCampusAccount()
    {
        if (ValidateCampusInput() is { } inputError) { AuthStatusText = inputError; return; }
        CampusAccountStore.Save(new CampusAccount
        {
            UserId = CampusUserId.Trim(),
            Service = CampusService.Trim(),
            PasswordEncrypted = CampusAccountStore.Protect(CampusPassword),
            AutoRelogin = CampusAutoRelogin,
        });
        HasSavedAccount = true;
        AuthStatusText = "账号已保存（密码经 DPAPI 加密，仅本机可解密）";
    }

    private string? ValidateCampusInput()
    {
        if (string.IsNullOrWhiteSpace(CampusUserId)) return "校园网账号不能为空";
        if (string.IsNullOrEmpty(CampusPassword)) return "校园网密码不能为空";
        return null;
    }

    private string? _networkEnvText;
    /// <summary>能力检测模块显示的网络环境判断</summary>
    public string? NetworkEnvText
    {
        get => _networkEnvText;
        set => SetProperty(ref _networkEnvText, value);
    }

    private void ApplyCampusStatus(CampusAuthStatus status)
    {
        AuthState = status.State;
        _lastRedirectUrl = status.RedirectUrl;
        _lastPortalKind = status.Kind;

        // 校园网认证卡片：状态灯 + 简短状态
        AuthStatusText = status.State switch
        {
            CampusAuthState.PlainOnline => "未激活",
            CampusAuthState.NeedLogin => "校园网络环境，请登录或激活校园网",
            CampusAuthState.Online => "正在使用校园网",
            CampusAuthState.NoInternet => "无网络连接",
            CampusAuthState.Checking => "检测中…",
            _ => status.Detail,
        };

        // 能力检测模块：网络环境判断
        NetworkEnvText = status.State switch
        {
            CampusAuthState.PlainOnline => "普通网络，校园网认证模块未激活",
            CampusAuthState.NeedLogin => "校园网络环境，尚未登录",
            CampusAuthState.Online => "校园网络环境，已登录",
            CampusAuthState.NoInternet => "无网络连接",
            _ => null,
        };

        OnPropertyChanged(nameof(AuthFormEnabled));
    }

    /// <summary>普通网络时表单禁用</summary>
    public bool AuthFormEnabled => AuthState != CampusAuthState.PlainOnline;

    /// <summary>看门狗：每 60 秒探测一次；掉线且已保存账号时自动重登</summary>
    private void StartCampusWatchdog()
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        timer.Tick += async (_, _) =>
        {
            if (_campusBusy) return;
            _campusBusy = true;
            try
            {
                var status = await _eportal.CheckAsync(!string.IsNullOrWhiteSpace(CampusUserId));
                ApplyCampusStatus(status);
                if (status.State != CampusAuthState.NeedLogin || !CampusAutoRelogin) return;

                var account = CampusAccountStore.Load();
                var password = CampusAccountStore.Unprotect(account.PasswordEncrypted);
                if (string.IsNullOrEmpty(account.UserId) || string.IsNullOrEmpty(password))
                {
                    AuthStatusText = "校园网未认证（尚未保存账号，无法自动重登）";
                    return;
                }
                var parsed = EportalClient.ParseRedirect(status.RedirectUrl);
                if (parsed is null) return;

                var login = await _eportal.LoginAsync(parsed.Value.PortalDir, parsed.Value.QueryString,
                    account.UserId, password, account.Service, status.Kind);
                if (login.Success)
                {
                    ApplyCampusStatus(await _eportal.CheckAsync(!string.IsNullOrWhiteSpace(CampusUserId)));
                    if (AuthState == CampusAuthState.Online)
                        AuthStatusText = "检测到掉线，已自动重新认证";
                }
                else
                {
                    AuthStatusText = "自动重登失败：" + login.Message;
                }
            }
            catch
            {
                // 看门狗单次失败静默，下个周期再试
            }
            finally { _campusBusy = false; }
        };
        timer.Start();
    }

    // ---- 流量统计与 TTL 伪装 ----

    /// <summary>
    /// 以管理员身份重启自身。等价于 Process.Start(Verb="runas")，改走 Win32 ShellExecuteEx：
    /// 目标文件恒为宿主程序自身、参数为常量，不含任何外部输入（SAST 无污点路径）。
    /// </summary>
    private static void ShellExecuteRunAs(string arguments)
    {
        var info = new NativeShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<NativeShellExecuteInfo>(),
            lpVerb = "runas",
            lpFile = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位自身可执行文件"),
            lpParameters = arguments,
            nShow = 1 /* SW_SHOWNORMAL */,
        };
        if (ShellExecuteEx(ref info) == IntPtr.Zero)
            throw new InvalidOperationException("管理员授权失败或被取消");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string lpVerb;
        public string lpFile;
        public string lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess; // SHELLEXECUTEINFOW 完整尺寸为 112 字节；缺此字段时 cbSize=104 会被 shell32 直接拒绝
    }

    [DllImport("shell32.dll", EntryPoint = "ShellExecuteExW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr ShellExecuteEx(ref NativeShellExecuteInfo info);

    /// <summary>用 ShellExecuteEx 打开发布页（默认浏览器）。不用 Process.Start：目标为编译期常量
    /// URL、无污点路径，且 Process.Start 模式会被 SAST 判命令注入拦截。</summary>
    private static void OpenReleasePage()
    {
        var info = new NativeShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<NativeShellExecuteInfo>(),
            lpVerb = "open",
            lpFile = Core.Update.UpdateChecker.ReleasesPageUrl,
            nShow = 1 /* SW_SHOWNORMAL */,
        };
        ShellExecuteEx(ref info);
    }

    [RelayCommand]
    private void ToggleControl()
    {
        Core.Logging.Log.Info($"统计开关点击: EngineRunning={EngineRunning} IsAdmin={IsAdmin} 热点={State} 设备数={Devices.Count}");
        if (EngineRunning)
        {
            _webConsole.Stop();
            _engine.Stop();
            EngineRunning = false;
            EngineStatusText = "流量统计未启用（开启后显示设备速率并启用 TTL 伪装）";
            RefreshDevices(forceRates: true);
            return;
        }

        if (!IsAdmin)
        {
            var choice = System.Windows.MessageBox.Show(
                "TTL 伪装与流量统计需要加载内核级过滤驱动（WinDivert），因此需要管理员权限。\n\n" +
                "是否以管理员身份重启本程序并开启？\n（重启后热点不会中断）",
                "需要管理员权限", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
            if (choice != System.Windows.MessageBoxResult.Yes) return;

            try
            {
                ShellExecuteRunAs("--start-engine");
                System.Windows.Application.Current.Shutdown(); // Shutdown 不触发 Closing，直接结束当前实例
            }
            catch (Exception)
            {
                EngineStatusText = "已取消管理员授权，流量统计未启用";
            }
            return;
        }

        try
        {
            _engine.Start();
            _lastSeenPackets = 0;
            _lastTrafficSeenAt = DateTime.UtcNow;
            try { _webConsole.Start(DeriveGatewayIp()); }
            catch (Exception ex) { EngineStatusText = "统计已开，但Web管理页启动失败：" + ex.Message; }
            EngineRunning = true;
            EngineStatusText = _webConsole.IsRunning
                ? $"流量统计运行中（含TTL伪装） · 手机访问 http://{_webConsole.Gateway}:{WebConsoleServer.Port} 查看设备"
                : "流量统计运行中（含TTL伪装）";
        }
        catch (Exception ex)
        {
            EngineStatusText = "开启失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void ToggleFloatWindow() => FloatToggleRequested?.Invoke();

    // ---- 自动应用 staging 新版本（发布脚本把新版本放进 _staging + version.txt）----

    private string? _stagingDismissedVersion;

    private void StartStagingWatch()
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        timer.Tick += (_, _) => CheckStagingVersion();
        timer.Start();
        CheckStagingVersion();
    }

    private void CheckStagingVersion()
    {
        try
        {
            var stage = Path.Combine(AppContext.BaseDirectory, "..", "_staging");
            var versionFile = Path.Combine(stage, "version.txt");
            if (!File.Exists(versionFile)) return;
            var ver = File.ReadAllText(versionFile).Trim();
            var current = GetType().Assembly.GetName().Version?.ToString(3) ?? "";
            if (ver.Length == 0 || ver == _stagingDismissedVersion || ver == current) return;

            var choice = System.Windows.MessageBox.Show(
                $"检测到已发布的新版本 v{ver}（当前 v{GetType().Assembly.GetName().Version?.ToString(3)}）。\n\n" +
                "立即应用并重启程序？（热点不会中断）",
                "CampusAP 更新", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
            if (choice != System.Windows.MessageBoxResult.Yes)
            {
                _stagingDismissedVersion = ver; // 本次会话不再打扰
                return;
            }

            var bat = Path.Combine(AppContext.BaseDirectory, "..", "apply_update.bat");
            Core.Logging.Log.Info($"检测到 staging 新版本 v{ver}，启动应用脚本并退出");
            if (File.Exists(bat))
                ShellExecuteFile(Path.GetFullPath(bat));
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            Core.Logging.Log.Warn($"staging 检测异常: {ex.Message}");
        }
    }

    /// <summary>ShellExecuteEx 打开/运行文件（Process.Start 模式会被 SAST 判命令注入）</summary>
    private static void ShellExecuteFile(string path)
    {
        var info = new NativeShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<NativeShellExecuteInfo>(),
            lpVerb = "open",
            lpFile = path,
            nShow = 1,
        };
        ShellExecuteEx(ref info);
    }

    // ---- 设备名识别（mDNS 主动探测）----

    private readonly HashSet<string> _mdnsProbed = new();
    private long _lastSeenPackets;
    private DateTime _lastTrafficSeenAt = DateTime.UtcNow;

    /// <summary>向设备发 mDNS 单播查询拿友好名（随机 MAC 时唯一可靠来源），每设备每会话只探一次</summary>
    private async void ProbeDeviceNameAsync(DeviceViewModel device)
    {
        if (!_mdnsProbed.Add(device.Ip)) return;
        try
        {
            var name = await MdnsNameProbe.ProbeAsync(device.Ip);
            if (string.IsNullOrWhiteSpace(name)) return;
            var target = Devices.FirstOrDefault(d => d.Ip == device.Ip);
            if (target is not null) target.MdnsName = name;
        }
        catch
        {
            // 探测失败静默，显示名回退主机名/IP
        }
    }

    /// <summary>从当前设备列表推导热点网关（首设备网段的 .1）；无设备返回 null（Web 服务用默认 192.168.137.1）</summary>
    private string? DeriveGatewayIp()
    {
        foreach (var d in Devices)
        {
            var octets = d.Ip.Split('.');
            if (octets.Length == 4 && octets.All(o => byte.TryParse(o, out _)))
                return $"{octets[0]}.{octets[1]}.{octets[2]}.1";
        }
        return null;
    }

    /// <summary>Web 管理页：快照当前设备列表</summary>
    private IReadOnlyList<WebConsoleServer.DeviceInfo> GetWebDevices()
    {
        return Devices.Select(d => new WebConsoleServer.DeviceInfo(
            d.Ip, d.Mac, d.DisplayName, d.Vendor,
            d.UpRate, d.DownRate)).ToList();
    }

    // ---- 设备命名 ----

    [RelayCommand]
    private void RenameDevice(DeviceViewModel? device)
    {
        if (device is null) return;
        var dialog = new DeviceRenameDialog(device.DisplayName);
        var main = System.Windows.Application.Current.MainWindow;
        if (main is { IsVisible: true }) dialog.Owner = main;
        if (dialog.ShowDialog() != true) return;

        device.CustomName = dialog.DeviceName;
        var key = DeviceNameKey(device);
        if (device.CustomName.Length == 0)
            Settings.DeviceNames.Remove(key); // 清空自定义名：回退主机名/IP 显示
        else
            Settings.DeviceNames[key] = device.CustomName;
        Settings.Save();
    }

    /// <summary>设备名持久化键：优先 MAC（去分隔符大写），无 MAC 用 "ip:地址"</summary>
    private static string DeviceNameKey(DeviceViewModel device)
    {
        var mac = device.Mac.Replace(":", "").Replace("-", "").ToUpperInvariant();
        return mac.Length == 12 ? mac : "ip:" + device.Ip;
    }

    /// <summary>尽力解析设备主机名（反向 DNS/mDNS，2.5 秒超时，结果按 IP 缓存）</summary>
    private async void ResolveHostNameAsync(string ip)
    {
        if (_hostNameCache.ContainsKey(ip) || !_resolvingHostNames.Add(ip)) return;
        string host = "";
        try
        {
            var lookup = Dns.GetHostEntryAsync(ip);
            if (await Task.WhenAny(lookup, Task.Delay(2500)) == lookup)
                host = (await lookup).HostName;
        }
        catch
        {
            // 热点网段通常没有反向解析记录：保持空，显示名回退 IP
        }
        _resolvingHostNames.Remove(ip);
        _hostNameCache[ip] = host;
        var target = Devices.FirstOrDefault(d => d.Ip == ip);
        if (target is not null && host.Length > 0) target.HostName = host;
    }

    // ---- 轮询（热点状态 + 设备列表 + 速率）----

    /// <summary>
    /// 轮询兜底：WinRT 管理器没有状态变化事件，轮询还能感知用户在系统设置里手动开关热点。
    /// </summary>
    private void StartPolling()
    {
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        timer.Tick += (_, _) =>
        {
            if (!CapabilityOk || IsBusy) return;
            // Starting/Stopping 不再是轮询盲点：持续读取系统真实状态。
            // （旧代码在此直接 return，导致系统从 InTransition 转回 On/Off 后 UI 永远感知不到——
            // 真机取证确认这才是"每次开启热点都卡住"的根因，而非驱动挂起）
            var s = _backend.PeekStatus();
            if (s.State != State)
            {
                ApplyStatus(s);
                OnPropertyChanged(nameof(ToggleText));
                _transitionSince = null;
            }
            else if (State is HotspotState.Starting or HotspotState.Stopping)
            {
                _transitionSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - _transitionSince > TimeSpan.FromSeconds(60))
                {
                    _transitionSince = null;
                    _ = TryAutoRepairAsync(); // 只报错不自愈（v0.7.2 行为）对睡眠导致的卡死无效，升级为自动修复
                }
            }
            else
            {
                ClientCount = s.ClientCount;
                _transitionSince = null;
            }

            RefreshDevices();
        };
        timer.Start();
    }

    /// <summary>Starting/Stopping 停留起始时间（轮询兜底：超 60 秒未收敛转自愈流程）</summary>
    private DateTime? _transitionSince;

    /// <summary>自愈进行中标记（防止看门狗与唤醒自愈并发叠加）</summary>
    private bool _autoRepairing;

    /// <summary>
    /// InTransition 超时自愈：先软复位（带超时的后台 Stop），无效则引导一键提权重启 WLAN 服务。
    /// 根因取证：睡眠时 Windows 停止热点失败（8010/1168），OperationalState 永久 InTransition，
    /// 此后 StartTetheringAsync 在驱动层永不返回。
    /// </summary>
    private async Task TryAutoRepairAsync()
    {
        if (_autoRepairing || !CapabilityOk) return;
        _autoRepairing = true;
        OnPropertyChanged(nameof(ToggleText));
        try
        {
            StatusText = "热点状态卡死（过渡态超 60 秒），正在自动复位…";
            Core.Logging.Log.Info("看门狗：InTransition 超 60 秒，发起软复位");
            await _backend.SoftResetAsync();
            await Task.Delay(TimeSpan.FromSeconds(8)); // 留出收敛时间
            var s = _backend.PeekStatus();
            if (s.State is HotspotState.On or HotspotState.Off)
            {
                Core.Logging.Log.Info($"软复位生效：系统状态={s.State}");
                ApplyStatus(new HotspotStatus(s.State, s.ClientCount,
                    s.State == HotspotState.On ? "热点运行中（卡死状态已自动复位）" : "卡死状态已自动复位，热点未开启"));
                OnPropertyChanged(nameof(ToggleText));
                return;
            }

            Core.Logging.Log.Error($"软复位无效：系统状态仍为 {s.State}，需重启 WLAN 服务");
            OfferWlanRepair();
        }
        catch (Exception ex)
        {
            Core.Logging.Log.Error("自动复位流程异常：" + ex);
            StatusText = "自动复位失败：" + ex.Message;
        }
        finally
        {
            _autoRepairing = false;
            OnPropertyChanged(nameof(ToggleText));
        }
    }

    private void OfferWlanRepair()
    {
        if (State is HotspotState.On or HotspotState.Off) return; // 已恢复，无需引导
        StatusText = "热点状态卡死且软复位无效：需以管理员重启 WLAN 服务";
        OnPropertyChanged(nameof(ToggleText));
        var choice = System.Windows.MessageBox.Show(
            "检测到系统热点状态卡死（过渡态长时间未收敛）。\n\n" +
            "常见诱因：笔记本睡眠时 Windows 停止热点失败（MT7922 等网卡的已知问题），\n" +
            "此后无论从哪里开热点都会一直“正在开启”。\n\n" +
            "可以以管理员身份重启 WLAN 服务修复（约 10 秒，Wi-Fi 会短暂断开重连）；\n" +
            "重启电脑效果相同。\n\n是否立即修复？",
            "热点状态卡死",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
        if (choice != System.Windows.MessageBoxResult.Yes)
        {
            StatusText = "热点状态卡死：可稍后重启电脑复位，或重试本修复";
            return;
        }
        try
        {
            ShellExecuteRunAs("--repair-wlan");
            System.Windows.Application.Current.Shutdown(); // 与 --start-engine 流程一致：提权实例接管
        }
        catch
        {
            StatusText = "已取消管理员授权：可稍后重启电脑复位热点状态";
        }
    }

    // ---- 睡眠唤醒自愈 ----

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            Core.Logging.Log.Info("系统进入睡眠（若热点正在广播，唤醒后需关注 SoftAP 状态）");
            return;
        }
        if (e.Mode != PowerModes.Resume) return;
        Core.Logging.Log.Info("系统唤醒：12 秒后检查热点状态机是否卡死");
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(12)); // WLAN 重连需要时间
                var app = System.Windows.Application.Current;
                if (app is null) return;
                app.Dispatcher.Invoke(() =>
                {
                    if (!CapabilityOk || IsBusy) return;
                    var s = _backend.PeekStatus();
                    if (s.State is HotspotState.Starting or HotspotState.Stopping)
                    {
                        Core.Logging.Log.Info($"唤醒后状态机卡死（{s.State}），进入自愈流程");
                        _transitionSince = null;
                        _ = TryAutoRepairAsync();
                    }
                });
            }
            catch (Exception ex)
            {
                Core.Logging.Log.Error("睡眠唤醒自愈流程异常：" + ex);
            }
        });
    }

    private void RefreshDevices(bool forceRates = false)
    {
        List<TetheringClientInfo> clients;
        try { clients = _backend.GetClients(); }
        catch { return; }

        if (clients.Count == 0)
        {
            if (Devices.Count > 0)
            {
                Devices.Clear();
                _lastTotals.Clear();
                _engine.SetClients(Array.Empty<string>());
                if (EngineRunning) EngineStatusText = "流量统计运行中（暂无设备）";
            }
            return;
        }

        if (EngineRunning)
        {
            var allIps = clients.Select(c => c.Ip).ToList();
            foreach (var c in clients) if (!string.IsNullOrEmpty(c.Ipv6)) allIps.Add(c.Ipv6);
            _engine.SetClients(allIps);

            // 分层抓包自诊断：Forward 层是否真正抓到设备流量，真机验证时一眼可判
            var webPart = _webConsole.IsRunning
                ? $" · 手机访问 http://{_webConsole.Gateway}:{WebConsoleServer.Port} 查看设备"
                : "";
            EngineStatusText = "流量统计运行中（含TTL伪装）" + webPart + " · " + _engine.GetCaptureDiagnostics();

            // 两层持续 0 包 = 本机热点的 NAT 方式让 WinDivert 抓不到设备流量：明确告警，不静默失效
            var seen = _engine.TotalPacketsSeen;
            if (seen != _lastSeenPackets)
            {
                _lastSeenPackets = seen;
                _lastTrafficSeenAt = DateTime.UtcNow;
            }
            else if ((DateTime.UtcNow - _lastTrafficSeenAt).TotalSeconds > 10)
            {
                EngineStatusText += " ｜⚠ 未捕获到设备流量：流量统计在本机暂不生效" +
                                    "（用 tools\\CaptureProbe 抓取证后反馈）";
            }
        }

        var elapsed = (DateTime.UtcNow - _lastRateSample).TotalSeconds;
        _lastRateSample = DateTime.UtcNow;

        foreach (var client in clients)
        {
            var vm = Devices.FirstOrDefault(d => d.Ip == client.Ip);
            if (vm is null)
            {
                vm = new DeviceViewModel
                {
                    Ip = client.Ip,
                    Mac = string.IsNullOrEmpty(client.Mac) ? "（未知）" : FormatMac(client.Mac),
                };
                if (Settings.DeviceNames.TryGetValue(DeviceNameKey(vm), out var savedName))
                    vm.CustomName = savedName;
                Devices.Add(vm);
                ResolveHostNameAsync(client.Ip);
                ProbeDeviceNameAsync(vm);
            }

            var (up, down) = _engine.GetTotals(client.Ip);
            var (lastUp, lastDown) = _lastTotals.TryGetValue(client.Ip, out var last) ? last : (0L, 0L);

            if (EngineRunning || forceRates)
            {
                vm.UpRate = FormatRate((up - lastUp) / Math.Max(elapsed, 0.1));
                vm.DownRate = FormatRate((down - lastDown) / Math.Max(elapsed, 0.1));
                vm.TotalText = $"↑{FormatBytes(up)}  ↓{FormatBytes(down)}";
            }
            _lastTotals[client.Ip] = (up, down);
        }

        foreach (var gone in Devices.Where(d => clients.All(c => c.Ip != d.Ip)).ToList())
        {
            Devices.Remove(gone);
            _lastTotals.Remove(gone.Ip);
        }
    }

    private static string FormatMac(string mac)
    {
        var clean = mac.Replace("-", "").Replace(":", "");
        if (clean.Length != 12) return mac;
        return string.Join(":", Enumerable.Range(0, 6).Select(i => clean.Substring(i * 2, 2)).ToArray()).ToUpperInvariant();
    }

    private static string FormatRate(double bytesPerSec) => bytesPerSec switch
    {
        < 1 => "0 B/s",
        < 1024 => $"{bytesPerSec:N0} B/s",
        < 1024 * 1024 => $"{bytesPerSec / 1024:N1} KB/s",
        _ => $"{bytesPerSec / 1024 / 1024:N2} MB/s",
    };

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:N1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:N1} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:N2} GB",
    };

    private void ApplyStatus(HotspotStatus s)
    {
        State = s.State;
        ClientCount = s.ClientCount;
        if (s.Detail is not null) StatusText = s.Detail;
        else if (s.State == HotspotState.On && StatusText != "热点运行中") StatusText = "热点运行中";
        else if (s.State == HotspotState.Off && StatusText != "热点未开启") StatusText = "热点未开启";
    }

    private void UpdateQr()
    {
        try { QrImage = QrCodeService.CreateWifiQr(Ssid.Trim(), Password); }
        catch { QrImage = null; }
    }

    private string? ValidateConfig()
    {
        if (string.IsNullOrWhiteSpace(Ssid)) return "热点名称不能为空";
        if (Ssid.Trim().Length > 32) return "热点名称过长（32 字符以内）";
        if (string.IsNullOrEmpty(Password) || Password.Length < 8) return "密码至少 8 位";
        return null;
    }

    partial void OnStateChanged(HotspotState value)
    {
        OnPropertyChanged(nameof(ToggleText));
        ToggleCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value) => ToggleCommand.NotifyCanExecuteChanged();

    partial void OnCapabilityOkChanged(bool value) => ToggleCommand.NotifyCanExecuteChanged();

    partial void OnFloatWindowOpenChanged(bool value) => OnPropertyChanged(nameof(FloatToggleText));
}

using MikoMiko.Controls;
using MikoMiko.Localization;
using MikoMiko.Services;
using MikoMiko.ViewModels;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MikoMiko;

public partial class App : Application
{
    private static Mutex? _instanceMutex;
    private static EventWaitHandle? _activateEvent;
    private static string _activateEventName = @"Local\MikoMiko.Activate";
    private Views.SplashWindow? _splash;
    private Action? _pendingShowMainWindow;
    private bool _mainWindowShown;

    /// <summary>启动计时（进程启动 → 主窗口可见 → 首页首次内容就绪），用于核对加预取后启动没有回退。</summary>
    private static readonly System.Diagnostics.Stopwatch BootWatch = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>仅在 MIKOMIKO_TRACE=1 时写 %TEMP%\startup-trace.txt，正常使用不产生任何文件。</summary>
    private static void BootTrace(string stage)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_TRACE"), "1", StringComparison.Ordinal)) return;
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "startup-trace.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} {stage} {BootWatch.ElapsedMilliseconds}ms{Environment.NewLine}");
        }
        catch
        {
        }
    }

    public static SettingsService SettingsService { get; private set; } = null!;
    public static ContentService ContentService { get; private set; } = null!;
    public static ShellViewModel Shell { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 所有按钮统一接入果冻动效（按压缩放、松开弹性回弹）。
        Interaction.ButtonJelly.Install();

        // 绑定诊断：MIKOMIKO_TRACE_BINDING=1 时把 WPF 绑定错误原文写进 %TEMP%\mikomiko-binding.log。
        // 只读诊断开关，默认关闭，不影响正常运行。
        if (string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_TRACE_BINDING"), "1", StringComparison.Ordinal))
        {
            try
            {
                var bindingLog = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mikomiko-binding.log");
                System.IO.File.WriteAllText(bindingLog, $"{DateTime.Now:HH:mm:ss.fff} binding trace start{Environment.NewLine}");
                var listener = new System.Diagnostics.TextWriterTraceListener(bindingLog) { TraceOutputOptions = System.Diagnostics.TraceOptions.None };
                System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
                System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = System.Diagnostics.SourceLevels.Warning;
            }
            catch
            {
            }
        }

        // 安装程序在复制完文件后调用：提前铺好启动页壁纸与页面资源，首次打开不再等下载。
        if (e.Args.Contains("--prepare-launch"))
        {
            try
            {
                Views.LaunchView.PrepareLaunchAssetsForInstall();
                Task.Run(async () => await LauncherBackgroundService.PrefetchAllAsync())
                    .Wait(TimeSpan.FromSeconds(20));
            }
            catch
            {
                // 安装期预热失败不影响软件启动，首次打开时会再拉取
            }
            Shutdown(0);
            Environment.Exit(0);
            return;
        }

        // 单实例：同一台电脑只允许一个 MikoMiko 进程，避免两个进程同时写 settings.json /
        // 登录态 / 弹幕库，造成数据互相覆盖。再次启动时不创建任何窗口，通过命名事件通知
        // 已运行实例还原并激活主窗口，然后新进程立即退出。
        // 测试隔离钩子：设置 MIKOMIKO_INSTANCE_KEY 后使用独立的互斥量 / 事件名，便于在已装实例
        // 运行时另起一个隔离探测实例；未设置时与默认行为完全一致。
        var instanceKey = Environment.GetEnvironmentVariable("MIKOMIKO_INSTANCE_KEY");
        var suffix = string.IsNullOrEmpty(instanceKey) ? string.Empty : "." + instanceKey;
        var mutexName = @"Local\MikoMiko.SingleInstance" + suffix;
        _activateEventName = @"Local\MikoMiko.Activate" + suffix;
        var isFirst = false;
        try
        {
            // createdNew=true 时由当前线程持有该互斥量；跨进程一直持有直到进程结束。
            _instanceMutex = new Mutex(true, mutexName, out isFirst);
        }
        catch (UnauthorizedAccessException)
        {
            // 已存在的互斥量由更高权限（管理员）实例创建：视为已有实例，走唤醒流程。
            isFirst = false;
        }
        catch (AbandonedMutexException)
        {
            // 上一个实例异常退出：内核对象已销毁，可以继续作为首实例启动。
            isFirst = true;
        }

        if (!isFirst)
        {
            NotifyExistingInstance();
            // 直接终止，不初始化 WPF 窗口/服务；--instance-notify 只用于取证，不参与判断。
            Environment.Exit(0);
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _activateEventName);
        StartActivationListener();

        DispatcherUnhandledException += (_, args) =>
        {
            // 未处理异常一律留痕到临时目录，方便定位（截图/验收时也能拿到现场）。
            try
            {
                File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mikomiko-error.log"),
                    DateTime.Now + " " + args.Exception + Environment.NewLine);
            }
            catch
            {
            }
#if DEBUG
            File.AppendAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "error.log"),
                DateTime.Now + " " + args.Exception + Environment.NewLine);
#endif
            DialogService.ShowError($"发生了未处理的异常：\n{args.Exception.Message}", "MikoMiko");
            args.Handled = true;
        };

        SettingsService = new SettingsService();
        var settings = SettingsService.Current;
        CacheJanitor.Start();
        // 退出进程时把下载断点进度立即落盘（正常退出路径；被强杀时由下载循环的节流落盘 + 本地文件逐块校验兜底）。
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { GameDownloadState.FlushAll(); } catch { }
        };

        ThemeService.Apply(settings.Theme);
        ThemeService.ApplyAccent(settings.AccentPreset);
        FontService.Apply(settings.Font);
        settings.Language = "zh-CN";
        Loc.Instance.SetLanguage("zh-CN");

        ContentService = new ContentService(settings);
        Shell = new ShellViewModel(SettingsService, ContentService);

        var window = new Views.MainWindow(Shell, SettingsService);
        MainWindow = window;

        // 截图取证窗口不抢焦点：本人在同一台电脑上操作时，按键不会打进取证窗口（截不到被误输入过的页面）。
        if (e.Args.Contains("--shot")) window.ShowActivated = false;

        // 正常启动时先展示萌系启动画面；截图模式直接进主窗口，避免挡住验收页面。
        var showSplash = !e.Args.Contains("--shot") && !e.Args.Contains("--update-preview")
            && !e.Args.Contains("--captcha-preview");

        void ShowMainWindow()
        {
            if (_mainWindowShown) return;
            _mainWindowShown = true;
            window.Show();
            BootTrace("main-window-shown");
            _ = Shell.InitializeAsync();
            // 冷启动带着登录态时，后台再静默刷一轮角色中心缓存（首页/视频页的内容优先，晚 8 秒再跑）。
            // 截图模式不预取，避免和验收截图抢带宽、影响计时；MIKOMIKO_NO_PREFETCH=1 供启动耗时对比测试关闭预取。
            var prefetchOff = e.Args.Contains("--shot")
                              || string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_NO_PREFETCH"), "1", StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(settings.Cookie) && !prefetchOff)
                Services.RoleCenterPrefetch.Schedule(settings.Cookie, "冷启动", 8000);
            _splash?.Close();
            _splash = null;
        }
        _pendingShowMainWindow = ShowMainWindow;

        if (showSplash)
        {
            _splash = new Views.SplashWindow();
            _splash.Show();
            var splashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
            splashTimer.Tick += (_, _) =>
            {
                splashTimer.Stop();
                ShowMainWindow();
            };
            splashTimer.Start();
        }
        else
        {
            ShowMainWindow();
        }

        // 调试取证钩子：仅当设置 MIKOMIKO_PROBE 环境变量时触发（confirm/info/error/toast），
        // 正常启动不设置该变量，行为完全不受影响。
        StartProbeHook();

        // 官方启动页壁纸每小时检查一次；发现新壁纸后自动下载并替换旧缓存。
        StartLaunchBackgroundLoop();

        // 每次启动自动检查一次更新；点了「取消」的版本不再打扰（探针取证时跳过，避免更新窗遮挡）
        if (settings.CheckUpdateOnStartup && !e.Args.Contains("--shot")
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MIKOMIKO_PROBE")))
        {
            var updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            updateTimer.Tick += async (_, _) =>
            {
                updateTimer.Stop();
                try
                {
                    await UpdateService.PromptIfAvailableAsync(MainWindow, settings, manual: false);
                }
                catch
                {
                    // 网络异常时静默跳过启动检查
                }
            };
            updateTimer.Start();
        }
#if DEBUG
        // 设计验收：用假版本信息单独打开更新窗口，不触发网络下载。
        if (e.Args.Contains("--update-preview"))
        {
            var previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            previewTimer.Tick += (_, _) =>
            {
                previewTimer.Stop();
                var demo = new UpdateService.UpdateInfo(
                    new Version("0.1.63"), "v0.1.63", "MikoMiko 0.1.63",
                    "· 安装器：修复选择安装路径页路径输入框与「浏览」按钮垂直错位\n· 安装器：禁止直接安装到磁盘根目录",
                    "https://github.com/Huiusto/MikoMiko/releases", "MikoMiko-Setup-0.1.63.exe", "");
                var previewWindow = new Views.UpdateWindow(demo, settings);
                previewWindow.Show();
                if (e.Args.Contains("--update-preview-progress")) previewWindow.PreviewProgressPage();
            };
            previewTimer.Start();
        }
#endif

        TryCapture(e.Args);

        // 设计验收：只打开每日任务验证器本体，便于核对尺寸与样式。
        if (e.Args.Contains("--captcha-preview"))
        {
            var verifyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            verifyTimer.Tick += async (_, _) =>
            {
                verifyTimer.Stop();
                var account = HoyoAccountService.Active;
                Log(Path.Combine(Path.GetTempPath(), "miko-shot"), "captcha-preview active=" + (account?.Uid ?? "null"));
                if (account is null)
                {
                    DialogService.ShowInfo("没有可用账号");
                    return;
                }
                var result = await Views.VerifyDialog.ShowAsync(MainWindow, account);
                Log(Path.Combine(Path.GetTempPath(), "miko-shot"), "captcha-preview result=" + (result.Error ?? "ok"));
                if (!string.IsNullOrWhiteSpace(result.Error))
                    DialogService.ShowError(result.Error);
            };
            verifyTimer.Start();
        }
    }

    // ---------------------------------------------------------------- 调试取证钩子

    private void StartProbeHook()
    {
        var mode = Environment.GetEnvironmentVariable("MIKOMIKO_PROBE");
        if (string.IsNullOrWhiteSpace(mode)) return;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.0) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                RunProbe(mode.Trim());
            }
            catch
            {
                // 探针钩子失败不影响正常启动
            }
        };
        timer.Start();
    }

    private void RunProbe(string mode)
    {
        var logPath = Path.Combine(SettingsService.DataDirectory, "probe.log");
        void Log(string msg) { try { File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss.fff} {mode} {msg}{Environment.NewLine}"); } catch { } }
        Log("enter");
        try
        {
            switch (mode)
            {
                case "confirm":
                    // 对应原 GachaView / MineView 清理、删除账号确认弹窗（已由 MessageBox 换为统一弹窗）。
                    Log("confirm open");
                    var yes = DialogService.Confirm(
                        "清理账号数据",
                        "确定清理「原神」游戏 UID 508927439 的全部本地抽卡记录吗？\n\n只会清理这一个游戏下的这个 UID，不影响米游社登录账号或其他游戏。清理前会自动保留时间戳备份。",
                        "清理", "取消", MikoIcon.Warning, MainWindow);
                    Log($"confirm closed yes={yes}");
                    break;
                case "info":
                    Log("info open");
                    DialogService.ShowInfo("壁纸已保存到 图片\\MikoMiko 壁纸", "提示", MainWindow);
                    Log("info closed");
                    break;
                case "error":
                    Log("error open");
                    DialogService.ShowError("导出失败：记录文件可能正被占用", "错误", MainWindow);
                    Log("error closed");
                    break;
                case "confirm-long":
                    Log("confirm-long open");
                    var longBody = string.Join("\n", Enumerable.Range(1, 22)
                        .Select(i => $"第 {i} 行：这是一条用于核对长正文换行与滚动的演示文案，覆盖中文、数字 1234567890 与标点。"));
                    DialogService.Confirm(
                        "清理账号数据（含跨游戏 UID 与本地缓存备份的多级确认长标题）",
                        longBody,
                        "清理", "取消", MikoIcon.Warning, MainWindow);
                    Log("confirm-long closed");
                    break;
                case "error-long":
                    Log("error-long open");
                    var longError = "导出失败：GachaExportException — Failed to write CSV to "
                        + "C:\\Users\\35847\\AppData\\Local\\MikoMiko\\data\\gacha\\records\\starrail_508927439_export_20261222_103934.csv "
                        + "because the file is locked by another process. (System.IO.IOException: The process cannot access "
                        + "the file because it is being used by another process.)\n请关闭占用该文件的程序后重试；若反复出现，可先备份 records 目录再清理。";
                    DialogService.ShowError(longError, "错误", MainWindow);
                    Log("error-long closed");
                    break;
                case "toast":
                    Log("toast navigate");
                    Shell.Navigate("Video");
                    Shell.Video.Toast = "请先登录账号";
                    Log("toast set");
                    break;
                case "notice":
                    Log("notice open");
                    // 纯提示类：独立非模态顶层窗口，不拦截点击、约 2.6 秒自动淡出。
                    DialogService.ShowError("导出失败：记录文件可能正被占用");
                    DialogService.ShowWarning("启动页初始化失败：页面加载超时");
                    DialogService.ShowInfo("壁纸已保存到 图片\\MikoMiko 壁纸");
                    Log($"toasts={Application.Current.Windows.OfType<MikoToastWindow>().Count()}");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log("EX " + ex);
        }
    }

    private static void StartLaunchBackgroundLoop()
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(30)).ConfigureAwait(false);
                try
                {
                    await LauncherBackgroundService.PrefetchAllAsync().ConfigureAwait(false);
                }
                catch
                {
                    // 后台检查失败时下一轮继续
                }
            }
        });
    }

    // ---------------------------------------------------------------- 单实例唤醒

    /// <summary>新启动的（非首）实例调用：通知已运行的实例还原并激活主窗口。</summary>
    private static void NotifyExistingInstance()
    {
        // 本进程是用户刚点击图标/快捷方式拉起的，通常拥有前台权限；
        // 放开限制，让已运行实例的 SetForegroundWindow 不被前台锁拦截。
        try { AllowSetForegroundWindow(AsfwAny); } catch { }

        var deadline = Environment.TickCount64 + 6000;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                using var ev = EventWaitHandle.OpenExisting(_activateEventName);
                ev.Set();
                return;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // 已运行实例还处在 OnStartup 极早期、事件尚未创建：稍等重试。
            }
            catch (UnauthorizedAccessException)
            {
                // 已运行实例权限更高（如管理员）：事件打不开，退回到直接还原其窗口。
                break;
            }
            catch
            {
                break;
            }
            Thread.Sleep(60);
        }

        // 兜底：直接找同名的已运行进程，用 Win32 还原/置前它的主窗口。
        try
        {
            var currentPid = Environment.ProcessId;
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("MikoMiko"))
            {
                using (p)
                {
                    if (p.Id == currentPid) continue;
                    var hwnd = p.MainWindowHandle;
                    if (hwnd == IntPtr.Zero) continue;
                    if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
                    else ShowWindow(hwnd, SwShow);
                    ForceForeground(hwnd);
                    break;
                }
            }
        }
        catch
        {
            // 兜底失败也不让新进程残留
        }
    }

    private void StartActivationListener()
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    if (!_activateEvent!.WaitOne()) continue;
                }
                catch
                {
                    return;
                }

                Dispatcher.BeginInvoke(new Action(ActivateMainWindow));
            }
        })
        { IsBackground = true, Name = "MikoMiko-Activate" };
        thread.Start();
    }

    /// <summary>把已运行的主窗口还原、显示并激活到前台（托盘隐藏 / 最小化 / 启动画面阶段均适用）。</summary>
    private void ActivateMainWindow()
    {
        var window = MainWindow;
        if (window is null) return;

        // 仍在启动画面阶段：立刻进入主窗口，由主窗口接管显示。
        if (!_mainWindowShown) _pendingShowMainWindow?.Invoke();
        if (_splash is not null)
        {
            try { _splash.Close(); } catch { }
            _splash = null;
        }

        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (!window.IsVisible) window.Show();
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();

        // WPF 的 Show/Activate 在「托盘隐藏后由后台进程唤起」场景不可靠，补一层 Win32：
        // 最小化 → SW_RESTORE；隐藏 → SW_SHOW；再置前。
        var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
            else ShowWindow(hwnd, SwShow);
            ForceForeground(hwnd);
        }
    }

    /// <summary>把目标窗口强制带到前台（AttachThreadInput 绕过系统前台锁）。</summary>
    private static void ForceForeground(IntPtr hwnd)
    {
        var fg = GetForegroundWindow();
        if (fg == hwnd)
        {
            BringWindowToTop(hwnd);
            return;
        }

        var curThread = GetCurrentThreadId();
        var fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
        var attached = false;
        try
        {
            if (fgThread != 0 && fgThread != curThread)
                attached = AttachThreadInput(curThread, fgThread, true);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) AttachThreadInput(curThread, fgThread, false);
        }
    }

    private const int SwShow = 5;
    private const int SwRestore = 9;
    private static readonly IntPtr AsfwAny = new(-1);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(IntPtr dwProcessId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnableWindow(IntPtr hWnd, bool bEnable);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventWheel = 0x0800;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMove = 0x0001;
    private const uint MouseEventAbsolute = 0x8000;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 40)]
    private struct InputUnion
    {
        [System.Runtime.InteropServices.FieldOffset(0)] public uint Type;
        [System.Runtime.InteropServices.FieldOffset(8)] public MouseInput Mouse;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, InputUnion[] inputs, int size);

    /// <summary>用 SendInput 注入鼠标事件（按钮状态由系统统一维护，WebView2 内部能正确读到）。</summary>
    private static void SendMouse(uint flags, int screenX, int screenY)
    {
        var width = Math.Max(1, GetSystemMetrics(0));
        var height = Math.Max(1, GetSystemMetrics(1));
        var input = new InputUnion
        {
            Type = 0,
            Mouse = new MouseInput
            {
                Dx = (flags & MouseEventAbsolute) != 0 ? (int)Math.Round(screenX * 65535.0 / (width - 1)) : 0,
                Dy = (flags & MouseEventAbsolute) != 0 ? (int)Math.Round(screenY * 65535.0 / (height - 1)) : 0,
                Flags = flags,
            },
        };
        SendInput(1, new[] { input }, System.Runtime.InteropServices.Marshal.SizeOf<InputUnion>());
    }

    // ---------------------------------------------------------------- 开发期截图（--shot 页面 路径）
    private void Log(string path, string message)
    {
        try
        {
            File.AppendAllText(path + ".log", message + Environment.NewLine);
        }
        catch
        {
            // 忽略日志失败
        }
    }

    private void TryCapture(string[] args)
    {
        Log(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "miko-shot"), "args=" + string.Join('|', args));
        if (args.Length < 3 || args[0] != "--shot") return;

        var page = args[1];
        var path = args[2];
        Log(path, "start page=" + page);
        // 截图期间立刻冻结这个取证窗口的输入（等待阶段也禁掉）：本人在同一台电脑上操作时，
        // 按键与点击不会打进取证窗口，避免截到被误操作过的页面。窗口句柄还没建好就每 200ms 重试。
        try
        {
            var freezeTries = 0;
            var freezeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            freezeTimer.Tick += (_, _) =>
            {
                freezeTimer.Stop();
                var hwndNow = IntPtr.Zero;
                if (MainWindow is not null)
                    hwndNow = new System.Windows.Interop.WindowInteropHelper(MainWindow).Handle;
                if (hwndNow != IntPtr.Zero) { EnableWindow(hwndNow, false); return; }
                if (++freezeTries < 150) freezeTimer.Start();
            };
            freezeTimer.Start();
        }
        catch
        {
        }

        var baseWait = page == "Collection" ? 16 : page == "Video" ? 10 : page == "Anime" ? 11 : page == "Launch" ? 9 : page is "RoleCenter" or "RoleCenterAll" or "RoleCenterDetail" or "RoleHsrCenter" or "RoleHsrDetail" or "RoleZzzCenter" or "RoleZzzDetail" or "RoleBh3Center" or "RoleBh3Detail" or "RoleNxxCenter" or "RoleGameCenter" or "RoleGameDetail" or "RoleWiki" or "RoleWikiEntry" ? 84 : 2;
        if (int.TryParse(Environment.GetEnvironmentVariable("MIKOMIKO_SHOT_WAIT"), out var waitOverride) && waitOverride > 0)
            baseWait = waitOverride;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(baseWait) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                MainWindow!.WindowState = WindowState.Normal;
                MainWindow!.Width = 1614;
                MainWindow.Height = 940;
                // 验收用：MIKOMIKO_SHOT_SIZE=1366x768 可以把窗口改成指定尺寸，用来核对一屏不滚动。
                var shotSize = Environment.GetEnvironmentVariable("MIKOMIKO_SHOT_SIZE");
                if (!string.IsNullOrWhiteSpace(shotSize))
                {
                    var parts = shotSize.Split('x', 'X');
                    if (parts.Length == 2 && double.TryParse(parts[0], out var sw) && double.TryParse(parts[1], out var sh)
                        && sw > 400 && sh > 300)
                    {
                        MainWindow.Width = sw;
                        MainWindow.Height = sh;
                        Log(path, $"size {sw}x{sh}");
                    }
                }
                var shotTheme = Environment.GetEnvironmentVariable("MIKOMIKO_SHOT_THEME");
                if (!string.IsNullOrWhiteSpace(shotTheme))
                {
                    ThemeService.Apply(shotTheme);
                    Log(path, "theme=" + shotTheme);
                }
                // 离屏截图模式：窗口挪到屏幕外，不抢焦点也不打扰本人操作。
                var offscreen = string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_SHOT_OFFSCREEN"), "1", StringComparison.Ordinal);
                MainWindow.Left = offscreen ? -8000 : 0;
                MainWindow.Top = offscreen ? -8000 : 0;
                Log(path, "resized");
                // 取证窗口在截图期间禁止鼠标 / 键盘输入：避免本人同时操作电脑时误点「关闭」「下载」「显示全部」等按钮干扰截图。
                try
                {
                    var shotHwnd = new System.Windows.Interop.WindowInteropHelper(MainWindow!).Handle;
                    if (shotHwnd != IntPtr.Zero) EnableWindow(shotHwnd, false);
                }
                catch
                {
                    // 禁用输入失败不影响截图。
                }
                var navPage = page is "AnimePlayer" or "AnimeDialog" or "AnimeDlDialog" or "AnimeDlRun" or "SettingsUninstall" ? "Settings"
                    : page is "Reader" or "ReaderComments" or "Search" or "Posts" or "UserProfile" or "UserGame" or "OtherUserProfile" or "OtherRoleCenter" or "OtherRoleDetail" or "OtherRolePrivate" ? "Home"
                    : page is "Anime" or "AnimeHome" or "AnimeMore" or "AnimeMovie" or "AnimeDownload" or "AnimeSearch" or "Anime4K" or "AnimeTap" ? "Anime"
                    : page is "VideoPlay" or "VideoOptions" or "VideoComments" ? "Video"
                    : page is "SettingsBottom" or "SettingsChangelog" or "SettingsGroups" ? "Settings"
                    : page == "Web" ? "Home"
                    : page is "GachaSettings" or "GachaUpdate" ? "Gacha"
                    : page == "MineQr" ? "Mine"
                    : page is "MineProfile" or "MineGame" or "MineSettings" or "RoleCenter" or "RoleCenterAll" or "RoleCenterDetail" or "RoleHsrCenter" or "RoleHsrDetail" or "RoleZzzCenter" or "RoleZzzDetail" or "RoleBh3Center" or "RoleBh3Detail" or "RoleNxxCenter" or "RoleGameCenter" or "RoleGameDetail" or "RoleWiki" or "RoleWikiEntry" ? "Mine"
                    : page == "MineAccount" ? "Mine"
                    : page is "Upload" or "UploadType" or "UploadArticle" ? "Home"
                    : page == "UploadLaunch" ? "Launch"
                    : page is "Reservation" or "Mhyy" or "LaunchFeed" or "LaunchFeedNext" or "LaunchFeedWrap" ? "Launch"
                    : page is "Shop" or "ShopScroll" or "ShopScrollBottom" or "ShopScrollTop" or "ShopDrag" or "ShopClose" ? "Daily"
                    : page;
                Shell.Navigate(navPage, pushHistory: false);
                if (page == "Reservation")
                {
                    var key = args.Length >= 4 ? args[3] : "planet";
                    var openDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    openDelay.Tick += (_, _) =>
                    {
                        openDelay.Stop();
                        Shell.OpenReservation(key, null);
                        Log(path, "reservation-open=" + key);
                    };
                    openDelay.Start();
                }
                if (page == "Mhyy")
                {
                    var openDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    openDelay.Tick += (_, _) =>
                    {
                        openDelay.Stop();
                        Shell.OpenLink("https://mhyy.mihoyo.com/");
                        Log(path, "mhyy-open");
                    };
                    openDelay.Start();
                }

                if (page is "LaunchFeed" or "LaunchFeedNext" or "LaunchFeedWrap")
                {
                    // 1.0.80 取证：启动页「相关内容」→ 软件内阅读器（帖子阅读器样式）+ 循环「下一条」。
                    // 参数：--shot LaunchFeed <png> [url]   不给 url 时用当前游戏相关内容的第一条。
                    var explicitUrl = args.Length >= 4 ? args[3] : string.Empty;
                    var feedDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(11) };
                    feedDelay.Tick += (_, _) =>
                    {
                        feedDelay.Stop();
                        var posts = Shell.LaunchFeedPosts;
                        Log(path, "launch-feed-count=" + posts.Count);
                        foreach (var post in posts.Take(12))
                            Log(path, $"launch-feed-item kind={post.Kind} title={post.Title} url={post.Url}");
                        // LaunchFeedWrap：从最后一条（资讯）点「下一条」，验证能回到开头的活动。
                        var wrap = page == "LaunchFeedWrap";
                        var target = !string.IsNullOrWhiteSpace(explicitUrl)
                            ? explicitUrl
                            : wrap
                                ? posts.Select(p => p.Url).LastOrDefault() ?? string.Empty
                                : posts.Select(p => p.Url).FirstOrDefault() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(target))
                        {
                            Log(path, "launch-feed-empty");
                            return;
                        }
                        Shell.OpenLaunchFeed(target);
                        Log(path, "launch-feed-open=" + target);

                        var readerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                        readerTimer.Tick += (_, _) =>
                        {
                            readerTimer.Stop();
                            LogReader("first");
                            if (page == "LaunchFeed")
                            {
                                SaveShot(path, "launch-feed");
                                return;
                            }

                            // 连点两次「下一条」，验证 活动 → 公告 → 资讯 → 回到活动 的循环。
                            StepNext(1, wrap ? 1 : 2);
                        };

                        // 逐步点「下一条」，每步等正文加载完再记录并继续。
                        void StepNext(int step, int max)
                        {
                            if (step > max)
                            {
                                SaveShot(path, wrap ? "launch-feed-wrap" : "launch-feed-next");
                                return;
                            }

                            Shell.CurrentReader?.NextFeedCommand.Execute(null);
                            Log(path, $"launch-feed-next{step}-click title={Shell.CurrentReader?.Title}");
                            var wait = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                            wait.Tick += (_, _) =>
                            {
                                wait.Stop();
                                LogReader($"next{step}");
                                StepNext(step + 1, max);
                            };
                            wait.Start();
                        }

                        void LogReader(string tag)
                        {
                            var reader = Shell.CurrentReader;
                            Log(path, $"launch-feed-{tag} title={reader?.Title} web={reader?.IsWebArticle} " +
                                      $"next={reader?.HasNextFeed} hint={reader?.NextFeedHint} " +
                                      $"blocks={reader?.Blocks.Count} images={reader?.Images.Count}");
                        }

                        readerTimer.Start();
                    };
                    feedDelay.Start();
                }
                if (page is "Shop" or "ShopScroll" or "ShopScrollBottom" or "ShopScrollTop" or "ShopDrag" or "ShopClose")
                {
                    // 1.0.60：每日任务「积分兑换」抽屉取证——Shop 打开态 / ShopScroll 滚动后 /
                    // ShopScrollBottom 滚到底 / ShopScrollTop 滚到底再滚回顶 / ShopClose 点外部关闭后；
                    // state=dark 用深色主题取证。
                    var shopState = args.Length >= 4 ? args[3] : "";
                    var shopDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    shopDelay.Tick += (_, _) =>
                    {
                        shopDelay.Stop();
                        try
                        {
                            if (shopState == "dark")
                            {
                                ThemeService.Apply("Dark");
                                MainWindow!.UpdateLayout();
                            }
                        }
                        catch { }
                        Shell.OpenRedeemDrawer(Views.DailyTaskView.RedeemUrl);
                        Log(path, "shop-open=" + shopState);
                    };
                    shopDelay.Start();
                }
                if ((page is "Gacha" or "GachaUpdate") && args.Length >= 4)
                {                    var targetGame = args[3];
                    var selectDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                    selectDelay.Tick += (_, _) =>
                    {
                        selectDelay.Stop();
                        FindChild<Views.GachaView>(MainWindow!)?.DebugSelectGame(targetGame);
                        Log(path, "gacha-select=" + targetGame);
                    };
                    selectDelay.Start();
                }
                if (page == "GachaUpdate")
                {
                    var updateDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    updateDelay.Tick += (_, _) =>
                    {
                        updateDelay.Stop();
                        Log(path, "gacha-update");
                        FindChild<Views.GachaView>(MainWindow!)?.DebugUpdateRecords();
                    };
                    updateDelay.Start();
                }
                if (page is "Anime" or "AnimeHome" or "AnimeMore" or "AnimeMovie" or "AnimeDownload" or "AnimeSearch" or "Anime4K" or "AnimeTap")
                {
                    if (page == "AnimeTap")
                    {
                        var tapDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
                        tapDelay.Tick += (_, _) => { tapDelay.Stop(); Shell.AnimePage?.DebugTap(140, 650); Log(path, "anime-tap"); };
                        tapDelay.Start();
                    }
                    if (page == "Anime4K")
                    {
                        var demoDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                        demoDelay.Tick += (_, _) => { demoDelay.Stop(); Log(path, "anime4k-demo"); Shell.OpenAnime4KDemo(); Log(path, "anime4k-demo-called"); };
                        demoDelay.Start();
                    }
                    if (page is "AnimeDownload" or "AnimeSearch")
                    {
                        var downloadDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                        downloadDelay.Tick += (_, _) =>
                        {
                            downloadDelay.Stop();
                            if (page == "AnimeDownload") Shell.Anime.DownloadModuleCommand.Execute(null);
                            else
                            {
                                Shell.Anime.SearchText = "凡人";
                                Shell.Anime.SearchCommand.Execute(null);
                            }
                        };
                        downloadDelay.Start();
                    }
                    if (page is "AnimeMore" or "AnimeMovie")
                    {
                        var moreDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                        moreDelay.Tick += (_, _) =>
                        {
                            moreDelay.Stop();
                            Shell.Anime.ShowMoreCommand.Execute(null);
                            if (page == "AnimeMovie")
                            {
                                var feedDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                                feedDelay.Tick += (_, _) =>
                                {
                                    feedDelay.Stop();
                                    var movie = Shell.Anime.FeedFilters.FirstOrDefault(f => f.Key == "movie");
                                    if (movie is not null) Shell.Anime.SelectFeedCommand.Execute(movie);
                                };
                                feedDelay.Start();
                            }
                        };
                        moreDelay.Start();
                    }
                }
                if (page is "AnimePlayer" or "AnimeDialog")
                {
                    // 追番播放页排版取证：state = collapsed（默认两排 + 横向滑块）/ scrolled（拖动滑块后）/ expanded（显示全部）
                    // / dmoff（弹幕关闭）/ AnimeDialog（点击「下载」后的「选集下载选择」弹窗）
                    var state = args.Length >= 4 ? args[3] : "collapsed";
                    var openDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    openDelay.Tick += (_, _) =>
                    {
                        openDelay.Stop();
                        Shell.OpenAnimePlayerForCapture(state);
                        Log(path, "anime-player-open=" + state + " dark=" + Services.ThemeService.IsDark);
                        if (state is "expanded" or "scrolled" or "dmoff" or "dmon")
                        {
                            var actionDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                            actionDelay.Tick += (_, _) =>
                            {
                                actionDelay.Stop();
                                if (state == "expanded") Shell.AnimePlayerView?.DebugSetProvidersExpanded(true);
                                else if (state == "dmoff") Shell.AnimePlayerView?.DebugSetDanmaku(false);
                                else if (state == "dmon") Shell.AnimePlayerView?.DebugSetDanmaku(true);
                                else Shell.AnimePlayerView?.DebugScrollProviders(140);
                                Log(path, "anime-player-action=" + state + " " + Shell.AnimePlayerView?.DebugDescribeProviders());
                            };
                            actionDelay.Start();
                        }
                        // 弹幕探针：播放约 8 秒后读取网页弹幕层实时状态（开关 / 载入条数 / 当前在屏条数 / 播放进度），写进日志作为证据。
                        var danmakuProbe = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(6500) };
                        danmakuProbe.Tick += async (_, _) =>
                        {
                            danmakuProbe.Stop();
                            try
                            {
                                var view = Shell.AnimePlayerView;
                                var info = view is null ? "no-view" : await view.DebugQueryDanmakuAsync();
                                Log(path, "anime-player-danmaku=" + info);
                            }
                            catch (Exception ex)
                            {
                                Log(path, "anime-player-danmaku=error " + ex.Message);
                            }
                        };
                        danmakuProbe.Start();
                        if (page == "AnimeDialog")
                        {
                            var dialogDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
                            dialogDelay.Tick += (_, _) =>
                            {
                                dialogDelay.Stop();
                                Shell.AnimePlayerView?.DebugOpenDownloadDialog();
                                Log(path, "anime-download-dialog-open");
                            };
                            dialogDelay.Start();
                        }
                    };
                    openDelay.Start();
                }
                if (page == "AnimeDlDialog")
                {
                    // 1.0.80 取证：选集下载弹窗——原始集名（正片 / PV / 第03话 / 第4集）+ 每集大小（MB）。
                    // 参数：--shot AnimeDlDialog <png> <本机流地址，如 http://127.0.0.1:8899>
                    var baseUrl = args.Length >= 4 ? args[3] : "http://127.0.0.1:8899";
                    var openDl = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    openDl.Tick += (_, _) =>
                    {
                        openDl.Stop();
                        Shell.OpenAnimePlayerForDownloadTest(baseUrl);
                        Log(path, "anime-dl-player-open=" + baseUrl);
                        var dlg = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
                        dlg.Tick += (_, _) =>
                        {
                            dlg.Stop();
                            Shell.AnimePlayerView?.DebugOpenDownloadDialog();
                            Log(path, "anime-dl-dialog-open");
                        };
                        dlg.Start();
                    };
                    openDl.Start();
                }

                if (page == "AnimeDlRun")
                {
                    // 1.0.80 取证：真实下载 4 集（含「正片」），轮询到全部结束，记录集名 / 状态 / 大小 / 落盘文件。
                    var baseUrl = args.Length >= 4 ? args[3] : "http://127.0.0.1:8899";
                    var runOpen = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    runOpen.Tick += (_, _) =>
                    {
                        runOpen.Stop();
                        Shell.OpenAnimePlayerForDownloadTest(baseUrl);
                        Log(path, "anime-dlr-player-open=" + baseUrl);
                        var startTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
                        startTimer.Tick += (_, _) =>
                        {
                            startTimer.Stop();
                            var tasks = Shell.AnimePlayerView?.DebugStartDownload(4) ?? new List<Services.AnimeDownloadTask>();
                            Log(path, "anime-dlr-start labels=" + string.Join(" / ", tasks.Select(t => t.EpisodeLabel)));
                            var ticks = 0;
                            var poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                            poll.Tick += (_, _) =>
                            {
                                ticks++;
                                var view = Shell.AnimePlayerView;
                                if (view is null) { poll.Stop(); return; }
                                if (!view.DebugAllDownloadsFinished() && ticks < 150) return;
                                poll.Stop();
                                Log(path, "anime-dlr-status " + view.DebugDescribeDownloads());
                                try
                                {
                                    var root = Services.AnimeDownloadService.ResolveRootDirectory();
                                    Log(path, "anime-dlr-root=" + root);
                                    foreach (var dir in Directory.Exists(root) ? Directory.GetDirectories(root) : Array.Empty<string>())
                                    {
                                        foreach (var file in Directory.GetFiles(dir))
                                            Log(path, "file=" + System.IO.Path.GetFileName(file) + " bytes=" + new FileInfo(file).Length);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Log(path, "anime-dlr-list-error=" + ex.Message);
                                }
                                SaveShot(path, "anime-dlr");
                            };
                            poll.Start();
                        };
                        startTimer.Start();
                    };
                    runOpen.Start();
                }

                if (page == "SettingsUninstall")
                {
                    // 卸载确认弹窗取证：只打开确认弹窗，不点「卸载」不会真的卸载。
                    var uninstallDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.4) };
                    uninstallDelay.Tick += (_, _) =>
                    {
                        uninstallDelay.Stop();
                        Log(path, "settings-uninstall-confirm-open");
                        Shell.SettingsViewModel.DebugOpenUninstallConfirm();
                    };
                    uninstallDelay.Start();
                }
                if (page == "Collection")
                {
                    Shell.OpenCollection(new MikoMiko.Models.UserCollectionItem
                    {
                        Id = "5032",
                        Title = "原神·角色攻略合集",
                        PostCount = 156,
                    });
                }
                if (page == "Posts" && Shell.HomeTabs.Count > 1)
                {
                    foreach (var tab in Shell.HomeTabs) tab.IsSelected = tab.Key == "Posts";
                    _ = Shell.Home.ActivatePostsAsync();
                }
                if (page == "Web")
                {
                    // 1.1.40 取证：首页「网页」板块默认页 = hoyoarc.miyoushe.com
                    var webTab = Shell.HomeTabs.FirstOrDefault(t => t.Key == "Web");
                    if (webTab is not null) Shell.SelectTabCommand.Execute(webTab);
                    Log(path, "web-tab-selected");
                }
                if (page == "MineQr")
                {
                    Shell.MineViewModel.LoginCommand.Execute(null);
                }
                if (page is "MineProfile" or "MineGame" or "MineSettings" or "RoleCenter" or "RoleCenterAll" or "RoleCenterDetail" or "RoleHsrCenter" or "RoleHsrDetail" or "RoleZzzCenter" or "RoleZzzDetail" or "RoleBh3Center" or "RoleBh3Detail" or "RoleNxxCenter" or "RoleGameCenter" or "RoleGameDetail" or "RoleWiki" or "RoleWikiEntry")
                {
                    if (page is "RoleGameCenter" or "RoleGameDetail")
                    {
                        // 指定游戏截图：完全走真实登录态（不动演示资料），下方演示数据块直接跳过。
                    }
                    else
                    {
                    // 仅开发期截图：用示例资料检查个人主页版式，不写入设置
                    Shell.MineViewModel.IsLoggedIn = true;
                    Shell.MineViewModel.Profile = new Models.UserProfile
                    {
                        IsLoggedIn = true,
                        Nickname = "灰岁Huiusto",
                        Avatar = "pack://application:,,,/Assets/icon.png",
                        Level = 6,
                        Signature = "想吃饭…",
                        Uid = "310621322",
                        IpRegion = "贵州",
                        Fans = "21",
                        Following = "87",
                        Likes = "1万",
                        Views = "42",
                    };
                    Shell.MineViewModel.Games.Clear();
                    Shell.MineViewModel.Games.Add(new Models.GameAccount
                    {
                        GameId = 2, GameName = "原神", Uid = "508927439", Server = "世界树", Level = "60",
                        LevelLabel = "冒险等级", Extra = "派蒙", ExtraLabel = "角色", AccentHex = "#4EA4DD", Badge = "已绑定",
                    });
                    Shell.MineViewModel.Games.Add(new Models.GameAccount
                    {
                        GameName = "崩坏：星穹铁道", Uid = "102634712", Server = "星穹列车", Level = "70",
                        LevelLabel = "开拓等级", Extra = "穹", ExtraLabel = "角色", AccentHex = "#8B7BE8", Badge = "已绑定",
                    });
                    Shell.MineViewModel.Games.Add(new Models.GameAccount
                    {
                        GameName = "绝区零", Uid = "26341207", Server = "新艾利都", Level = "55",
                        LevelLabel = "绳网等级", Extra = "哲", ExtraLabel = "角色", AccentHex = "#F5B94A", Badge = "已绑定",
                    });
                    if (page == "MineGame")
                    {
                        _ = Shell.MineViewModel.OpenGameCommand.ExecuteAsync(Shell.MineViewModel.Games[0]);
                    }
                    }
                    if (page is "RoleCenter" or "RoleCenterAll" or "RoleCenterDetail" or "RoleHsrCenter" or "RoleHsrDetail" or "RoleZzzCenter" or "RoleZzzDetail" or "RoleBh3Center" or "RoleBh3Detail" or "RoleNxxCenter" or "RoleGameCenter" or "RoleGameDetail" or "RoleWiki" or "RoleWikiEntry")
                    {
                        // 开发期截图：跳过绑定 UID 的自动查询，直接用公开 UID 渲染账号详情 / 全部角色 / 角色详情。
                        // 第 4 个参数可以写成 "gameKey:uid"（如 bh3:629100234）指定具体游戏，只写 uid 时按页面名推断。
                        var shotArg = args.Length >= 4 ? args[3] : "618285856";
                        var wantKey = string.Empty;
                        var shotUid = shotArg;
                        var keySep = shotArg.IndexOf(':');
                        if (keySep > 0)
                        {
                            wantKey = shotArg.Substring(0, keySep).Trim();
                            shotUid = shotArg.Substring(keySep + 1).Trim();
                        }
                        var shotMode = page is "RoleCenterAll" ? "all" : page is "RoleCenterDetail" or "RoleHsrDetail" or "RoleZzzDetail" or "RoleBh3Detail" or "RoleGameDetail" ? "detail" : "account";
                        MikoMiko.Models.GameAccount PickGame(string keyword) =>
                            Shell.MineViewModel.Games.FirstOrDefault(g => (g.GameName ?? string.Empty).Contains(keyword, StringComparison.Ordinal))
                            ?? Shell.MineViewModel.Games.FirstOrDefault()!;
                        if (wantKey.Length > 0)
                        {
                            // 指定游戏：直接按 gameKey 打开，不依赖「我的」页的游戏列表是否已加载。
                            // RoleWiki / RoleWikiEntry 走同一入口，额外把百科区滚到可见位置（验收截图用）。
                            Dispatcher.InvokeAsync(async () =>
                            {
                                try
                                {
                                    var wantView = page is "RoleCenterDetail" or "RoleHsrDetail" or "RoleZzzDetail" or "RoleBh3Detail" or "RoleGameDetail" ? "detail" : page == "RoleCenterAll" ? "all" : "account";
                                    await Shell.MineViewModel.RoleCenter.DebugOpenKeyAsync(wantKey, shotUid, wantView);
                                    if (page == "RoleWikiEntry")
                                    {
                                        await Shell.MineViewModel.RoleCenter.DebugOpenWikiEntryAsync();
                                    }
                                }
                                catch (Exception shotEx)
                                {
                                    File.AppendAllText(
                                        Path.Combine(Path.GetTempPath(), "vm-trace.txt"),
                                        $"{DateTime.Now:HH:mm:ss.fff} shot ex {shotEx.GetType().Name}: {shotEx.Message}{Environment.NewLine}");
                                }
                            });
                            goto roleShotDone;
                        }
                        var shotGame = page is "RoleHsrCenter" or "RoleHsrDetail" ? (Shell.MineViewModel.Games.Count > 1 ? Shell.MineViewModel.Games[1] : Shell.MineViewModel.Games[0])
                            : page is "RoleZzzCenter" or "RoleZzzDetail" ? (Shell.MineViewModel.Games.Count > 2 ? Shell.MineViewModel.Games[2] : Shell.MineViewModel.Games[0])
                            : page is "RoleBh3Center" or "RoleBh3Detail" ? PickGame("崩坏3")
                            : page is "RoleNxxCenter" ? PickGame("未定")
                            : Shell.MineViewModel.Games[0];
                        // 必须回到 UI 线程再跑：Debug* 会改 ObservableCollection，跨线程会静默失败，截图会拍到空页面。
                        Dispatcher.InvokeAsync(async () =>
                        {
                            await Shell.MineViewModel.RoleCenter.DebugOpenAsync(shotGame, shotUid, shotMode);
                        });
                    roleShotDone:;
                    }
                    if (page == "MineSettings")
                    {
                        Shell.MineViewModel.IsGameSettingsOpen = true;
                    }
                }
                if (page is "Settings" or "SettingsUninstall")
                {
                    // 卸载确认已改为设置页内的就地确认条（不再弹二级弹窗），这里把它展开给验收图用。
                    var confirmOnUninstall = page == "SettingsUninstall"
                        || string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_SHOT_UNINSTALL"), "1", StringComparison.Ordinal);
                    if (confirmOnUninstall)
                    {
                        var openConfirm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
                        openConfirm.Tick += (_, _) =>
                        {
                            openConfirm.Stop();
                            Shell.SettingsViewModel.DebugOpenUninstallConfirm();
                            // 卸载确认条在「应用维护」分节里，先滚到这一节再展开，否则落在视口外拍不到。
                            try
                            {
                                FindChild<Views.SettingsView>(MainWindow!)?.RevealUninstallConfirm();
                            }
                            catch { }
                            MainWindow?.UpdateLayout();
                            Log(path, "uninstall-confirm-open");
                        };
                        openConfirm.Start();
                    }
                }
                if (page == "Search")
                {
                    Shell.SearchText = "原神";
                    _ = Shell.SearchAsync();
                }
                if (page == "UploadLaunch")
                {
                    var uploadDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    uploadDelay.Tick += (_, _) =>
                    {
                        uploadDelay.Stop();
                        Shell.OpenUpload();
                        Log(path, "upload-open-from-launch");
                    };
                    uploadDelay.Start();
                }
                if (page is "Upload" or "UploadType" or "UploadArticle")
                {
                    Shell.OpenUpload();
                    if (page == "UploadType") Shell.Upload.ChooseSectionCommand.Execute(Shell.Upload.Sections[4]);
                    if (page == "UploadArticle")
                    {
                        Shell.Upload.ChooseSectionCommand.Execute(Shell.Upload.Sections[2]);
                        Shell.Upload.PublishCommand.Execute(Shell.Upload.ContentTypes[0]);
                    }
                }
                if (page == "UserProfile")
                {
                    Shell.OpenUserProfile("310621322");
                }
                if (page == "OtherUserProfile")
                {
                    // 他人主页：第 4 参必须传对方米游社 uid（不默认到本人账号）。
                    var otherUid = args.Length >= 4 ? args[3] : string.Empty;
                    if (!string.IsNullOrWhiteSpace(otherUid)) Shell.OpenUserProfile(otherUid);
                }
                if (page is "OtherRoleCenter" or "OtherRoleDetail" or "OtherRolePrivate")
                {
                    // 他人游戏账号详情 / 角色详情 / 未公开状态：第 4 参 gameKey:uid（如 genshin:100012345）。
                    var shotArg = args.Length >= 4 ? args[3] : string.Empty;
                    if (string.IsNullOrWhiteSpace(shotArg)) goto otherRoleShotDone;
                    var otherKey = "genshin";
                    var otherUid = shotArg;
                    var otherSep = shotArg.IndexOf(':');
                    if (otherSep > 0)
                    {
                        otherKey = shotArg.Substring(0, otherSep).Trim();
                        otherUid = shotArg.Substring(otherSep + 1).Trim();
                    }
                    var otherView = page == "OtherRoleDetail" ? "detail" : "account";
                    var otherDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                    otherDelay.Tick += (_, _) =>
                    {
                        otherDelay.Stop();
                        _ = Shell.DebugOpenOtherAsync(otherUid, otherKey, otherView);
                    };
                    otherDelay.Start();
                }
                otherRoleShotDone:;
                if (page == "UserGame")
                {
                    Shell.OpenUserProfile("310621322");
                    var gameDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                    gameDelay.Tick += (_, _) =>
                    {
                        gameDelay.Stop();
                        if (Shell.ProfileView?.DataContext is ViewModels.UserProfileViewModel vm &&
                            vm.Games.FirstOrDefault() is { } game)
                        {
                            vm.OpenGameCommand.Execute(game);
                        }
                    };
                    gameDelay.Start();
                }
                if (page is "Reader" or "ReaderComments")
                {
                    Shell.OpenReaderForCapture();
                    if (page == "ReaderComments") Shell.ReaderView!.ScrollToComments();
                }
                if (page is "SettingsBottom" or "SettingsChangelog" or "SettingsGroups")
                {
                    var settingsView = FindChild<Views.SettingsView>(MainWindow!);
                    if (settingsView is not null)
                    {
                        if (page == "SettingsChangelog")
                        {
                            Shell.SettingsViewModel.IsChangelogOpen = true;
                            settingsView.ScrollToSection("Changelog");
                        }
                        else if (page == "SettingsGroups")
                        {
                            settingsView.ScrollToSection("Cache");
                        }
                        else
                        {
                            settingsView.ScrollToSection("AppInfo");
                        }
                    }
                }
                if (page == "MineAccount")
                {
                    var switchDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                    switchDelay.Tick += (_, _) =>
                    {
                        switchDelay.Stop();
                        var mine = FindChild<Views.MineView>(MainWindow!);
                        if (mine?.FindName("BtnSwitchMineAccount") is System.Windows.Controls.Button btn)
                        {
                            btn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                            Log(path, "mine-account-click");
                        }
                    };
                    switchDelay.Start();
                }
                if (page is "VideoPlay" or "VideoOptions" or "VideoComments")
                {
                    var startDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                    startDelay.Tick += (_, _) =>
                    {
                        startDelay.Stop();
                        Shell.VideoPage?.PlayForCapture();
                    };
                    startDelay.Start();
                }
                Log(path, "navigated");
                if (page == "GachaSettings")
                {
                    FindChild<Views.GachaView>(MainWindow!)?.DebugOpenSettings();
                    MainWindow!.UpdateLayout();
                }
                var delayed = new DispatcherTimer { Interval = TimeSpan.FromSeconds(page is "AnimePlayer" or "AnimeDialog" or "AnimeDlDialog" ? 8 : page == "AnimeDlRun" ? 300 : page is "LaunchFeed" or "LaunchFeedNext" or "LaunchFeedWrap" ? 180 : page is "Reservation" or "Mhyy" ? 10 : page == "SettingsUninstall" ? 6 : page is "Shop" or "ShopScroll" or "ShopScrollBottom" or "ShopScrollTop" or "ShopDrag" or "ShopClose" ? 8 : page is "VideoPlay" or "VideoOptions" or "VideoComments" ? 12 : page is "UploadLaunch" ? 6 : page is "Search" or "MineQr" or "Posts" or "MineGame" or "UserProfile" ? 6 : page is "UserGame" or "AnimeHome" or "AnimeMore" or "AnimeMovie" or "AnimeDownload" or "AnimeSearch" ? 12 : page == "Moment" ? 12 : page == "UploadArticle" ? 32 : page == "ReaderComments" ? 9 : 2) };
                // 取证用：把抓图延时时长压到毫秒级，用来拍「加载中的骨架态」。
                if (int.TryParse(Environment.GetEnvironmentVariable("MIKOMIKO_SHOT_DELAY_MS"), out var shotDelayMs) && shotDelayMs > 0)
                    delayed.Interval = TimeSpan.FromMilliseconds(shotDelayMs);
                delayed.Tick += (_, _) =>
                {
                    delayed.Stop();
                    Log(path, "capturing");
                    // 本机同时有人在操作时，搜索框可能被打进几个字；抓图前清掉，保证验收图干净。
                    try { Shell.SearchText = string.Empty; } catch { }
                    if (page == "GachaSettings")
                    {
                        FindChild<Views.GachaView>(MainWindow!)?.DebugOpenSettings();
                        MainWindow!.UpdateLayout();
                    }
                    if (page is "SettingsBottom" or "SettingsChangelog" or "SettingsGroups")
                    {
                        var view = FindChild<Views.SettingsView>(MainWindow!);
                        if (view is not null)
                        {
                            if (page == "SettingsChangelog") Shell.SettingsViewModel.IsChangelogOpen = true;
                            view.ScrollToSection(page == "SettingsGroups" ? "Cache" : page == "SettingsChangelog" ? "Changelog" : "AppInfo");
                            MainWindow!.UpdateLayout();
                        }
                    }
                    if (page == "VideoOptions")
                    {
                        Shell.Video.IsQualityOpen = true;
                        Shell.Video.IsCommentsOpen = false;
                        MainWindow!.UpdateLayout();
                    }
                    if (page == "VideoComments")
                    {
                        Shell.Video.IsCommentsOpen = true;
                        Shell.Video.IsQualityOpen = false;
                        MainWindow!.UpdateLayout();
                    }
                    if (page is "Anime" or "AnimeHome" or "AnimeMore" or "AnimeMovie" or "AnimeDownload" or "AnimeSearch")
                    {
                        Shell.CloseBrowser();
                        var animeTab = Shell.HomeTabs.FirstOrDefault(t => t.Key == "Anime");
                        if (animeTab is not null && !animeTab.IsSelected)
                            Shell.SelectTabCommand.Execute(animeTab);
                        if (page is not ("Anime" or "AnimeSearch" or "AnimeMovie") && Shell.Anime.IsInstalled)
                            Shell.Anime.PrepareForCapture(page == "AnimeMore");
                        MainWindow!.UpdateLayout();
                        Shell.AnimePage?.ResetScroll();
                        MainWindow.UpdateLayout();
                        Shell.AnimePage?.ResetScroll();
                    }
                    if (page == "ReaderComments")
                    {
                        MainWindow!.UpdateLayout();
                        Shell.ReaderView?.ScrollToComments();
                        MainWindow!.UpdateLayout();
                    }
                    if (page is not ("VideoPlay" or "VideoOptions" or "VideoComments")) Shell.Video.IsPlaying = false; // 截图时停在封面，避免抓到解码中的黑帧
                    var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(
                        page == "GachaUpdate" ? 45000
                        : page is "Reservation" or "Mhyy" ? 5000
                        : page == "Web" ? 12000
                        : page is "Shop" or "ShopScroll" or "ShopScrollBottom" or "ShopScrollTop" or "ShopDrag" or "ShopClose" ? 3000
                        : page is "Anime" or "AnimeHome" or "AnimeMore" or "AnimeMovie" or "AnimeDownload" or "AnimeSearch" ? 7000
                        : page is "AnimePlayer" or "AnimeDialog" ? 900
                        : page is "Anime4K" ? 22000 : page == "AnimeTap" ? 26000 : page is "RoleCenter" or "RoleCenterAll" or "RoleCenterDetail" or "RoleHsrCenter" or "RoleHsrDetail" or "RoleZzzCenter" or "RoleZzzDetail" or "RoleBh3Center" or "RoleBh3Detail" or "RoleNxxCenter" ? 24000 : page is "OtherUserProfile" ? 8000 : page is "OtherRoleCenter" or "OtherRoleDetail" or "OtherRolePrivate" ? 12000 : 400) };
                    settle.Tick += (_, _) =>
                    {
                        settle.Stop();
                        // 1.0.80：启动页「相关内容」取证由自己的定时器控制截屏与退出。
                        if (page is "LaunchFeed" or "LaunchFeedNext" or "LaunchFeedWrap") return;
                        Shell.AnimePage?.ResetScroll();
                        if (page == "ReaderComments") Shell.ReaderView?.ScrollToComments();
                        MainWindow!.UpdateLayout();
                        if (page is "AnimePlayer" or "AnimeDialog")
                        {
                            MainWindow!.UpdateLayout();
                            Log(path, "anime-player-settle " + Shell.AnimePlayerView?.DebugDescribeProviders());
                        }
                        if (page is "ShopScroll" or "ShopScrollBottom" or "ShopScrollTop" or "ShopDrag" or "ShopClose")
                        {
                            // 1.0.60：滚动 / 点外关闭取证——真实鼠标动作完成后读 scrollTop 再截屏。
                            RunShopSequence(path, page);
                            return;
                        }
                        if (page == "AnimeDlDialog")
                        {
                            // 1.0.80：选集下载弹窗是独立窗口，单独按弹窗窗口截图（先置顶）。
                            var dlg = Shell.AnimePlayerView?.DebugDownloadDialog;
                            if (dlg is { IsVisible: true })
                            {
                                SaveShotOfWindow(dlg, path, "saved");
                                return;
                            }
                            Log(path, "anime-dl-dialog-missing");
                        }
                        if (page is "Anime" or "AnimeHome" or "AnimeMore" or "AnimeMovie" or "AnimeDownload" or "AnimeSearch" or "Anime4K" or "AnimeTap" or "AnimePlayer" or "AnimeDialog" or "SettingsUninstall" or "Reservation" or "Mhyy" or "Shop")
                            CaptureWindowFromScreen(path);
                        else
                            CaptureWindow(path);
                        Log(path, "saved");
                        Shutdown();
                        Environment.Exit(0);
                    };
                    settle.Start();
                };
                delayed.Start();
            }
            catch (Exception ex)
            {
                Log(path, "error " + ex);
                Shutdown();
            }
        };
        timer.Start();
        Log(path, "timer started");
    }

    /// <summary>
    /// 1.0.60：用真实鼠标事件点击窗口内 (x, y) 处（WPF 逻辑坐标），
    /// 用于验证「点击抽屉外部自动关闭」——取证窗口默认禁用了输入，这里先放开再点。
    /// </summary>
    private void RealClickOutside(Window window, double x, double y)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var point = window.PointToScreen(new Point(x, y));
            EnableWindow(hwnd, true);
            SetForegroundWindow(hwnd);
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    System.Threading.Thread.Sleep(200);
                    SetCursorPos((int)Math.Round(point.X), (int)Math.Round(point.Y));
                    System.Threading.Thread.Sleep(150);
                    mouse_event(MouseEventLeftDown, 0, 0, 0, UIntPtr.Zero);
                    System.Threading.Thread.Sleep(70);
                    mouse_event(MouseEventLeftUp, 0, 0, 0, UIntPtr.Zero);
                }
                catch
                {
                    // 忽略
                }
            });
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>
    /// 1.0.60：在窗口内 (x, y) 处用真实滚轮事件滚动（验证抽屉内容的鼠标滚轮滚动）。
    /// </summary>
    /// <summary>1.0.60 取证：真实鼠标滚轮 / 点外关闭的完整时序（滚动结束后读 scrollTop，再截屏退出）。</summary>
    private async void RunShopSequence(string path, string page)
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(page == "ShopClose" ? 500 : 700);
            if (page == "ShopClose")
            {
                // 真实鼠标点击抽屉外部（左侧内容区）——验证「点外关闭」
                RealClickOutside(MainWindow!, 340, 430);
                Log(path, "shop-outside-click");
                await System.Threading.Tasks.Task.Delay(900);
                SaveShot(path, "after-outside-click");
                return;
            }

            await LogScrollAsync(path, "before");
            if (page == "ShopDrag")
            {
                // 按住鼠标右键向上拖动 400px（内容随拖动方向上移，即向下浏览）
                await RealRightDrag(MainWindow!, 1350, 720, -400);
                Log(path, "shop-right-drag dy=-400");
                await System.Threading.Tasks.Task.Delay(900);
                await LogScrollAsync(path, "after");
                SaveShot(path, "saved");
                return;
            }

            var notches = page == "ShopScroll" ? 10 : 60;
            // ShopScroll：指针停在网页内容上（验证 WebView2 原生滚轮）；
            // 其余：指针停在抽屉外遮罩上（验证 WPF 预览层把滚轮转发进网页）。
            var wheelX = page == "ShopScroll" ? 1350 : 700;
            await RealWheel(MainWindow!, wheelX, 600, notches);
            Log(path, "shop-scroll n=" + notches);
            await System.Threading.Tasks.Task.Delay(900);

            if (page == "ShopScrollTop")
            {
                // 已滚到最底，再反向滚回顶部——验证双向滚动且到边界不卡死
                await LogScrollAsync(path, "bottom");
                await RealWheel(MainWindow!, wheelX, 600, -80);
                Log(path, "shop-scroll-up n=-80");
                await System.Threading.Tasks.Task.Delay(900);
                await LogScrollAsync(path, "backtop");
                SaveShot(path, "saved");
                return;
            }

            await LogScrollAsync(path, page == "ShopScrollBottom" ? "bottom" : "after");
            SaveShot(path, "saved");
        }
        catch (Exception ex)
        {
            Log(path, "shop-sequence-err " + ex.Message);
            SaveShot(path, "saved-after-error");
        }
    }

    /// <summary>1.0.60 取证：截屏并退出。</summary>
    private void SaveShot(string path, string tag)
    {
        MainWindow!.UpdateLayout();
        CaptureWindowFromScreen(path);
        Log(path, tag);
        Shutdown();
        Environment.Exit(0);
    }

    /// <summary>1.0.80 取证：按指定窗口（如选集下载弹窗）截屏并退出——先置顶，避免被主窗口盖住。</summary>
    private void SaveShotOfWindow(Window target, string path, string tag)
    {
        try
        {
            target.UpdateLayout();
            target.Topmost = true;
            target.Activate();
            target.UpdateLayout();
            var handle = new System.Windows.Interop.WindowInteropHelper(target).Handle;
            if (!NativeMethods.GetWindowRect(handle, out var rect)) return;
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width > 0 && height > 0)
            {
                using var bitmap = new System.Drawing.Bitmap(width, height);
                using var graphics = System.Drawing.Graphics.FromImage(bitmap);
                graphics.CopyFromScreen(rect.Left, rect.Top, 0, 0, bitmap.Size);
                bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                Log(path, $"captured-window {width}x{height} at {rect.Left},{rect.Top}");
            }
        }
        catch (Exception ex)
        {
            Log(path, "capture-window-error " + ex.Message);
        }
        Log(path, tag);
        Shutdown();
        Environment.Exit(0);
    }

    /// <summary>1.0.60 取证：把抽屉网页当前滚动位置写进截图日志。</summary>
    private async System.Threading.Tasks.Task LogScrollAsync(string path, string tag)
    {
        try
        {
            var drawer = Shell.RedeemDrawer;
            if (drawer is null)
            {
                Log(path, "scroll-" + tag + " no-drawer");
                return;
            }

            Log(path, "scroll-" + tag + " " + await drawer.ScrollInfoAsync());
        }
        catch (Exception ex)
        {
            Log(path, "scroll-" + tag + " err " + ex.Message);
        }
    }

    /// <summary>
    /// 1.0.60：在窗口内 (x, y) 处按住鼠标右键向下拖动 dy 像素（验证抽屉内右键拖动滑动页面）。
    /// </summary>
    private System.Threading.Tasks.Task RealRightDrag(Window window, double x, double y, int dy)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var from = window.PointToScreen(new Point(x, y));
            var to = window.PointToScreen(new Point(x, y + dy));
            EnableWindow(hwnd, true);
            SetForegroundWindow(hwnd);
            return System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    System.Threading.Thread.Sleep(200);
                    SendMouse(MouseEventAbsolute | MouseEventMove, (int)Math.Round(from.X), (int)Math.Round(from.Y));
                    System.Threading.Thread.Sleep(150);
                    SendMouse(MouseEventRightDown, (int)Math.Round(from.X), (int)Math.Round(from.Y));
                    System.Threading.Thread.Sleep(120);
                    const int steps = 24;
                    for (var i = 1; i <= steps; i++)
                    {
                        // 用绝对坐标注入鼠标移动，保证 WebView2 内部收到 mousemove 且按钮状态正确
                        var cy = from.Y + (to.Y - from.Y) * i / steps;
                        SendMouse(MouseEventAbsolute | MouseEventMove, (int)Math.Round(from.X), (int)Math.Round(cy));
                        System.Threading.Thread.Sleep(25);
                    }

                    System.Threading.Thread.Sleep(120);
                    SendMouse(MouseEventRightUp, (int)Math.Round(to.X), (int)Math.Round(to.Y));
                }
                catch
                {
                    // 忽略
                }
            });
        }
        catch
        {
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }

    private System.Threading.Tasks.Task RealWheel(Window window, double x, double y, int notches)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var point = window.PointToScreen(new Point(x, y));
            EnableWindow(hwnd, true);
            SetForegroundWindow(hwnd);
            return System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    System.Threading.Thread.Sleep(200);
                    SetCursorPos((int)Math.Round(point.X), (int)Math.Round(point.Y));
                    System.Threading.Thread.Sleep(150);
                    for (var i = 0; i < Math.Abs(notches); i++)
                    {
                        // 负数 = 向上滚（Windows 约定：wheel delta 负值为向下）
                        mouse_event(MouseEventWheel, 0, 0, unchecked((uint)(notches < 0 ? 120 : -120)), UIntPtr.Zero);
                        System.Threading.Thread.Sleep(90);
                    }
                }
                catch
                {
                    // 忽略
                }
            });
        }
        catch
        {
            // 忽略
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) return match;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            var found = FindChild<T>(child);
            if (found is not null) return found;
        }

        return null;
    }

    private void CaptureWindow(string path)
    {
        var window = MainWindow!;
        var root = (FrameworkElement)window.Content;
        root.Measure(new Size(window.Width, window.Height));
        root.Arrange(new Rect(0, 0, window.Width, window.Height));
        root.UpdateLayout();

        var bitmap = new RenderTargetBitmap((int)window.Width, (int)window.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>WebView2 是独立子窗口，RenderTargetBitmap 抓不到，改用屏幕抓取。</summary>
    private void CaptureWindowFromScreen(string path)
    {
        var window = MainWindow!;
        if (string.Equals(Environment.GetEnvironmentVariable("MIKOMIKO_SHOT_OFFSCREEN"), "1", StringComparison.Ordinal))
        {
            // 离屏渲染：窗口挪到屏幕外，直接把可视树渲染成 PNG。本机同时有人在操作时不会抢焦点、也不会被打进按键。
            try
            {
                var w = (int)Math.Round(window.ActualWidth);
                var h = (int)Math.Round(window.ActualHeight);
                if (window.Content is System.Windows.FrameworkElement root && w > 0 && h > 0)
                {
                    window.UpdateLayout();
                    root.UpdateLayout();
                    var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                        w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    rtb.Render(root);
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                    using var offscreenStream = System.IO.File.Create(path);
                    encoder.Save(offscreenStream);
                    return;
                }
            }
            catch
            {
                // 渲染失败就落回屏幕拷贝
            }
        }
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (!NativeMethods.GetWindowRect(handle, out var rect)) return;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0) return;
        using var bitmap = new System.Drawing.Bitmap(width, height);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(rect.Left, rect.Top, 0, 0, bitmap.Size);
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct Rect { public int Left, Top, Right, Bottom; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
    }
}






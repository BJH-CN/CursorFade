using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace CursorFade;

internal sealed class TrayContext : ApplicationContext
{
    private readonly AppConfig _config;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _timer;

    private bool _faded;
    private long _lastHitTick;

    // 测试预览锁定：>0 时主循环挂起状态评估，保证完整显示 N 个 tick
    private int _testTicksRemaining;

    // 渐变过渡（独立 Timer 驱动，避免阻塞主循环）
    private readonly System.Windows.Forms.Timer _transTimer;
    private readonly Queue<int> _transSteps = new(); // 每步一个不透明度%；-1 = 还原原图

    // 预热状态：进行中时淡化触发走"等待"而非同步生成，避免打字瞬间卡顿
    private volatile bool _prewarmDone;

    // 淡化周期日志聚合：只在周期 ≥3s 时落一条，短抖动不记录
    private long _fadeStartTick;
    private string _fadeEvidence = string.Empty;
    private int _fadeFailCount;
    private bool _fadeFailLogged;

    // 同一会话内每类"跳过学习"只记一次，防止刷屏
    private readonly HashSet<string> _skipLearnLogged = new(StringComparer.OrdinalIgnoreCase);

    // 临时例外（本次运行）：不持久化，且目标程序退出即自动移除 —— 生命周期绑定目标进程
    private readonly HashSet<string> _sessionExcludes = new(StringComparer.OrdinalIgnoreCase);
    private int _sessionScanCounter;

    // 内存看门狗：私有内存连续超限时先尝试回收，仍超限则暂停淡化并还原光标（不修改用户设置）
    private const long MemoryWatchBytes = 300L * 1024 * 1024;
    private const int MemoryCheckTicks = 50;     // 50 × 80ms ≈ 4s
    private readonly Process _selfProcess = Process.GetCurrentProcess();
    private int _memCheckCounter;
    private int _memOverCount;
    private bool _runtimePaused;

    // 检查更新防重入 / 是否已有待安装的手动更新
    private bool _updateBusy;
    private bool _updatePrepared;

    public TrayContext()
    {
        _config = AppConfig.Load();
        foreach (var cls in _config.LearnedClasses) ImeWatcher.LearnedClasses.Add(cls);

        // 上次异常退出可能留下淡化状态，启动时先用注册表原图自愈
        CursorFader.Heal();

        ImeWatcher.Install();

        _tray = new NotifyIcon
        {
            Icon = BuildIcon(),
            Visible = true,
            Text = "光标遮挡优化"
        };
        _tray.DoubleClick += (_, _) => ToggleEnabled();
        RebuildMenu();

        _tray.BalloonTipTitle = "光标遮挡优化已启动";
        _tray.BalloonTipText = "打字时输入法候选框压到指针会自动淡出。右键托盘图标可调强度或退出。";
        _tray.ShowBalloonTip(5000);

        _timer = new System.Windows.Forms.Timer { Interval = 80 };
        _timer.Tick += OnTick;
        _timer.Start();

        _transTimer = new System.Windows.Forms.Timer { Interval = 30 };
        _transTimer.Tick += OnTransitionTick;

        Prewarm();
        UpdateTooltip();
    }

    // ---------- 预热 ----------

    private void Prewarm()
    {
        int opacity = _config.Opacity;
        bool fadeWhole = _config.FadePointer;
        int[] anchors = _config.FadeTransition
            ? BuildTransitionSteps(100, opacity).Where(v => v != opacity).ToArray()
            : Array.Empty<int>();
        _prewarmDone = false;
        Task.Run(() =>
        {
            try
            {
                // 先保证目标档（核心功能），再预热渐变锚点档（丝滑过渡）
                foreach (var (_, regName) in CursorMetrics.Targets)
                {
                    var src = CursorMetrics.GetCursorPath(regName);
                    if (src == null) continue;
                    try
                    {
                        AniFader.EnsureFaded(src, opacity, fadeWhole);
                    }
                    catch (Exception ex)
                    {
                        Log.Write($"预热失败({regName}): {ex.Message}");
                    }
                }
                foreach (var anchor in anchors)
                {
                    foreach (var (_, regName) in CursorMetrics.Targets)
                    {
                        var src = CursorMetrics.GetCursorPath(regName);
                        if (src == null) continue;
                        try
                        {
                            AniFader.EnsureFaded(src, anchor, fadeWhole);
                        }
                        catch
                        {
                            // 锚点档预热失败只影响过渡档数，降级即可
                        }
                    }
                }
            }
            finally
            {
                _prewarmDone = true;
            }
        });
    }

    /// <summary>
    /// 生成渐变档位序列（ease-out：先快速接近目标、再缓缓收尾），共 5 步，不含起点。
    /// 终点值保证等于 to。
    /// </summary>
    private static int[] BuildTransitionSteps(int from, int to)
    {
        const int n = 5;
        var steps = new List<int>(n);
        for (int i = 1; i <= n; i++)
        {
            double t = i / (double)n;
            double e = 1 - (1 - t) * (1 - t);   // easeOutQuad
            int v = i == n ? to : (int)Math.Round(from + (to - from) * e);
            if (steps.Count == 0 || v != steps[^1]) steps.Add(v);
        }
        return steps.ToArray();
    }

    /// <summary>
    /// 收集指定不透明度的淡化光标项。
    /// available=false 表示预热未完成且缓存缺失（调用方应本轮跳过、下轮重试，不阻塞生成）。
    /// </summary>
    private (bool Available, List<(uint Id, string FadedPath, string OriginalPath)> Items) CollectFadedItems(int alpha)
    {
        var items = new List<(uint Id, string FadedPath, string OriginalPath)>();
        bool fadeWhole = _config.FadePointer;
        foreach (var (id, regName) in CursorMetrics.Targets)
        {
            var original = CursorMetrics.GetCursorPath(regName);
            if (original == null) continue;
            var faded = AniFader.GetCachedPath(original, alpha, fadeWhole);
            if (faded == null)
            {
                if (!_prewarmDone) return (false, items); // 等预热
                faded = AniFader.EnsureFaded(original, alpha, fadeWhole);
                if (faded == null) continue;
            }
            items.Add((id, faded, original));
        }
        return (true, items);
    }

    // ---------- 主循环 ----------

    private void OnTick(object? sender, EventArgs e)
    {
        try
        {
            // 内存看门狗：即使用户处于暂停状态也持续监测
            if (++_memCheckCounter >= MemoryCheckTicks)
            {
                _memCheckCounter = 0;
                CheckMemory();
            }

            // 前台观测放最前：任何分支都不跳过，保证菜单打开时缓存足够新鲜
            var fg = ImeWatcher.ForegroundProcessName();

            // 临时例外的生命周期绑定"目标程序"：目标进程退出即自动移除（每 6 tick≈480ms 扫一次）
            if (_sessionExcludes.Count > 0 && ++_sessionScanCounter >= 6)
            {
                _sessionScanCounter = 0;
                foreach (var app in _sessionExcludes.ToList())
                {
                    if (!ImeWatcher.IsProcessRunning(app))
                    {
                        _sessionExcludes.Remove(app);
                        Log.Write($"临时例外移除「{app}」：目标程序已退出");
                    }
                }
            }

            if (_testTicksRemaining > 0)
            {
                _testTicksRemaining--;
                return; // 测试预览期间锁定状态
            }
            if (_transSteps.Count > 0) return; // 渐变过渡进行中，暂停评估
            if (!_config.Enabled || _runtimePaused)
            {
                BeginUnfade();
                return;
            }

            // 例外应用（永久 + 本次运行）：前台在任一名单内时不淡化
            if (fg.Length > 0 &&
                (_config.ExcludeApps.Any(x => x.Equals(fg, StringComparison.OrdinalIgnoreCase)) ||
                 _sessionExcludes.Contains(fg)))
            {
                BeginUnfade();
                return;
            }

            bool hit = ImeWatcher.CandidatePresent(out var evidence, out var learntClass);
            if (hit && learntClass != null)
            {
                if (ImeWatcher.IsLearneableClass(learntClass))
                {
                    _config.LearnClass(learntClass);
                    ImeWatcher.LearnedClasses.Add(learntClass);
                    Log.Write($"学习候选窗类名: {learntClass}");
                }
                else if (_skipLearnLogged.Add(learntClass))
                {
                    Log.Write($"跳过通用类名（不学习）: {learntClass}");
                }
            }

            // 悬停提示(Tooltip)：窗口路线（类名语义模式 + 结构兜底）。
            // 检出即视为正在遮挡，与输入法同一条淡化管线
            if (!hit && _config.TooltipFade)
            {
                var tip = ImeWatcher.TooltipPresent();
                if (tip != null)
                {
                    hit = true;
                    evidence = tip;
                }
            }

            // 淡化仅在"输入行为 + 指针位于输入框内"同时成立时发生：
            // - 候选窗近旁（吸附于输入点，光标被盖住变箭头也视为在输入框内）→ 淡
            // - 打字中且指针呈文本光标（悬停在输入框内）→ 淡
            // 鼠标移出输入框范围 → 立即恢复，不随打字计时残留
            // 打字计时窗 1200ms（回退到"完全符合期望"版本的参数）：
            // 更长的窗口会让"结束输入/挪走指针"后的退出时机变迟钝
            if (!hit && _config.TextFieldFade &&
                ImeWatcher.TypingRecently(1200) && !ImeWatcher.LeftButtonDown() &&
                ImeWatcher.IsTextCursor())
            {
                hit = true;
                evidence = "输入文字中(指针在输入框内)";
            }

            if (hit)
            {
                _lastHitTick = Environment.TickCount64;
                BeginFade(evidence);
            }
            else if (_faded && Environment.TickCount64 - _lastHitTick > 500)
            {
                // 轻微滞回，避免候选窗逐键刷新时指针反复闪动
                BeginUnfade();
            }
        }
        catch (Exception ex)
        {
            Log.Write($"检测异常: {ex.Message}");
        }
    }

    /// <summary>
    /// 内存看门狗：私有内存超限持续两轮后尝试一次压缩回收；
    /// 仍超限则暂停淡化并还原光标，避免程序自身占用影响系统响应。
    /// </summary>
    private void CheckMemory()
    {
        try
        {
            _selfProcess.Refresh();
            long privateBytes = _selfProcess.PrivateMemorySize64;
            if (privateBytes <= MemoryWatchBytes)
            {
                _memOverCount = 0;
                return;
            }
            if (++_memOverCount < 2) return;

            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            _selfProcess.Refresh();
            privateBytes = _selfProcess.PrivateMemorySize64;
            if (privateBytes <= MemoryWatchBytes)
            {
                _memOverCount = 0;
                Log.Write($"内存看门狗: 压缩回收后降至 {privateBytes / (1024 * 1024)}MB");
                return;
            }

            _memOverCount = 0;
            if (_runtimePaused) return;
            _runtimePaused = true;
            long mb = privateBytes / (1024 * 1024);
            Log.Write($"内存看门狗触发: 私有内存 {mb}MB 超过 {MemoryWatchBytes / (1024 * 1024)}MB，已暂停淡化并还原光标");
            BeginUnfade();
            RebuildMenu();
            UpdateTooltip();
            _tray.ShowBalloonTip(5000, "已自动暂停淡化",
                $"程序内存占用达到 {mb}MB，已还原光标并暂停淡化。可在托盘菜单取消「暂停淡化（临时）」恢复，或重启本程序。",
                ToolTipIcon.Warning);
        }
        catch (Exception ex)
        {
            Log.Write($"内存看门狗异常: {ex.Message}");
        }
    }

    // ---------- 淡入 / 淡出 ----------

    private void BeginFade(string evidence)
    {
        if (_faded) return;

        var (available, items) = CollectFadedItems(_config.Opacity);
        if (!available) return;          // 预热未完成：本轮跳过，绝不卡住打字
        if (items.Count == 0)
        {
            if (++_fadeFailCount >= 3 && !_fadeFailLogged)
            {
                _fadeFailLogged = true;
                Log.Write("淡化文件连续生成失败，本会话暂停尝试（重启后恢复）");
            }
            return;
        }
        _fadeFailCount = 0;
        _fadeFailLogged = false;

        _faded = true;
        _fadeStartTick = Environment.TickCount64;
        _fadeEvidence = evidence;
        UpdateTooltip();

        if (_config.FadeTransition)
        {
            // 原图(100%) → 目标：5 档 ease-out 渐进；StartTransition 会立即应用第一档
            StartTransition(new Queue<int>(BuildTransitionSteps(100, _config.Opacity)));
            return;
        }
        ApplyItems(items);
    }

    private void BeginUnfade()
    {
        if (!_faded) return;

        _faded = false;
        UpdateTooltip();
        FlushFadeLog();

        if (_config.FadeTransition)
        {
            // 目标 → 原图：末档 100% 即还原原图（-1），同样 5 档渐进
            var steps = BuildTransitionSteps(_config.Opacity, 100).ToList();
            if (steps[^1] == 100) steps[^1] = -1;
            else steps.Add(-1);
            StartTransition(new Queue<int>(steps));
            return;
        }
        StopTransition();
        CursorFader.Restore();
    }

    /// <summary>淡化周期 ≥3s 才落一条日志（含触发原因），短抖动/测试不污染日志。</summary>
    private void FlushFadeLog()
    {
        long duration = Environment.TickCount64 - _fadeStartTick;
        if (duration >= 3000)
            Log.Write($"淡化 {duration / 1000.0:F1}s <- {_fadeEvidence}");
    }

    private void ApplyItems(List<(uint Id, string FadedPath, string OriginalPath)> items)
        => CursorFader.Apply(items);

    // ---------- 渐变过渡 ----------

    private void StartTransition(Queue<int> steps)
    {
        StopTransition();
        while (steps.Count > 0) _transSteps.Enqueue(steps.Dequeue());
        AdvanceTransition();
        if (_transSteps.Count > 0) _transTimer.Start();
    }

    private void StopTransition()
    {
        _transSteps.Clear();
        _transTimer.Stop();
    }

    private void OnTransitionTick(object? sender, EventArgs e)
    {
        try
        {
            AdvanceTransition();
        }
        catch (Exception ex)
        {
            Log.Write($"过渡异常: {ex.Message}");
            StopTransition();
            CursorFader.Restore();
        }
    }

    private void AdvanceTransition()
    {
        if (_transSteps.Count == 0)
        {
            _transTimer.Stop();
            return;
        }

        int step = _transSteps.Dequeue();
        if (step < 0)
        {
            CursorFader.Restore();
        }
        else
        {
            var (ready, items) = CollectFadedItems(step);
            if (ready && items.Count > 0) ApplyItems(items);
            // 缺档时跳过该步直接进入下一步，保证过渡总能走完
        }

        if (_transSteps.Count == 0) _transTimer.Stop();
    }

    // ---------- 菜单动作 ----------

    private void ToggleEnabled()
    {
        _config.Enabled = !_config.Enabled;
        if (_config.Enabled) _runtimePaused = false;
        _config.Save();
        if (!_config.Enabled) BeginUnfade();
        RebuildMenu();
        UpdateTooltip();
    }

    private void SetCursorSize(int size)
    {
        StopTransition();
        if (_faded)
        {
            _faded = false;
            FlushFadeLog();
        }
        if (!CursorMetrics.SetDesiredSize(size))
        {
            Log.Write($"切换光标大小失败: 无法写入注册表 ({size}px)");
            return;
        }
        CursorFader.RestoreAllFromScheme(size);
        Log.Write($"切换光标大小: {size}px");
        RebuildMenu();
        UpdateTooltip();
    }

    private void SetOpacity(int percent)
    {
        _config.Opacity = percent;
        _config.Save();
        StopTransition();
        BeginUnfade();
        RebuildMenu();
        UpdateTooltip();
        Prewarm();
    }

    private void RebuildMenu()
    {
        var menu = new ContextMenuStrip();

        var enabled = new ToolStripMenuItem("启用遮挡淡化")
        {
            Checked = _config.Enabled,
            CheckOnClick = true
        };
        var pause = new ToolStripMenuItem("暂停淡化（临时，不保存设置）")
        {
            Checked = _runtimePaused,
            CheckOnClick = true
        };
        enabled.CheckedChanged += (_, _) =>
        {
            _config.Enabled = enabled.Checked;
            if (enabled.Checked && _runtimePaused)
            {
                _runtimePaused = false;
                pause.Checked = false;
            }
            _config.Save();
            if (!_config.Enabled) BeginUnfade();
            UpdateTooltip();
        };
        pause.CheckedChanged += (_, _) =>
        {
            _runtimePaused = pause.Checked;
            if (_runtimePaused) BeginUnfade();
            UpdateTooltip();
        };
        menu.Items.Add(enabled);
        menu.Items.Add(pause);

        var opacity = new ToolStripMenuItem("淡出强度");
        (int Value, string Label)[] options =
        {
            (0, "0%（完全隐藏角色）"),
            (15, "15%"),
            (20, "20%"),
            (30, "30%"),
            (40, "40%"),
            (50, "50%"),
        };
        foreach (var (value, label) in options)
        {
            var item = new ToolStripMenuItem(label)
            {
                Checked = _config.Opacity == value
            };
            item.Click += (_, _) => SetOpacity(value);
            opacity.DropDownItems.Add(item);
        }
        menu.Items.Add(opacity);

        // 光标大小：同时调整系统设置（CursorBaseSize / 辅助功能 CursorSize）并立即按新尺寸重载全部光标
        var cursorSize = new ToolStripMenuItem("光标大小");
        int currentSize = CursorMetrics.DesiredSize;
        int[] sizeOptions = { 32, 48, 64, 80, 96, 128, 256 };
        foreach (int size in sizeOptions)
        {
            var item = new ToolStripMenuItem($"{size}px") { Checked = currentSize == size };
            item.Click += (_, _) => SetCursorSize(size);
            cursorSize.DropDownItems.Add(item);
        }
        menu.Items.Add(cursorSize);

        var transition = new ToolStripMenuItem("切换时渐变过渡")
        {
            Checked = _config.FadeTransition,
            CheckOnClick = true
        };
        transition.CheckedChanged += (_, _) =>
        {
            _config.FadeTransition = transition.Checked;
            _config.Save();
            Prewarm(); // 预热渐变中间档
        };
        menu.Items.Add(transition);

        // 指针本体也一起淡化：默认关闭（仅淡化角色动图）；开启后整只光标按当前强度统一淡化
        var pointerFade = new ToolStripMenuItem("指针本体也一起淡化")
        {
            Checked = _config.FadePointer,
            CheckOnClick = true
        };
        pointerFade.CheckedChanged += (_, _) =>
        {
            _config.FadePointer = pointerFade.Checked;
            _config.Save();
            StopTransition();
            BeginUnfade();
            Prewarm();
            UpdateTooltip();
        };
        menu.Items.Add(pointerFade);

        var textField = new ToolStripMenuItem("输入且指针在输入框内时淡出")
        {
            Checked = _config.TextFieldFade,
            CheckOnClick = true
        };
        textField.CheckedChanged += (_, _) =>
        {
            _config.TextFieldFade = textField.Checked;
            _config.Save();
        };
        menu.Items.Add(textField);

        // 悬停提示(Tooltip)出现时淡出：独立开关（窗口语义模式/结构兜底）
        var tooltipFade = new ToolStripMenuItem("悬停提示(Tooltip)出现时淡出")
        {
            Checked = _config.TooltipFade,
            CheckOnClick = true
        };
        tooltipFade.CheckedChanged += (_, _) =>
        {
            _config.TooltipFade = tooltipFade.Checked;
            _config.Save();
        };
        menu.Items.Add(tooltipFade);

        // 例外：临时（目标程序退出即失效）与永久（写入配置，重启仍生效）
        var sessionMenu = BuildExcludeMenu("临时例外（退出该程序即恢复）", session: true);
        menu.Items.Add(sessionMenu);
        var permaMenu = BuildExcludeMenu("永久例外（重启仍生效）", session: false);
        menu.Items.Add(permaMenu);

        var autoStart = new ToolStripMenuItem("开机自启")
        {
            Checked = AppConfig.IsAutoStartEnabled,
            CheckOnClick = true
        };
        autoStart.CheckedChanged += (_, _) => AppConfig.SetAutoStart(autoStart.Checked);
        menu.Items.Add(autoStart);

        menu.Items.Add(new ToolStripSeparator());

        var test = new ToolStripMenuItem("测试淡出效果（2 秒）");
        test.Click += (_, _) =>
        {
            StopTransition();
            if (_faded) // 先还原，保证能看到"进入淡出"的过程
            {
                _faded = false;
                CursorFader.Restore();
            }
            _lastHitTick = 0;
            BeginFade("手动测试");
            _testTicksRemaining = 25; // 25 × 80ms = 2s 内主循环不改状态
        };
        menu.Items.Add(test);

        var restore = new ToolStripMenuItem("立即还原光标（光标异常时优先尝试）");
        restore.Click += (_, _) =>
        {
            StopTransition();
            if (_faded)
            {
                _faded = false;
                FlushFadeLog();
            }
            CursorFader.Restore();
            _lastHitTick = 0;
        };
        menu.Items.Add(restore);

        var log = new ToolStripMenuItem("查看日志");
        log.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{Log.FilePath}\"") { UseShellExecute = true });
            }
            catch
            {
                // 打开失败时忽略
            }
        };
        menu.Items.Add(log);

        var update = new ToolStripMenuItem($"检查更新（当前 v{Updater.CurrentVersionText}）");
        update.Click += async (_, _) => await CheckForUpdatesAsync();
        menu.Items.Add(update);

        menu.Items.Add(new ToolStripSeparator());

        var restart = new ToolStripMenuItem("重启本程序（状态异常时用）");
        restart.Click += (_, _) => RestartApp();
        menu.Items.Add(restart);

        var exit = new ToolStripMenuItem("退出");
        exit.Click += (_, _) => ExitApplication();
        menu.Items.Add(exit);

        var old = _tray.ContextMenuStrip;
        _tray.ContextMenuStrip = menu;
        old?.Dispose();
    }

    /// <summary>
    /// 构建"例外"子菜单（临时/永久共用结构）：每次展开时实时识别当前前台应用并重建条目。
    /// session=true → 本次运行内生效，退出程序自动重置；false → 写入配置，重启仍生效。
    /// </summary>
    private ToolStripMenuItem BuildExcludeMenu(string title, bool session)
    {
        var menu = new ToolStripMenuItem(title);
        menu.DropDownOpening += (_, _) =>
        {
            menu.DropDownItems.Clear();

            var fg = ImeWatcher.ForegroundProcessName();
            bool hasList = session ? _sessionExcludes.Count > 0 : _config.ExcludeApps.Count > 0;

            if (fg.Length > 0)
            {
                bool inList = session
                    ? _sessionExcludes.Contains(fg)
                    : _config.ExcludeApps.Any(x => x.Equals(fg, StringComparison.OrdinalIgnoreCase));

                var toggle = new ToolStripMenuItem(session
                    ? (inList
                        ? $"✔ 「{fg}」临时不淡化 — 点击立即恢复"
                        : $"＋ 暂停在「{fg}」中淡化 — 退出该程序后自动恢复")
                    : (inList
                        ? $"✔ 「{fg}」已永久排除 — 点击恢复此应用"
                        : $"＋ 将「{fg}」加入永久例外 — 重启后仍然生效"));
                toggle.Click += (_, _) =>
                {
                    if (session)
                    {
                        if (inList)
                        {
                            _sessionExcludes.Remove(fg);
                            Log.Write($"临时例外手动移除「{fg}」");
                        }
                        else
                        {
                            _sessionExcludes.Add(fg);
                            Log.Write($"临时例外加入「{fg}」（退出该程序后自动恢复）");
                        }
                    }
                    else
                    {
                        if (inList)
                        {
                            _config.ExcludeApps.RemoveAll(x => x.Equals(fg, StringComparison.OrdinalIgnoreCase));
                            Log.Write($"永久例外移除「{fg}」");
                        }
                        else
                        {
                            if (!_config.ExcludeApps.Any(x => x.Equals(fg, StringComparison.OrdinalIgnoreCase)))
                                _config.ExcludeApps.Add(fg);
                            Log.Write($"永久例外加入「{fg}」");
                        }
                        _config.Save();
                    }
                };
                menu.DropDownItems.Add(toggle);
            }
            else
            {
                menu.DropDownItems.Add(new ToolStripMenuItem("（请先切换到目标窗口，再打开菜单）") { Enabled = false });
            }

            if (hasList)
            {
                menu.DropDownItems.Add(new ToolStripSeparator());
                menu.DropDownItems.Add(new ToolStripMenuItem(session
                    ? "这些应用临时不淡化（退出该程序即自动恢复，点击条目立即移除）："
                    : "这些应用永久不淡化（点击条目恢复）：") { Enabled = false });

                var list = session
                    ? _sessionExcludes.ToList()
                    : _config.ExcludeApps.ToList();
                foreach (var app in list)
                {
                    var item = new ToolStripMenuItem($"    {app}");
                    item.Click += (_, _) =>
                    {
                        if (session) _sessionExcludes.Remove(app);
                        else _config.ExcludeApps.RemoveAll(x => x.Equals(app, StringComparison.OrdinalIgnoreCase));
                        if (!session) _config.Save();
                    };
                    menu.DropDownItems.Add(item);
                }
            }
        };
        return menu;
    }

    private void UpdateTooltip()
    {
        string state = !_config.Enabled ? "已暂停" : _runtimePaused ? "已暂停(临时)" : _faded ? "淡出中" : "已启用";
        string text = $"光标遮挡优化 v{Updater.CurrentVersionText} · {state} · {_config.Opacity}%";
        _tray.Text = text.Length > 63 ? text[..63] : text;
    }

    // ---------- 在线更新 ----------

    private async Task CheckForUpdatesAsync()
    {
        if (_updateBusy) return;
        if (_updatePrepared)
        {
            MessageBox.Show(
                "新版已经下载并准备好，正在等待你手动关闭旧版。\n\n请右键托盘图标 →「退出」，关闭后会自动替换并启动新版。",
                "CursorFade 检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _updateBusy = true;
        try
        {
            _tray.ShowBalloonTip(3000, "正在检查更新", "正在连接 GitHub Releases…", ToolTipIcon.Info);
            var info = await Updater.FetchLatestAsync();
            if (info == null)
            {
                Log.Write("检查更新失败：无法访问 GitHub");
                _tray.ShowBalloonTip(6000, "检查更新失败",
                    "无法连接 GitHub（可能是网络受限）。可手动打开 GitHub Releases 页面下载新版覆盖。", ToolTipIcon.Warning);
                return;
            }

            var current = Updater.CurrentVersion;
            if (!Updater.IsNewer(info.Version, current))
            {
                Log.Write($"检查更新：已是最新 v{Updater.CurrentVersionText}（远端 {info.Tag}）");
                _tray.ShowBalloonTip(4000, "已是最新版本", $"当前 v{Updater.CurrentVersionText} 已是最新版本。", ToolTipIcon.Info);
                return;
            }

            if (string.IsNullOrEmpty(info.AssetUrl))
            {
                MessageBox.Show(
                    $"发现新版本 {info.Tag}（当前 v{Updater.CurrentVersionText}），但该 Release 没有可自动下载的 zip/exe 资源。\n\n请前往发布页手动下载：\n{info.ReleaseUrl}",
                    "CursorFade 检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            int otherCount = 0;
            try
            {
                otherCount = Process.GetProcessesByName("CursorFade").Count(p =>
                {
                    using (p) return p.Id != Environment.ProcessId;
                });
            }
            catch
            {
                // 统计失败不影响更新
            }
            string otherNote = otherCount > 0 ? $"\n（另检测到 {otherCount} 个 CursorFade 进程，建议一并退出）" : "";

            string notes = string.IsNullOrWhiteSpace(info.Notes) ? "" : "\n\n更新内容：\n" + TrimNotes(info.Notes!, 420);
            var choice = MessageBox.Show(
                $"发现新版本 {info.Tag}（当前 v{Updater.CurrentVersionText}）。{notes}{otherNote}\n\n" +
                "旧版本正在运行，请选择关闭方式：\n" +
                "「是」自动关闭旧版并更新：程序自动还原光标并退出，随后替换文件、启动新版（推荐）；\n" +
                "「否」手动关闭旧版：先下载并准备好新版，之后由你手动退出旧版（托盘 → 退出），退出后再自动替换并启动新版；\n" +
                "「取消」暂不更新。",
                "CursorFade 检查更新", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
            if (choice == DialogResult.Cancel) return;
            bool manualClose = choice == DialogResult.No;

            _tray.ShowBalloonTip(6000, "正在下载更新", $"正在下载 {info.Tag}，请稍候…", ToolTipIcon.Info);
            Log.Write($"开始下载更新: v{Updater.CurrentVersionText} -> {info.Tag} ({info.AssetName})，关闭方式={(manualClose ? "手动" : "自动")}");

            PreparedUpdate prepared;
            try
            {
                prepared = await Updater.DownloadAndPrepareAsync(info);
            }
            catch (Exception ex)
            {
                Log.Write($"下载更新失败: {ex.GetType().Name} {ex.Message}");
                MessageBox.Show(
                    $"下载或解压更新失败：{ex.Message}\n\n请前往发布页手动下载新版：\n{info.ReleaseUrl}",
                    "CursorFade 检查更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (manualClose)
                PrepareManualUpdate(prepared, info.Tag);
            else
                ApplyUpdateAndExit(prepared, info.Tag);
        }
        catch (Exception ex)
        {
            Log.Write($"检查更新异常: {ex.GetType().Name} {ex.Message}");
            _tray.ShowBalloonTip(5000, "检查更新失败", ex.Message, ToolTipIcon.Warning);
        }
        finally
        {
            _updateBusy = false;
        }
    }

    /// <summary>
    /// 手动关闭旧版模式：先拉起等待脚本（最长等 30 分钟），保持旧版继续运行，
    /// 用户手动退出或结束后由脚本替换文件并启动新版。
    /// </summary>
    private void PrepareManualUpdate(PreparedUpdate prepared, string newTag)
    {
        var exe = Environment.ProcessPath;
        if (exe == null)
        {
            Log.Write("准备手动更新失败：无法获取当前程序路径");
            return;
        }
        if (!Updater.LaunchHelper(Environment.ProcessId, prepared.ExePath, exe, copy: true, cleanupDir: prepared.CleanupDir, waitSeconds: 1800))
        {
            Log.Write("准备手动更新失败：无法启动更新脚本");
            MessageBox.Show("无法启动更新脚本，请手动退出后覆盖 CursorFade.exe。", "CursorFade 检查更新",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _updatePrepared = true;
        Log.Write($"新版 {newTag} 已准备就绪（手动关闭旧版后安装）");
        _tray.ShowBalloonTip(8000, "新版已就绪", "请手动退出旧版（托盘右键 →「退出」），退出后会自动替换并启动新版。", ToolTipIcon.Info);
        MessageBox.Show(
            $"新版 {newTag} 已下载并准备就绪。\n\n请现在手动关闭旧版本：\n右键托盘图标 →「退出」（或在任务管理器中结束 CursorFade）。\n\n关闭后会自动完成文件替换并启动新版本，无需其他操作。",
            "CursorFade 检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static string TrimNotes(string notes, int max)
    {
        var clean = notes.Replace("\r\n", "\n").Trim();
        return clean.Length <= max ? clean : clean[..max] + "…";
    }

    /// <summary>用已准备好的新版 exe 覆盖当前程序并重启：还原光标→拉起更新脚本→退出自身。</summary>
    private void ApplyUpdateAndExit(PreparedUpdate prepared, string newTag)
    {
        var exe = Environment.ProcessPath;
        if (exe == null)
        {
            Log.Write("自动更新失败：无法获取当前程序路径");
            return;
        }

        StopTransition();
        if (_faded)
        {
            _faded = false;
            FlushFadeLog();
        }
        CursorFader.Restore();

        if (!Updater.LaunchHelper(Environment.ProcessId, prepared.ExePath, exe, copy: true, cleanupDir: prepared.CleanupDir))
        {
            Log.Write("自动更新失败：无法启动更新脚本");
            MessageBox.Show("无法启动更新脚本，请手动退出后覆盖 CursorFade.exe。", "CursorFade 检查更新",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        Log.Write($"准备自动更新: v{Updater.CurrentVersionText} -> {newTag}，等待替换并重启");
        _timer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        ImeWatcher.Uninstall();
        ExitThread();
    }

    /// <summary>
    /// 重启本程序：先还原光标，由隐藏脚本等待本进程退出后再拉起新实例（避免固定延时与单实例锁竞争）。
    /// 用于卡死/状态诡异时的一键自恢复。
    /// </summary>
    private void RestartApp()
    {
        var exe = Environment.ProcessPath;
        if (exe == null)
        {
            Log.Write("重启失败：无法获取程序路径");
            return;
        }

        StopTransition();
        if (_faded)
        {
            _faded = false;
            FlushFadeLog();
        }
        CursorFader.Restore();

        if (!Updater.LaunchHelper(Environment.ProcessId, exe, exe, copy: false, cleanupDir: null))
        {
            Log.Write("重启失败：无法启动等待脚本");
            return;
        }

        Log.Write("重启本程序");
        _timer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        ImeWatcher.Uninstall();
        ExitThread();
    }

    private void ExitApplication()
    {
        StopTransition();
        if (_faded)
        {
            _faded = false;
            FlushFadeLog();
        }
        CursorFader.Restore();
        _timer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        ImeWatcher.Uninstall();
        Log.Write("退出");
        ExitThread();
    }

    private static Icon BuildIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var fill = new SolidBrush(Color.FromArgb(240, 118, 199, 255));
            g.FillEllipse(fill, 1, 1, 30, 30);
            using var pen = new Pen(Color.FromArgb(255, 16, 52, 92), 4)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawLine(pen, 16, 9, 16, 23);
            g.DrawLine(pen, 10, 9, 22, 9);
            g.DrawLine(pen, 10, 23, 22, 23);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}

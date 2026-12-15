using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CodexQuotaWidget.Codex;
using CodexQuotaWidget.Core;
using Forms = System.Windows.Forms;

namespace CodexQuotaWidget.App;

public partial class App : System.Windows.Application
{
    internal const string WatchCodexArgument = "--watch-codex";
    internal const string ManagedByCodexArgument = "--managed-by-codex";
    private const string WidgetMutexName = "Local\\CodexQuotaWidget.Widget";
    private const string WatcherMutexName = "Local\\CodexQuotaWidget.CodexWatcher";
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly string _codexHome = CodexAccountStamp.Home;
    private CodexAccountStamp _account;
    private CancellationTokenSource _accountLifetime = new();
    private bool _switchPending;
    private Action<QuotaSnapshot>? _onSnapshot;
    private readonly SettingsStore _settingsStore = new();
    private readonly ResetCreditsClient _resetCreditsClient = new();
    private MainWindow? _window;
    private WidgetSettings _settings = new();
    private Forms.NotifyIcon? _trayIcon;
    private Icon? _trayEmojiIcon;
    private CodexQuotaService? _service;
    private QuotaSnapshot? _snapshot;
    private IReadOnlyList<ResetCredit> _resetCredits = [];
    private DateTimeOffset? _lastResetCreditsAttemptAt;
    private bool _isExiting;
    private bool _isWatcher;
    private bool _managedByCodex;
    private Mutex? _instanceMutex;
    private Task? _codexLifecycleTask;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _isWatcher = e.Args.Contains(WatchCodexArgument, StringComparer.OrdinalIgnoreCase);
        _managedByCodex = e.Args.Contains(ManagedByCodexArgument, StringComparer.OrdinalIgnoreCase);

        if (_isWatcher)
        {
            if (!TryAcquireSingleInstance(WatcherMutexName))
            {
                Shutdown();
                return;
            }

            _ = RunCodexWatcherAsync(_lifetime.Token);
            return;
        }

        if (!TryAcquireSingleInstance(WidgetMutexName))
        {
            Shutdown();
            return;
        }

        try
        {
            _settings = _settingsStore.Load();
            _account = CodexAccountStamp.Read(_codexHome);
            _settings.ValidateReminderCache(_account);
            if (_settings.FollowCodexLifecycle)
            {
                // Refresh the registered path after an app update or a moved release folder.
                StartupRegistration.TrySetEnabled(true, out _);
            }
            _window = new MainWindow(
                _settings.SelectedPeriod,
                _settings.IsMinimal,
                _settings.Theme,
                _settings.Language,
                _settings.ResetCreditExpiresAt,
                _settings.ResetCreditReminderEnabled,
                _settings.FollowCodexLifecycle);
            RestorePosition(_window, _settings);
            _window.RefreshRequested += () => _ = RefreshAsync(forceResetCredits: true);
            _window.PeriodSelected += SelectPeriod;
            _window.MinimalModeSelected += SelectMinimalMode;
            _window.ThemeSelected += SelectTheme;
            _window.LanguageSelected += SelectLanguage;
            _window.TrayEmojiRequested += ConfigureTrayEmoji;
            _window.ResetReminderToggled += SetResetReminderEnabled;
            _window.FollowCodexLifecycleToggled += SetFollowCodexLifecycle;
            _window.ExitRequested += () => _ = ShutdownAsync();
            _window.PositionChanged += SavePosition;
            _window.Show();

            CreateTrayIcon();
            _ = RefreshAsync(forceResetCredits: true);
            _ = WatchAccountAsync(_lifetime.Token);
            _ = RunPeriodicRefreshAsync(_lifetime.Token);
            if (_managedByCodex || _settings.FollowCodexLifecycle)
            {
                BeginCodexLifecycleMonitoring();
            }
        }
        catch (Exception exception)
        {
            WriteStartupFailure(exception);
            System.Windows.MessageBox.Show(
                T("Codex 额度浮窗启动失败。诊断信息已写入本机日志。", "Codex Quota Widget could not start. Diagnostic details were written to the local log."),
                "CodexQuotaWidget",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _lifetime.Cancel();
        _accountLifetime.Cancel();
        _accountLifetime.Dispose();
        ReleaseSingleInstance();
        base.OnExit(e);
    }

    private bool TryAcquireSingleInstance(string name)
    {
        var mutex = new Mutex(initiallyOwned: true, name, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return false;
        }

        _instanceMutex = mutex;
        return true;
    }

    private void ReleaseSingleInstance()
    {
        if (_instanceMutex is null)
        {
            return;
        }

        try
        {
            _instanceMutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }
        finally
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
    }

    private static void WriteStartupFailure(Exception exception)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CodexQuotaWidget");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "startup-errors.log"),
                $"[{DateTimeOffset.Now:O}] {exception}\n");
        }
        catch
        {
        }
    }

    // These continuations stay on the UI dispatcher. Invalidate first, then wait
    // one quiet tick for Cockpit to finish replacing the files before reconnecting.
    private async Task WatchAccountAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var stamp = CodexAccountStamp.Read(_codexHome);
                if (stamp != _account)
                {
                    _account = stamp;
                    _switchPending = true;
                    _accountLifetime.Cancel();
                    _accountLifetime.Dispose();
                    _accountLifetime = new CancellationTokenSource();
                    _snapshot = null;
                    _resetCredits = [];
                    _lastResetCreditsAttemptAt = null;
                    _settings.ValidateReminderCache(default);
                    _settingsStore.Save(_settings);
                    _window?.BeginAccountSwitch();
                }
                else if (_switchPending)
                {
                    _switchPending = false;
                    _ = ReconnectAsync(_accountLifetime.Token);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private bool IsCurrent(CancellationToken token) =>
        !_isExiting && !token.IsCancellationRequested && !_switchPending &&
        _account == CodexAccountStamp.Read(_codexHome);

    private async Task ReconnectAsync(CancellationToken token)
    {
        await RefreshAsync(forceResetCredits: true, reconnect: true);
        if (!IsCurrent(token) || _snapshot is not null)
        {
            return;
        }

        // A switch can finish before the new login is ready for its first query.
        try { await Task.Delay(TimeSpan.FromSeconds(3), token); }
        catch (OperationCanceledException) { return; }
        if (IsCurrent(token) && _snapshot is null)
        {
            await RefreshAsync(forceResetCredits: true, reconnect: true);
        }
    }

    private async Task RefreshAsync(bool forceResetCredits, bool reconnect = false)
    {
        if (_isExiting || _window is null || _switchPending)
        {
            return;
        }

        var token = _accountLifetime.Token;
        try { await _refreshGate.WaitAsync(token); }
        catch (OperationCanceledException) { return; }
        try
        {
            if (!IsCurrent(token)) return;
            _window.SetStatus(T("正在同步…", "Syncing…"), isError: false);
            if (reconnect || _service is null)
            {
                await DisposeServiceAsync();
                if (!IsCurrent(token)) return;
                var service = new CodexQuotaService(new CodexAppServerClient());
                _service = service;
                _onSnapshot = snapshot => Dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(service, _service) || !IsCurrent(token)) return;
                    _snapshot = snapshot;
                    _window.RenderSnapshot(snapshot, _settings.SelectedPeriod);
                    _window.SetStatus($"{T("已同步 ", "Synced ")}{snapshot.SyncedAt:HH:mm:ss}", false);
                    CheckResetReminder();
                });
                service.SnapshotReceived += _onSnapshot;
                await service.StartAsync(token);
            }
            else
            {
                await _service.RefreshAsync(token);
            }

            if (IsCurrent(token)) await RefreshResetCreditsAsync(forceResetCredits, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            await DisposeServiceAsync();
            if (!IsCurrent(token)) return;
            var message = exception.InnerException?.Message ?? exception.Message;
            _window.SetStatus($"{T("同步失败：", "Sync failed: ")}{Shorten(message, 48)}", true);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task RunPeriodicRefreshAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await RefreshAsync(forceResetCredits: false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void SelectPeriod(QuotaPeriod period)
    {
        _settings.SelectedPeriod = period;
        _window?.SetSelectedPeriod(period);
        if (_snapshot is not null)
        {
            _window?.RenderSnapshot(_snapshot, period);
        }
        _settingsStore.Save(_settings);
        UpdateTrayChecks();
    }

    private void SelectMinimalMode(bool isMinimal)
    {
        _settings.IsMinimal = isMinimal;
        _window?.SetMinimalMode(isMinimal);
        _settingsStore.Save(_settings);
        UpdateTrayChecks();
    }

    private void SelectTheme(WidgetTheme theme)
    {
        _settings.Theme = theme;
        _window?.ApplyTheme(theme);
        _settingsStore.Save(_settings);
        UpdateTrayChecks();
    }

    private void SelectLanguage(UiLanguage language)
    {
        _settings.Language = language;
        _settingsStore.Save(_settings);
        _window?.SetLanguage(language);
        if (_snapshot is not null)
        {
            _window?.RenderSnapshot(_snapshot, _settings.SelectedPeriod);
            _window?.SetStatus($"{T("已同步 ", "Synced ")}{_snapshot.SyncedAt:HH:mm:ss}", isError: false);
        }

        RebuildTrayMenu();
    }

    private void ConfigureTrayEmoji()
    {
        if (_window is null)
        {
            return;
        }

        var dialog = new TrayEmojiDialog(_settings.TrayEmoji, _settings.Theme, _settings.Language);
        if (_window.IsVisible)
        {
            dialog.Owner = _window;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _settings.TrayEmoji = dialog.Emoji;
        _settingsStore.Save(_settings);
        ApplyTrayEmojiIcon();
    }

    private void ApplyTrayEmojiIcon()
    {
        if (_trayIcon is null)
        {
            return;
        }

        var next = TrayEmojiIconFactory.Create(_settings.TrayEmoji);
        _trayIcon.Icon = next;
        var previous = _trayEmojiIcon;
        _trayEmojiIcon = next;
        previous?.Dispose();
    }

    private void SetResetReminderEnabled(bool enabled)
    {
        _settings.ResetCreditReminderEnabled = enabled;
        _settings.LastResetReminderKey = null;
        _settingsStore.Save(_settings);
        _window?.SetResetReminderEnabled(enabled);
        UpdateTrayChecks();
        CheckResetReminder();
    }

    private void SetFollowCodexLifecycle(bool enabled)
    {
        if (!StartupRegistration.TrySetEnabled(enabled, out var error) && enabled)
        {
            _window?.SetStatus(T("无法启用跟随 Codex：", "Could not enable Codex follow: ") + Shorten(error ?? string.Empty, 42), isError: true);
            return;
        }

        _settings.FollowCodexLifecycle = enabled;
        _settingsStore.Save(_settings);
        _window?.SetFollowCodexLifecycle(enabled);
        UpdateTrayChecks();

        if (!enabled)
        {
            return;
        }

        if (!CodexLifecycle.TryLaunchWatcher(out _))
        {
            _window?.SetStatus(T("已开启跟随 Codex，下次登录后生效", "Codex follow is enabled and will apply at next sign-in"), isError: false);
        }
        BeginCodexLifecycleMonitoring();
    }

    private void BeginCodexLifecycleMonitoring()
    {
        if (_codexLifecycleTask is { IsCompleted: false })
        {
            return;
        }

        _codexLifecycleTask = RunCodexLifecycleAsync(_lifetime.Token);
    }

    private async Task RunCodexLifecycleAsync(CancellationToken cancellationToken)
    {
        var consecutiveMisses = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!_settings.FollowCodexLifecycle)
                {
                    return;
                }

                if (CodexLifecycle.IsDesktopRunning())
                {
                    consecutiveMisses = 0;
                    continue;
                }

                // The desktop app can briefly recreate its main window during an update.
                // Three misses avoid closing the widget during that handover.
                if (++consecutiveMisses < 3)
                {
                    continue;
                }

                await Dispatcher.InvokeAsync(() => _ = ShutdownAsync());
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunCodexWatcherAsync(CancellationToken cancellationToken)
    {
        var wasRunning = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!_settingsStore.Load().FollowCodexLifecycle)
                {
                    await Dispatcher.InvokeAsync(Shutdown);
                    return;
                }

                var isRunning = CodexLifecycle.IsDesktopRunning();
                if (isRunning && !wasRunning)
                {
                    CodexLifecycle.TryLaunchManagedWidget(out _);
                }

                wasRunning = isRunning;
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task RefreshResetCreditsAsync(bool force, CancellationToken token)
    {
        var now = DateTimeOffset.Now;
        if (!force && _lastResetCreditsAttemptAt is DateTimeOffset last &&
            now - last < TimeSpan.FromMinutes(10))
        {
            return;
        }

        _lastResetCreditsAttemptAt = now;
        try
        {
            var credits = await _resetCreditsClient.ReadAsync(token);
            if (!IsCurrent(token)) return;
            _resetCredits = credits;
            var nearest = credits
                .Where(credit => credit.ExpiresAt > now)
                .OrderBy(credit => credit.ExpiresAt)
                .FirstOrDefault();
            _settings.ResetCreditExpiresAt = nearest?.ExpiresAt;
            _settings.ResetCreditStamp = _account;
            _settingsStore.Save(_settings);
            _window?.SetResetCredits(credits, _settings.ResetCreditReminderEnabled);
            CheckResetReminder();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            // Quota remains useful when the private reset-credit endpoint is temporarily
            // unavailable. Keep the last successful expiry cached and try again later.
        }
    }

    private void CheckResetReminder()
    {
        if (_isExiting || !IsCurrent(_accountLifetime.Token)) return;
        var count = _resetCredits.Count > 0
            ? _resetCredits.Count(credit => credit.ExpiresAt > DateTimeOffset.Now)
            : _snapshot?.ResetCreditCount;
        var level = ResetReminderPolicy.Evaluate(
            DateTimeOffset.Now,
            _settings.ResetCreditExpiresAt,
            count,
            _settings.ResetCreditReminderEnabled);
        if (level is ResetReminderLevel.None or ResetReminderLevel.Expired ||
            _settings.ResetCreditExpiresAt is not DateTimeOffset expiresAt ||
            count is not int availableCount)
        {
            return;
        }

        var key = $"{expiresAt.UtcTicks}:{level}";
        if (_settings.LastResetReminderKey == key)
        {
            return;
        }

        var remainingText = level switch
        {
            ResetReminderLevel.Within1Hour => T("不足 1 小时", "within 1 hour"),
            ResetReminderLevel.Within6Hours => T("不足 6 小时", "within 6 hours"),
            _ => T("不足 24 小时", "within 24 hours")
        };
        _trayIcon?.ShowBalloonTip(
            8_000,
            T("Codex 重置卡即将到期", "Codex reset card expires soon"),
            T(
                $"最近一张将在 {expiresAt.ToLocalTime():MM-dd HH:mm} 到期（{remainingText}），当前共 {availableCount} 张可用。",
                $"The next card expires {expiresAt.ToLocalTime():MM-dd HH:mm} ({remainingText}). {availableCount} card(s) available."),
            Forms.ToolTipIcon.Warning);
        _settings.LastResetReminderKey = key;
        _settingsStore.Save(_settings);
    }

    private void CreateTrayIcon()
    {
        _trayEmojiIcon = TrayEmojiIconFactory.Create(_settings.TrayEmoji);
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _trayEmojiIcon,
            Text = T("Codex 额度浮窗", "Codex Quota Widget"),
            Visible = true,
            ContextMenuStrip = CreateTrayMenu()
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowWindow);
        UpdateTrayChecks();
    }

    private Forms.ContextMenuStrip CreateTrayMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        var showItem = new Forms.ToolStripMenuItem(T("显示浮窗", "Show widget"));
        showItem.Click += (_, _) => Dispatcher.Invoke(ShowWindow);
        var minimalItem = new Forms.ToolStripMenuItem(T("极简模式", "Minimal mode")) { Name = "Minimal" };
        minimalItem.Click += (_, _) => Dispatcher.Invoke(() => SelectMinimalMode(!_settings.IsMinimal));
        var followCodexItem = new Forms.ToolStripMenuItem(T("跟随 Codex 启动和关闭", "Follow Codex start and exit")) { Name = "FollowCodex" };
        followCodexItem.Click += (_, _) => Dispatcher.Invoke(
            () => SetFollowCodexLifecycle(!_settings.FollowCodexLifecycle));
        var fiveHoursItem = new Forms.ToolStripMenuItem(T("显示 5H 剩余", "Show 5H remaining")) { Name = "FiveHours" };
        fiveHoursItem.Click += (_, _) => Dispatcher.Invoke(() => SelectPeriod(QuotaPeriod.FiveHours));
        var weekItem = new Forms.ToolStripMenuItem(T("显示周额度剩余", "Show weekly remaining")) { Name = "Week" };
        weekItem.Click += (_, _) => Dispatcher.Invoke(() => SelectPeriod(QuotaPeriod.Week));
        var refreshItem = new Forms.ToolStripMenuItem(T("立即刷新", "Refresh now"));
        refreshItem.Click += (_, _) => Dispatcher.Invoke(() => { _ = RefreshAsync(forceResetCredits: true); });
        var themeMenu = new Forms.ToolStripMenuItem(T("主题", "Theme")) { Name = "Themes" };
        foreach (var theme in Enum.GetValues<WidgetTheme>())
        {
            var captured = theme;
            var item = new Forms.ToolStripMenuItem(UiText.Theme(theme, _settings.Language)) { Name = $"Theme_{theme}" };
            item.Click += (_, _) => Dispatcher.Invoke(() => SelectTheme(captured));
            themeMenu.DropDownItems.Add(item);
        }
        var languageMenu = new Forms.ToolStripMenuItem(T("语言", "Language")) { Name = "Language" };
        foreach (var language in Enum.GetValues<UiLanguage>())
        {
            var captured = language;
            var item = new Forms.ToolStripMenuItem(language == UiLanguage.Chinese ? "中文" : "English")
            {
                Name = $"Language_{language}"
            };
            item.Click += (_, _) => Dispatcher.Invoke(() => SelectLanguage(captured));
            languageMenu.DropDownItems.Add(item);
        }
        var reminderItem = new Forms.ToolStripMenuItem(T("重置卡到期通知", "Reset-card expiry notifications")) { Name = "ResetReminder" };
        reminderItem.Click += (_, _) => Dispatcher.Invoke(
            () => SetResetReminderEnabled(!_settings.ResetCreditReminderEnabled));
        var emojiItem = new Forms.ToolStripMenuItem(T("自定义托盘 Emoji…", "Customize tray Emoji…"));
        emojiItem.Click += (_, _) => Dispatcher.Invoke(ConfigureTrayEmoji);
        var exitItem = new Forms.ToolStripMenuItem(T("退出", "Exit"));
        exitItem.Click += (_, _) => Dispatcher.Invoke(() => _ = ShutdownAsync());
        menu.Items.AddRange([
            showItem,
            minimalItem,
            followCodexItem,
            fiveHoursItem,
            weekItem,
            themeMenu,
            languageMenu,
            emojiItem,
            reminderItem,
            refreshItem,
            new Forms.ToolStripSeparator(),
            exitItem
        ]);
        return menu;
    }

    private void RebuildTrayMenu()
    {
        if (_trayIcon is null)
        {
            return;
        }

        var oldMenu = _trayIcon.ContextMenuStrip;
        _trayIcon.ContextMenuStrip = CreateTrayMenu();
        _trayIcon.Text = T("Codex 额度浮窗", "Codex Quota Widget");
        oldMenu?.Dispose();
        UpdateTrayChecks();
    }

    private void UpdateTrayChecks()
    {
        if (_trayIcon?.ContextMenuStrip is not { } menu)
        {
            return;
        }

        if (menu.Items["FiveHours"] is Forms.ToolStripMenuItem fiveHours)
        {
            fiveHours.Checked = _settings.SelectedPeriod == QuotaPeriod.FiveHours;
        }
        if (menu.Items["Week"] is Forms.ToolStripMenuItem week)
        {
            week.Checked = _settings.SelectedPeriod == QuotaPeriod.Week;
        }
        if (menu.Items["Minimal"] is Forms.ToolStripMenuItem minimal)
        {
            minimal.Checked = _settings.IsMinimal;
        }
        if (menu.Items["FollowCodex"] is Forms.ToolStripMenuItem followCodex)
        {
            followCodex.Checked = _settings.FollowCodexLifecycle;
        }
        if (menu.Items["ResetReminder"] is Forms.ToolStripMenuItem reminder)
        {
            reminder.Checked = _settings.ResetCreditReminderEnabled;
        }
        if (menu.Items["Themes"] is Forms.ToolStripMenuItem themes)
        {
            foreach (Forms.ToolStripItem raw in themes.DropDownItems)
            {
                if (raw is Forms.ToolStripMenuItem item)
                {
                    item.Checked = item.Name == $"Theme_{_settings.Theme}";
                }
            }
        }
        if (menu.Items["Language"] is Forms.ToolStripMenuItem languages)
        {
            foreach (Forms.ToolStripItem raw in languages.DropDownItems)
            {
                if (raw is Forms.ToolStripMenuItem item)
                {
                    item.Checked = item.Name == $"Language_{_settings.Language}";
                }
            }
        }
    }

    private string T(string chinese, string english) => UiText.For(_settings.Language, chinese, english);

    private void ShowWindow()
    {
        if (_window is null)
        {
            return;
        }

        _window.Show();
        _window.Activate();
    }

    private void SavePosition(double left, double top)
    {
        _settings.Left = left;
        _settings.Top = top;
        _settingsStore.Save(_settings);
    }

    private static void RestorePosition(Window window, WidgetSettings settings)
    {
        if (settings.Left is double left && settings.Top is double top &&
            left >= SystemParameters.VirtualScreenLeft - 100 &&
            left <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 40 &&
            top >= SystemParameters.VirtualScreenTop - 40 &&
            top <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = left;
            window.Top = top;
        }
    }

    private async Task DisposeServiceAsync()
    {
        if (_service is null)
        {
            return;
        }

        var service = _service;
        _service = null;
        service.SnapshotReceived -= _onSnapshot;
        _onSnapshot = null;
        await service.DisposeAsync();
    }

    private async Task ShutdownAsync()
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        _lifetime.Cancel();
        _accountLifetime.Cancel();
        _trayIcon?.Dispose();
        _trayEmojiIcon?.Dispose();
        await _refreshGate.WaitAsync();
        try
        {
            _resetCreditsClient.Dispose();
            await DisposeServiceAsync();
        }
        finally
        {
            _refreshGate.Release();
        }
        await Dispatcher.InvokeAsync(() =>
        {
            if (_window is not null)
            {
                _window.AllowClose = true;
            }

            Shutdown();
        });
    }

    private static string Shorten(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..(maxLength - 1)] + "…";
}

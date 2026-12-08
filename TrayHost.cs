using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Configuration;

namespace ClaudeStatusBridge;

/// <summary>
/// Owns the system-tray icon, its menu, and the BridgeRunner background
/// task. Bridge starts automatically when the tray app launches; the menu
/// is deliberately small — status, Release/Connect display (serial only),
/// Settings…, Quit — with everything else living in SettingsWindow. Icon
/// color reflects the "loudest" aggregate state across all currently-
/// subscribed sessions.
/// </summary>
internal static class TrayHost
{
    private static TrayIcon? _trayIcon;
    private static IClassicDesktopStyleApplicationLifetime? _desktop;
    private static BridgeOptions? _options;
    private static BrokerClient? _broker;
    private static IDeviceLink? _link;
    private static BridgeRunner? _runner;
    private static CancellationTokenSource? _runnerCts;
    private static Task? _runnerTask;
    private static LogsWindow? _logsWindow;
    private static SettingsWindow? _settingsWindow;
    private static NativeMenuItem? _settingsItem;

    private static NativeMenuItem? _statusItem;
    private static NativeMenuItem? _releaseItem;

    public static void AttachTo(Application app, IClassicDesktopStyleApplicationLifetime desktop, string[] args)
    {
        _desktop = desktop;

        // Friendly CLI mappings layered on top of the standard
        // --Bridge:Key=Value form. New mappings here = new short flags
        // exposed to users without touching the rest of the pipeline.
        var cliMappings = new Dictionary<string, string>
        {
            { "--ping-interval-ms", "Bridge:PingIntervalMs" },
        };

        ConfigPaths.MigrateLegacyFile();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            // Legacy locations (next to the binary / cwd) load first so the
            // user config dir wins; both are optional and normally absent
            // after MigrateLegacyFile has run once.
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile(ConfigPaths.LegacyAppSettings, optional: true, reloadOnChange: false)
            .AddJsonFile(ConfigPaths.AppSettings, optional: true, reloadOnChange: false)
            .AddEnvironmentVariables(prefix: "CSB_")
            // Last source wins — CLI overrides env which overrides JSON.
            // Standard precedence ordering for diagnostic toggles.
            .AddCommandLine(args, cliMappings)
            .Build();
        _options = new BridgeOptions();
        config.GetSection("Bridge").Bind(_options);

        // Dev harness: `--screenshot out.png` renders the settings window
        // to a PNG and exits, so dialog tweaks can be reviewed without a
        // display-capture permission. No tray icon, no bridge runner.
        var shotIdx = Array.IndexOf(args, "--screenshot");
        if (shotIdx >= 0 && shotIdx + 1 < args.Length)
        {
            ScreenshotSettingsAndExit(args[shotIdx + 1]);
            return;
        }

        _broker = new BrokerClient(_options);
        _link = CreateLink(_options);

        BuildMenu();
        _trayIcon = new TrayIcon
        {
            Icon = IconRenderer.RenderColored(IconRenderer.GrayDim),
            ToolTipText = $"ClaudePanel Bridge v{Installer.VersionString()}",
            IsVisible = true,
            Menu = BuildMenuRoot(),
        };
        TrayIcon.SetIcons(app, new TrayIcons { _trayIcon });

        // First-run / stale-default guard: if the configured ComPort
        // doesn't match the OS's port-name pattern (e.g. empty on first
        // run, or "COM4" on a Mac upgrading from a pre-0.3.3 default),
        // pop the picker before starting the bridge subscription.
        // Otherwise we'd silently fail to open the port and leave the
        // user staring at a gray tray icon with no feedback.
        var configured = _options.ComPort ?? "";
        if (_options.UsesSsh || _options.UsesMqtt || Platform.Current.PortNameLooksValid(configured))
        {
            StartBridge();   // ssh/mqtt transports need no serial port
        }
        else
        {
            ShowPortPickerOrExit();
        }
    }

    // ============================================================
    // Menu construction
    // ============================================================

    private static NativeMenu BuildMenuRoot()
    {
        var menu = new NativeMenu();
        if (_statusItem is not null) menu.Add(_statusItem);
        // "Release display" only makes sense for a USB-serial display,
        // where letting go of the port is what frees it for a flasher or
        // monitor. The remote links hold no local resource worth releasing.
        if (_releaseItem is not null && _options is not null
            && !_options.UsesSsh && !_options.UsesMqtt)
        {
            menu.Add(_releaseItem);
        }
        menu.Add(new NativeMenuItemSeparator());
        if (_settingsItem is not null) menu.Add(_settingsItem);
        menu.Add(new NativeMenuItemSeparator());
        var quit = new NativeMenuItem("Quit");
        quit.Click += (_, _) => Quit();
        menu.Add(quit);
        return menu;
    }

    private static void BuildMenu()
    {
        _statusItem = new NativeMenuItem("Status: starting...") { IsEnabled = false };
        _releaseItem = new NativeMenuItem("Release display");
        _releaseItem.Click += (_, _) => TogglePauseResume();
        _settingsItem = new NativeMenuItem("Settings…");
        _settingsItem.Click += (_, _) => ShowSettings();
    }

    /// <summary>Swap the tray menu in place — after a transport change the
    /// "Release display" item may need to appear or disappear.</summary>
    private static void RebuildTrayMenu()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_trayIcon is not null) _trayIcon.Menu = BuildMenuRoot();
        });
    }

    // ============================================================
    // Bridge lifecycle (subscription start / pause / resume)
    // ============================================================

    /// <summary>The device link the settings ask for: USB serial (default), the v1.4 SSH tunnel, or the v1.5 MQTT broker link.</summary>
    private static IDeviceLink CreateLink(BridgeOptions o) =>
        o.UsesSsh  ? new SshTunnelLink(o) :
        o.UsesMqtt ? new MqttLink(o) :
                     new SerialOutput(o);

    private static void StartBridge()
    {
        if (_runner is not null) return;
        if (_options is null || _broker is null) return;

        // Lazy-init SerialOutput so a paused-then-resumed bridge can
        // reopen the port that StopBridgeAsync released. On the very
        // first start this is a no-op (AttachTo already created one);
        // on every Resume after a Pause it does the actual reopen.
        if (_link is null) _link = CreateLink(_options);

        _runnerCts = new CancellationTokenSource();
        _runner = new BridgeRunner(_options, _broker, _link);
        _runner.AggregateStateChanged += OnAggregateStateChanged;
        _runnerTask = Task.Run(() => _runner.RunAsync(_runnerCts.Token));

        UpdateStatusLabel("Status: running");
        UpdateReleaseLabel(released: false);
    }

    private static Task StopBridgeAsync()
    {
        if (_runner is null) return Task.CompletedTask;
        var cts = _runnerCts;
        var task = _runnerTask;
        var runner = _runner;
        _runner = null;
        _runnerCts = null;
        _runnerTask = null;

        return Task.Run(async () =>
        {
            try { cts?.Cancel(); } catch { }
            try { if (task is not null) await task; } catch { }
            try { runner.AggregateStateChanged -= OnAggregateStateChanged; } catch { }
            try { cts?.Dispose(); } catch { }

            // Release the serial port so other apps (firmware flasher,
            // serial monitor, etc.) can use it while the bridge is
            // paused. Done AFTER the runner task has exited so we
            // don't race the runner's own serial I/O during teardown.
            // StartBridge() lazy-creates a fresh SerialOutput on resume.
            try { _link?.Dispose(); } catch { }
            _link = null;

            Dispatcher.UIThread.Post(() =>
            {
                UpdateStatusLabel("Status: display released");
                UpdateReleaseLabel(released: true);
                if (_trayIcon is not null)
                    _trayIcon.Icon = IconRenderer.RenderColored(IconRenderer.GrayDim);
            });
        });
    }

    private static void TogglePauseResume()
    {
        if (_runner is null) StartBridge();
        else                 StopBridgeAsync();
    }

    private static void OnAggregateStateChanged(string aggregate)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_trayIcon is null) return;
            var color = IconRenderer.ColorFor(aggregate);
            _trayIcon.Icon = IconRenderer.RenderColored(color);
            UpdateStatusLabel($"Status: running — {aggregate}");
        });
    }

    private static void UpdateStatusLabel(string text)
    {
        if (_statusItem is not null) _statusItem.Header = text;
    }

    private static void UpdateReleaseLabel(bool released)
    {
        if (_releaseItem is null) return;
        _releaseItem.Header = released ? "Connect display" : "Release display";
    }

    // ============================================================
    // Logs window
    // ============================================================

    public static void OpenLogsWindow()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_logsWindow is null || !_logsWindow.IsVisible)
            {
                _logsWindow = new LogsWindow();
                _logsWindow.Closed += (_, _) => _logsWindow = null;
                ShowInFront(_logsWindow);
            }
            else
            {
                _logsWindow.Activate();
            }
        });
    }

    /// <summary>
    /// Show a window in front of whatever app is focused. A tray-only
    /// (accessory / LSUIElement) process isn't the active application
    /// on macOS, so a plain Show() opens the window *behind* the
    /// focused app's windows. The Topmost pulse forces it to the front;
    /// clearing it on open keeps normal stacking afterwards.
    /// </summary>
    private static void ShowInFront(Window window)
    {
        window.Topmost = true;
        window.Opened += (_, _) => Dispatcher.UIThread.Post(() => window.Topmost = false);
        window.Show();
        window.Activate();
    }

    // ============================================================
    // Device port scan + port swap (driven by the settings window's
    // Serial section — there is no background scanner any more, so
    // nothing probes ports the user isn't looking at)
    // ============================================================

    private static List<Discovery.ProbeResult> ScanPorts()
    {
        var ports = Discovery.EnumeratePorts();
        var activePort = _options?.ComPort;
        var baud = _options?.BaudRate ?? 115200;
        var results = new List<Discovery.ProbeResult>();
        foreach (var p in ports)
        {
            // Skip the active port — bridge is holding it open and a probe
            // would race for the handle. Surface it as the current selection
            // so the user sees it in the submenu.
            if (string.Equals(p, activePort, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new Discovery.ProbeResult(p, true, "active"));
                continue;
            }
            results.Add(Discovery.Probe(p, baud));
        }
        return results;
    }

    private static async Task ChangeComPortAsync(string newPort)
    {
        if (_options is null) return;
        if (string.Equals(newPort, _options.ComPort, StringComparison.OrdinalIgnoreCase))
            return;

        // Tear the runner down and wait for it to actually stop, so the
        // serial handle is released before we reopen against the new port.
        var cts = _runnerCts;
        var task = _runnerTask;
        var runner = _runner;
        _runner = null;
        _runnerCts = null;
        _runnerTask = null;
        try { cts?.Cancel(); } catch { }
        try { if (task is not null) await task; } catch { }
        try { if (runner is not null) runner.AggregateStateChanged -= OnAggregateStateChanged; } catch { }
        try { cts?.Dispose(); } catch { }

        // Persist + update in-memory options.
        if (!Installer.TryWriteComPortConfig(newPort, out _, out var err))
        {
            Dispatcher.UIThread.Post(() => UpdateStatusLabel($"Status: failed to save port ({err})"));
            return;
        }
        _options.ComPort = newPort;

        // Recreate SerialOutput against the updated options. SerialOutput
        // re-reads ComPort lazily on each open, so a fresh instance picks
        // up the new value on its next reconnect attempt.
        try { _link?.Dispose(); } catch { }
        _link = CreateLink(_options);

        Dispatcher.UIThread.Post(StartBridge);
    }

    /// <summary>Stop, then start again on the UI thread — picks up a changed transport/options.</summary>
    private static async Task RestartBridgeAsync()
    {
        await StopBridgeAsync();
        // The transport may have changed, and with it whether "Release
        // display" belongs in the tray menu.
        RebuildTrayMenu();
        Dispatcher.UIThread.Post(StartBridge);
    }

    private static void ShowSettings()
    {
        if (_options is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_settingsWindow is null || !_settingsWindow.IsVisible)
            {
                _settingsWindow = new SettingsWindow(
                    _options, () => _runner, RestartBridgeAsync, ChangeComPortAsync, ScanPorts);
                _settingsWindow.Closed += (_, _) => _settingsWindow = null;
                ShowInFront(_settingsWindow);
            }
            else
            {
                _settingsWindow.Activate();
            }
        });
    }

    // ============================================================
    // --screenshot harness (dev only)
    // ============================================================

    private static void ScreenshotSettingsAndExit(string path)
    {
        if (_options is null || _desktop is null) return;
        Dispatcher.UIThread.Post(async () =>
        {
            var win = new SettingsWindow(
                _options, () => null, () => Task.CompletedTask,
                _ => Task.CompletedTask, () => new List<Discovery.ProbeResult>());
            win.Show();
            await Task.Delay(500);   // let layout and font loading settle
            try
            {
                // One capture per section: out.png -> out-general.png, …
                var stem = Path.Combine(
                    Path.GetDirectoryName(path) ?? ".",
                    Path.GetFileNameWithoutExtension(path));
                foreach (var section in new[] { "General", "Serial", "SSH", "MQTT" })
                {
                    win.SelectSection(section);
                    await Task.Delay(150);
                    Capture(win, $"{stem}-{section.ToLowerInvariant()}.png");
                }

                var wiz = new RemoteSetupWizard(
                    _options, () => null, () => Task.CompletedTask,
                    () => new List<Discovery.ProbeResult>());
                wiz.Show();
                await Task.Delay(400);
                foreach (var step in new[] { 0, 1, 4 })
                {
                    wiz.DevShowStep(step);
                    await Task.Delay(150);
                    Capture(wiz, $"{stem}-wizard{step}.png");
                }
                wiz.Close();

                static void Capture(Window w, string file)
                {
                    var scale = 2.0;     // retina-quality capture
                    var size = new PixelSize(
                        (int)(w.Bounds.Width * scale), (int)(w.Bounds.Height * scale));
                    var rtb = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
                    rtb.Render(w);
                    rtb.Save(file);
                    Log.Info($"[bridge] screenshot saved: {file}");
                }
            }
            catch (Exception ex)
            {
                Log.Info($"[bridge] screenshot failed: {ex.Message}");
            }
            _desktop.Shutdown();
        });
    }

    // ============================================================
    // First-run port picker
    // ============================================================

    private static ConnectDeviceWindow? _pickerWindow;

    private static void ShowPortPickerOrExit()
    {
        if (_options is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            UpdateStatusLabel("Status: pick a device");
            _pickerWindow = new ConnectDeviceWindow(_options.BaudRate);
            _pickerWindow.PortChosen += OnPickerPortChosen;
            _pickerWindow.Closed += OnPickerClosed;
            _pickerWindow.Show();
        });
    }

    private static void OnPickerPortChosen(string port)
    {
        if (_options is null) return;
        if (!Installer.TryWriteComPortConfig(port, out _, out var err))
        {
            UpdateStatusLabel($"Status: failed to save port ({err})");
            return;
        }
        _options.ComPort = port;
        try { _link?.Dispose(); } catch { }
        _link = CreateLink(_options);
        StartBridge();
    }

    private static void OnPickerClosed(object? sender, EventArgs e)
    {
        var chosen = _pickerWindow?.PortWasChosen ?? false;
        _pickerWindow = null;
        if (!chosen)
        {
            // User dismissed without picking — there's no port to talk to,
            // so quit cleanly rather than leave a useless tray icon.
            Quit();
        }
    }

    // ============================================================
    // Quit
    // ============================================================

    private static int _quitInFlight;

    private static void Quit()
    {
        // Re-entry guard — Ctrl+C twice or "Quit" then Ctrl+C should
        // not double-fire the teardown.
        if (Interlocked.Exchange(ref _quitInFlight, 1) != 0) return;

        // Timing instrumentation: each phase logs its elapsed wall-clock
        // duration so we can see which step actually eats the time when
        // exit feels slow. Cheap to leave in — runs once per process
        // life, only on shutdown.
        var total = System.Diagnostics.Stopwatch.StartNew();
        Log.Info("[bridge] quit: begin");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { _runnerCts?.Cancel(); } catch { }
        Log.Info($"[bridge] quit: runner cts cancel done ({sw.ElapsedMilliseconds}ms)");

        sw.Restart();
        try { _link?.Dispose(); } catch { }
        Log.Info($"[bridge] quit: serial dispose done ({sw.ElapsedMilliseconds}ms)");

        // Avalonia shutdown happens on the UI thread; we Post the request
        // and don't block here. The total elapsed below is the time TO
        // request shutdown, not the time the runtime takes to actually
        // exit. If the process keeps living after this line, it's
        // Avalonia's event loop draining or the .NET runtime waiting on
        // non-background work.
        sw.Restart();
        Dispatcher.UIThread.Post(() =>
        {
            var ssw = System.Diagnostics.Stopwatch.StartNew();
            try { _desktop?.Shutdown(); } catch { }
            Log.Info($"[bridge] quit: desktop.Shutdown() returned ({ssw.ElapsedMilliseconds}ms)");
        });
        Log.Info($"[bridge] quit: posted desktop.Shutdown ({sw.ElapsedMilliseconds}ms); total Quit() body {total.ElapsedMilliseconds}ms");
    }

    /// <summary>
    /// Wire Ctrl+C / SIGINT through the same orchestrated Quit() path
    /// the tray menu uses, so a terminal-launched bridge tears down
    /// deterministically and the timing log is captured for both
    /// shutdown vectors.
    /// </summary>
    public static void InstallSignalHandlers()
    {
        Console.CancelKeyPress += (_, e) =>
        {
            // Cancel the runtime's default abort-the-process behavior
            // so our Quit() can run to completion. The runtime exits
            // once Avalonia's event loop returns.
            e.Cancel = true;
            Log.Info("[bridge] Console.CancelKeyPress received");
            Quit();
        };
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using System.Text.Json.Nodes;

namespace ClaudeStatusBridge;

/// <summary>
/// The tray's "Settings…" window (MANAGEMENT.md): a GitHub-settings-style
/// layout — section list on the left (General, Serial, SSH, MQTT), the
/// selected section's controls on the right, a one-line status footer along
/// the bottom. Reads the live BridgeRunner through a delegate so it survives
/// release/connect, and refreshes on a timer. Code-behind UI like the other
/// windows.
/// </summary>
internal sealed class SettingsWindow : Window
{
    private readonly BridgeOptions _options;
    private readonly Func<BridgeRunner?> _runner;
    private readonly Func<Task> _restartBridge;
    private readonly Func<string, Task> _changePort;
    private readonly Func<List<Discovery.ProbeResult>> _scanPorts;
    private readonly DispatcherTimer _timer;
    private bool _loading = true;

    // Chrome
    private readonly ContentControl _content = new();
    private readonly ListBox _nav;
    private readonly TextBlock _footer;

    /// <summary>Used by the --screenshot dev harness to walk the sections.</summary>
    public void SelectSection(string name)
    {
        var items = (string[])_nav.ItemsSource!;
        _nav.SelectedIndex = Math.Max(0, Array.IndexOf(items, name));
    }
    private readonly Control _generalPanel, _serialPanel, _sshPanel, _mqttPanel;

    // General
    private readonly ComboBox _transport;
    private readonly NumericUpDown _panelCount;
    private readonly NumericUpDown _firstId;
    private readonly StackPanel _splitRow;
    private readonly CheckBox _autoAssign;
    private readonly CheckBox _autoRun;
    private readonly WrapPanel _slotGrid;
    private readonly ListBox _sessions;
    private readonly TextBlock _displayStatus;
    private string? _selectedSession;

    // Serial
    private readonly TextBlock _activePortLabel;
    private readonly ListBox _portList;
    private readonly TextBlock _serialStatus;
    private bool _scannedOnce;

    // SSH
    private readonly TextBox _ssid, _psk, _host, _port, _user, _listenPort;
    private readonly CheckBox _enabled;
    private readonly TextBox _keyOut, _statusOut;
    private readonly TextBlock _hostkeyLabel;
    private readonly TextBox _bHost, _bPort, _bUser, _bListen, _bLocal, _bIdentity, _bExtra;
    private string? _lastSeenFingerprint;
    private BridgeRunner? _subscribedRunner;

    // MQTT
    private readonly TextBox _provisionFile;
    private readonly TextBox _mqttOut;
    private readonly TextBox _mHost, _mPort, _mUser, _mPass, _mCa, _mDevice;

    public SettingsWindow(
        BridgeOptions options, Func<BridgeRunner?> runner, Func<Task> restartBridge,
        Func<string, Task> changePort, Func<List<Discovery.ProbeResult>> scanPorts)
    {
        _options = options;
        _runner = runner;
        _restartBridge = restartBridge;
        _changePort = changePort;
        _scanPorts = scanPorts;

        Title = "Settings — LLM Status Bridge";
        Width = 880;
        Height = 640;
        CanResize = true;

        // ================================================= General section
        _transport = new ComboBox { ItemsSource = new[] { "serial", "ssh", "mqtt" }, Width = 120 };
        _transport.SelectionChanged += async (_, _) => await OnTransportChanged();

        // Wide enough that the value stays visible beside Fluent's
        // spinner buttons (90 px left ~0 px for the number itself).
        _panelCount = new NumericUpDown { Minimum = 1, Maximum = 4, Increment = 1, Width = 140, FormatString = "0" };
        _firstId    = new NumericUpDown { Minimum = 1, Maximum = 99, Increment = 1, Width = 140, FormatString = "0" };
        _splitRow   = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var applyLayout = SmallButton("Apply layout");
        applyLayout.Click += (_, _) => ApplyLayout();
        var identify = SmallButton("Identify panels");
        identify.Click += (_, _) => Send(new JsonObject { ["type"] = "identify", ["duration_ms"] = 5000 });
        var resendConfig = SmallButton("Resend panel config");
        resendConfig.Click += (_, _) => ResendPanelConfig();
        _panelCount.ValueChanged += (_, _) => RebuildSplitRow();

        _autoAssign = new CheckBox { Content = "Auto-assign new sessions to the first free slot" };
        _autoAssign.IsCheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _options.AutoAssignNewSessions = _autoAssign.IsChecked == true;
            Persist(b => b["AutoAssignNewSessions"] = _options.AutoAssignNewSessions);
        };

        _slotGrid = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4) };
        _sessions = new ListBox { Height = 170 };
        _sessions.SelectionChanged += (_, _) =>
            _selectedSession = (_sessions.SelectedItem as SessionRow)?.Info.SessionId;
        var unroute = SmallButton("Unroute selected");
        unroute.Click += (_, _) => { if (_selectedSession is not null) _runner()?.Unbind(_selectedSession); Refresh(); };
        var refresh = SmallButton("Refresh");
        refresh.Click += (_, _) => Refresh();
        _displayStatus = Hint("");

        _autoRun = new CheckBox { Content = "Run on login" };
        _autoRun.IsCheckedChanged += (_, _) => OnAutoRunToggled();
        var showLogs = SmallButton("Show logs");
        showLogs.Click += (_, _) => TrayHost.OpenLogsWindow();

        var setupWizard = SmallButton("Set up remote display…");
        setupWizard.Click += (_, _) => OpenRemoteSetupWizard();

        var general = Section();
        general.Children.Add(SectionHeader("Transport"));
        general.Children.Add(Row(Label("Display connection"), _transport, setupWizard));
        general.Children.Add(Hint("serial = USB. ssh and mqtt reach a remote display; configure them in their own sections, then switch here — "
                                + "or let the wizard set up an MQTT broker end to end."));
        general.Children.Add(SectionHeader("Display"));
        general.Children.Add(Row(
            Label("Panels"), _panelCount,
            Label("First ID"), _firstId,
            Label("Split"), _splitRow));
        general.Children.Add(Row(applyLayout, identify, resendConfig));
        general.Children.Add(_autoAssign);
        general.Children.Add(Label("Slots — click a session below, then a slot. Click an occupied slot to unroute it."));
        general.Children.Add(_slotGrid);
        general.Children.Add(Label("Sessions on this machine"));
        general.Children.Add(_sessions);
        general.Children.Add(Row(unroute, refresh));
        general.Children.Add(_displayStatus);
        general.Children.Add(SectionHeader("Application"));
        general.Children.Add(_autoRun);
        general.Children.Add(Row(showLogs));
        _generalPanel = general;

        // ================================================= Serial section
        _activePortLabel = Label("");
        _portList = new ListBox { Height = 180 };
        var rescan = SmallButton("Rescan");
        rescan.Click += (_, _) => RescanPorts();
        var connectPort = SmallButton("Connect selected");
        connectPort.Click += (_, _) => ConnectSelectedPort();
        _serialStatus = Hint("");

        var serial = Section();
        serial.Children.Add(SectionHeader("Device port"));
        serial.Children.Add(_activePortLabel);
        serial.Children.Add(_portList);
        serial.Children.Add(Row(rescan, connectPort));
        serial.Children.Add(_serialStatus);
        serial.Children.Add(Hint($"Ports are probed at {options.BaudRate} baud. The active port is skipped (the bridge holds it open). "
                               + "Release the display from the tray menu before flashing firmware from another tool."));
        _serialPanel = serial;

        // ================================================= SSH section
        _ssid = Field(); _psk = Field(); _psk.PasswordChar = '•';
        _host = Field(); _port = Field("22"); _user = Field("claudepanel"); _listenPort = Field("7777");
        _enabled = new CheckBox { Content = "Enabled", IsChecked = true };
        var provision = SmallButton("Send to device (provision)");
        provision.Click += (_, _) => Provision();
        var keygen = SmallButton("Generate / show device key");
        keygen.Click += (_, _) => Send(new JsonObject { ["type"] = "keygen" });
        _keyOut = Output(70, "The device's public key appears here after \"Generate / show device key\".");
        // "__" because ContentPresenter treats a single "_" as an
        // access-key marker and swallows it.
        var copyKey = SmallButton("Copy authorized__keys line");
        copyKey.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && _keyOut.Tag is string line)
                await clipboard.SetTextAsync(line);
        };
        _hostkeyLabel = new TextBlock { Text = "Host key: (none seen yet — provision, then wait for the device to connect)", FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var pin = SmallButton("Pin this host key");
        pin.Click += (_, _) => { if (_lastSeenFingerprint is not null) Send(new JsonObject { ["type"] = "pin_hostkey", ["fingerprint"] = _lastSeenFingerprint }); };
        var sshStatus = SmallButton("Device status");
        sshStatus.Click += (_, _) => Send(new JsonObject { ["type"] = "tunnel_status" });
        _statusOut = Output(110, "Device replies (provisioned, tunnel_status, …) appear here.");

        _bHost = Field(_options.Ssh.Host); _bPort = Field(_options.Ssh.Port.ToString()); _bUser = Field(_options.Ssh.User);
        _bListen = Field(_options.Ssh.ListenPort.ToString()); _bLocal = Field(_options.Ssh.LocalPort.ToString());
        _bIdentity = Field(_options.Ssh.IdentityFile); _bIdentity.MinWidth = 260; _bExtra = Field(_options.Ssh.ExtraArgs);
        var saveSsh = SmallButton("Save & restart link");
        saveSsh.Click += async (_, _) => await SaveTransportAsync();

        var ssh = Section();
        ssh.Children.Add(SectionHeader("Device identity (USB connection required)"));
        ssh.Children.Add(Row(keygen, copyKey));
        ssh.Children.Add(_keyOut);
        ssh.Children.Add(SectionHeader("Device settings (USB connection required)"));
        ssh.Children.Add(Row(Label("Wi-Fi SSID"), _ssid, Label("Password"), _psk));
        ssh.Children.Add(Row(Label("SSH host"), _host, Label("Port"), _port));
        ssh.Children.Add(Row(Label("User"), _user, Label("Listen port"), _listenPort));
        ssh.Children.Add(Row(_enabled, provision));
        ssh.Children.Add(_hostkeyLabel);
        ssh.Children.Add(Row(pin, sshStatus));
        ssh.Children.Add(_statusOut);
        ssh.Children.Add(SectionHeader("This bridge's SSH link"));
        ssh.Children.Add(Row(Label("Host"), _bHost, Label("Port"), _bPort, Label("User"), _bUser));
        ssh.Children.Add(Row(Label("Device port"), _bListen, Label("Local port"), _bLocal));
        ssh.Children.Add(Row(Label("Identity file"), _bIdentity, Label("Extra ssh args"), _bExtra));
        ssh.Children.Add(Row(saveSsh));
        ssh.Children.Add(Hint(
            "Use a dedicated passphrase-less key for the bridge (ssh runs in batch mode and cannot prompt): "
            + "ssh-keygen -t ed25519 -f ~/.ssh/claudepanel_bridge -N \"\"  — then add its .pub to the server as "
            + "restrict,port-forwarding,permitopen=\"localhost:<device port>\" <key>. \"~\" is expanded here."));
        _sshPanel = ssh;

        // ================================================= MQTT section
        _provisionFile = Field(); _provisionFile.MinWidth = 320;
        var sendProvisionFile = SmallButton("Send provision file");
        sendProvisionFile.Click += (_, _) => SendProvisionFile();
        var mqttStatus = SmallButton("Device MQTT status");
        mqttStatus.Click += (_, _) => Send(new JsonObject { ["type"] = "mqtt_status" });
        _mqttOut = Output(110, "Device replies (provisioned, mqtt_status, …) appear here.");

        _mHost = Field(_options.Mqtt.Host); _mPort = Field(_options.Mqtt.Port.ToString());
        _mUser = Field(_options.Mqtt.Username); _mPass = Field(_options.Mqtt.Password); _mPass.PasswordChar = '•';
        _mCa = Field(_options.Mqtt.CaFile); _mCa.MinWidth = 260; _mDevice = Field(_options.Mqtt.DeviceId);
        var saveMqtt = SmallButton("Save & restart link");
        saveMqtt.Click += async (_, _) => await SaveTransportAsync();

        var mqtt = Section();
        mqtt.Children.Add(SectionHeader("Device provisioning (USB connection required)"));
        mqtt.Children.Add(Hint("Send the device-<id>.ndjson that tools/broker/gen.sh generated — Wi-Fi, broker credentials, and the instance CA in one line."));
        mqtt.Children.Add(Row(Label("File"), _provisionFile, sendProvisionFile));
        mqtt.Children.Add(Row(mqttStatus));
        mqtt.Children.Add(_mqttOut);
        mqtt.Children.Add(SectionHeader("This bridge's MQTT link"));
        mqtt.Children.Add(Row(Label("Broker host"), _mHost, Label("Port"), _mPort));
        mqtt.Children.Add(Row(Label("Username"), _mUser, Label("Password"), _mPass));
        mqtt.Children.Add(Row(Label("CA file"), _mCa, Label("Device id"), _mDevice));
        mqtt.Children.Add(Row(saveMqtt));
        mqtt.Children.Add(Hint(
            "Username doubles as the MQTT client id and the reply-topic suffix — it must match what gen.sh minted "
            + "(the bridge-<id>.appsettings.json fragment has all of these). \"~\" is expanded in the CA file path."));
        _mqttPanel = mqtt;

        // ================================================= chrome
        _nav = new ListBox
        {
            ItemsSource = new[] { "General", "Serial", "SSH", "MQTT" },
            SelectedIndex = 0,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(8, 12),
            ItemTemplate = new FuncDataTemplate<string>((s, _) =>
                new TextBlock { Text = s, FontSize = 13, Margin = new Thickness(4, 0) }),
        };
        _nav.SelectionChanged += (_, _) => ShowSection(_nav.SelectedItem as string);
        var nav = _nav;

        var divider = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80));
        var navBorder = new Border
        {
            BorderBrush = divider,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = nav,
            Width = 170,
        };

        _footer = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#57606a")), TextTrimming = TextTrimming.CharacterEllipsis };
        var footerBorder = new Border
        {
            BorderBrush = divider,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(14, 7),
            Child = _footer,
        };

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        body.Children.Add(navBorder);
        var scroll = new ScrollViewer { Content = _content };
        Grid.SetColumn(scroll, 1);
        body.Children.Add(scroll);

        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        root.Children.Add(body);
        Grid.SetRow(footerBorder, 1);
        root.Children.Add(footerBorder);
        Content = root;

        _content.Content = _generalPanel;

        LoadInitialValues();
        _loading = false;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Refresh();
        Opened += (_, _) => { Refresh(); _timer.Start(); };
        Closed += (_, _) => { _timer.Stop(); Unsubscribe(); };
    }

    // ---------------------------------------------------------------- helpers

    private static TextBlock Label(string text) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Hint(string text) =>
        new() { Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#57606a")) };
    private static TextBox Field(string initial = "") => new() { Text = initial, MinWidth = 120, FontSize = 12 };
    private static Button SmallButton(string text) => new() { Content = text, Padding = new Thickness(14, 4) };
    private static TextBox Output(double height, string watermark) =>
        new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = height, FontSize = 11,
                Watermark = watermark,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace") };
    private static StackPanel Section() =>
        new() { Margin = new Thickness(22, 6, 22, 18), Spacing = 8 };

    private static Control SectionHeader(string text)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 2), Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = text, FontSize = 15, FontWeight = FontWeight.SemiBold });
        panel.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80)) });
        return panel;
    }

    private static StackPanel Row(params Control[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in items) row.Children.Add(c);
        return row;
    }

    private void ShowSection(string? name)
    {
        _content.Content = name switch
        {
            "Serial" => _serialPanel,
            "SSH"    => _sshPanel,
            "MQTT"   => _mqttPanel,
            _        => _generalPanel,
        };
        if (name == "Serial" && !_scannedOnce) RescanPorts();
    }

    private void Persist(Action<JsonObject> mutate)
    {
        if (!Installer.TryUpdateBridgeConfig(mutate, out var path, out var err))
            _footer.Text = $"Failed to save {path}: {err}";
    }

    private bool Send(JsonObject cmd)
    {
        var r = _runner();
        if (r is null) { _footer.Text = "Display is released — reconnect it first (tray menu)."; return false; }
        var ok = r.SendDeviceCommand(cmd);
        if (!ok) _footer.Text = $"Device link not open ({r.LinkDescribe}).";
        return ok;
    }

    private void LoadInitialValues()
    {
        var layout = _runner()?.Routes.ReadPanelLayout();
        _panelCount.Value = layout?.PanelCount ?? 1;
        _firstId.Value = layout?.FirstId ?? 1;
        RebuildSplitRow();
        _autoAssign.IsChecked = _options.AutoAssignNewSessions;
        _transport.SelectedItem = _options.UsesSsh ? "ssh" : _options.UsesMqtt ? "mqtt" : "serial";
        _activePortLabel.Text = $"Active port: {(string.IsNullOrEmpty(_options.ComPort) ? "(none)" : _options.ComPort)}";
        var autoRun = _autoRun;
        Task.Run(() =>
        {
            var registered = Installer.IsRegistered();
            Dispatcher.UIThread.Post(() =>
            {
                var was = _loading; _loading = true;
                autoRun.IsChecked = registered;
                _loading = was;
            });
        });
    }

    // ---------------------------------------------------------------- General

    private async Task OnTransportChanged()
    {
        if (_loading) return;
        await SaveTransportAsync();
    }

    private async void OpenRemoteSetupWizard()
    {
        var wizard = new RemoteSetupWizard(_options, _runner, _restartBridge, _scanPorts);
        await wizard.ShowDialog(this);
        // The wizard may have rewritten the MQTT settings and transport —
        // reflect whatever is now in _options.
        _loading = true;
        _transport.SelectedItem = _options.UsesSsh ? "ssh" : _options.UsesMqtt ? "mqtt" : "serial";
        _mHost.Text = _options.Mqtt.Host;
        _mPort.Text = _options.Mqtt.Port.ToString();
        _mUser.Text = _options.Mqtt.Username;
        _mPass.Text = _options.Mqtt.Password;
        _mCa.Text = _options.Mqtt.CaFile;
        _mDevice.Text = _options.Mqtt.DeviceId;
        if (wizard.Bundle is { } b) _provisionFile.Text = b.DeviceNdjsonPath;
        _loading = false;
        if (wizard.AppliedToBridge)
            _footer.Text = "Remote display set up — bridge is now on the MQTT transport.";
        Refresh();
    }

    private void OnAutoRunToggled()
    {
        if (_loading) return;
        var enabling = _autoRun.IsChecked == true;
        Task.Run(() =>
        {
            _ = enabling ? Installer.Install() : Installer.Uninstall();
            var registered = Installer.IsRegistered();
            Dispatcher.UIThread.Post(() =>
            {
                _loading = true;
                _autoRun.IsChecked = registered;
                _loading = false;
                _footer.Text = registered ? "Run on login enabled." : "Run on login disabled.";
            });
        });
    }

    private void ResendPanelConfig()
    {
        var r = _runner();
        if (r is null) { _footer.Text = "Display is released — reconnect it first (tray menu)."; return; }
        Task.Run(() =>
        {
            var outcome = r.ResendConfigure();
            Dispatcher.UIThread.Post(() => _footer.Text = outcome);
        });
    }

    private void RebuildSplitRow()
    {
        var count = (int)(_panelCount.Value ?? 1);
        var first = (int)(_firstId.Value ?? 1);
        var split = new HashSet<int>(_options.SplitPanels ?? Array.Empty<int>());
        _splitRow.Children.Clear();
        for (var i = 0; i < count; i++)
        {
            var n = first + i;
            _splitRow.Children.Add(new CheckBox { Content = n.ToString(), IsChecked = split.Contains(n), Tag = n });
        }
    }

    private void ApplyLayout()
    {
        var r = _runner();
        if (r is null) { _displayStatus.Text = "Display is released — reconnect it first (tray menu)."; return; }
        var count = (int)(_panelCount.Value ?? 1);
        var first = (int)(_firstId.Value ?? 1);
        var split = _splitRow.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (int)c.Tag!).ToArray();
        if (!r.Routes.SetPanelLayout(count, first)) { _displayStatus.Text = "Layout rejected (1–4 panels, first id 1–99)."; return; }
        _options.SplitPanels = split;
        Persist(b => b["SplitPanels"] = new JsonArray(split.Select(s => (JsonNode)s).ToArray()));
        _displayStatus.Text = r.ResendConfigure();
        Refresh();
    }

    private void Refresh()
    {
        var r = _runner();
        Subscribe(r);
        if (r is null)
        {
            _displayStatus.Text = "Display is released.";
            return;
        }

        // Sessions
        var infos = r.GetSessions();
        var rows = infos.Select(i => new SessionRow(i)).ToList();
        _sessions.ItemsSource = rows;
        if (_selectedSession is not null)
            _sessions.SelectedItem = rows.FirstOrDefault(x => x.Info.SessionId == _selectedSession);

        // Slots
        var routes = r.Routes.ReadRoutes();
        var byId = infos.ToDictionary(i => i.SessionId, i => i);
        var pongClients = r.LatestPong?["clients"] as JsonObject;
        _slotGrid.Children.Clear();
        foreach (var slot in r.Routes.OfferedSlots())
        {
            var holder = routes.FirstOrDefault(kv => kv.Value == slot).Key;
            string body;
            if (holder is not null && byId.TryGetValue(holder, out var info))
                body = $"{SessionRow.Folder(info)}\n{info.State ?? "—"}";
            else if (pongClients?[slot] is JsonObject pc)
                body = $"(other bridge)\n{pc["state"]?.GetValue<string>() ?? "busy"}";
            else
                body = "empty";
            var btn = new Button
            {
                Content = $"{slot}\n{body}",
                Width = 120, Height = 64, Margin = new Thickness(0, 0, 8, 8),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Tag = (slot, holder),
            };
            btn.Click += (_, _) => OnSlotClicked(slot, holder);
            _slotGrid.Children.Add(btn);
        }

        var link = r.LinkIsOpen ? $"link open: {r.LinkDescribe}" : $"link closed: {r.LinkDescribe}";
        _displayStatus.Text = $"{infos.Count} session(s), {routes.Count} routed · {link}";
    }

    private void OnSlotClicked(string slot, string? holder)
    {
        var r = _runner();
        if (r is null) return;
        if (_selectedSession is not null && _selectedSession != holder)
        {
            r.Bind(_selectedSession, slot);
        }
        else if (holder is not null)
        {
            r.Unbind(holder);
        }
        Refresh();
    }

    // ---------------------------------------------------------------- Serial

    private sealed record PortRow(Discovery.ProbeResult Result)
    {
        public override string ToString() =>
            $"{Result.Port} — {Result.Detail}" + (Result.IsClaudePanel ? "" : "  (not a ClaudePanel)");
    }

    private void RescanPorts()
    {
        _scannedOnce = true;
        _serialStatus.Text = "Scanning… (~1s per port)";
        Task.Run(() =>
        {
            List<Discovery.ProbeResult> results;
            try { results = _scanPorts(); }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => _serialStatus.Text = $"Scan failed: {ex.Message}");
                return;
            }
            Dispatcher.UIThread.Post(() =>
            {
                var rows = results.Select(r => new PortRow(r)).ToList();
                _portList.ItemsSource = rows;
                var matches = rows.Count(r => r.Result.IsClaudePanel);
                _serialStatus.Text = rows.Count == 0
                    ? "No serial ports found — is the display plugged in?"
                    : $"{rows.Count} port(s), {matches} ClaudePanel(s). Select one and click Connect selected.";
            });
        });
    }

    private void ConnectSelectedPort()
    {
        if (_portList.SelectedItem is not PortRow row) { _serialStatus.Text = "Select a port first."; return; }
        if (!row.Result.IsClaudePanel) { _serialStatus.Text = $"{row.Result.Port} did not answer like a ClaudePanel — pick another."; return; }
        var port = row.Result.Port;
        _serialStatus.Text = $"Switching to {port}…";
        Task.Run(async () =>
        {
            await _changePort(port);
            Dispatcher.UIThread.Post(() =>
            {
                _activePortLabel.Text = $"Active port: {port}";
                _serialStatus.Text = $"Now using {port}.";
            });
        });
    }

    // ---------------------------------------------------------------- SSH / MQTT

    private void Provision()
    {
        var cmd = new JsonObject
        {
            ["type"] = "provision",
            ["wifi"] = new JsonObject { ["ssid"] = _ssid.Text ?? "", ["psk"] = _psk.Text ?? "" },
            ["ssh"] = new JsonObject
            {
                ["host"] = _host.Text ?? "",
                ["port"] = int.TryParse(_port.Text, out var p) ? p : 22,
                ["user"] = _user.Text ?? "",
                ["listen_port"] = int.TryParse(_listenPort.Text, out var lp) ? lp : 7777,
            },
            ["enabled"] = _enabled.IsChecked == true,
        };
        if (Send(cmd)) _statusOut.Text = "provision sent; waiting for the device…";
    }

    /// <summary>
    /// Send a provision line generated by tools/broker (out/device-&lt;id&gt;.ndjson):
    /// Wi-Fi + MQTT settings + the instance CA, one JSON object per line. USB
    /// only on the device side, like every provision (FIRMWARE.md §8).
    /// </summary>
    private void SendProvisionFile()
    {
        var path = (_provisionFile.Text ?? "").Trim();
        if (path.StartsWith("~/"))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        if (path.Length == 0 || !File.Exists(path)) { _mqttOut.Text = $"No such file: {path}"; return; }
        var sent = 0;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            JsonObject? obj;
            try { obj = JsonNode.Parse(line) as JsonObject; } catch { obj = null; }
            if (obj is null) { _mqttOut.Text = $"Line {sent + 1} is not a JSON object; nothing more sent."; return; }
            if (!Send(obj)) return;
            sent++;
        }
        _mqttOut.Text = sent == 0 ? "File held no provision lines." : $"{sent} provision line(s) sent; waiting for the device…";
    }

    private async Task SaveTransportAsync()
    {
        _options.Transport = _transport.SelectedItem as string ?? "serial";
        _options.Ssh.Host = _bHost.Text ?? "";
        _options.Ssh.Port = int.TryParse(_bPort.Text, out var p) ? p : 22;
        _options.Ssh.User = _bUser.Text ?? "";
        _options.Ssh.ListenPort = int.TryParse(_bListen.Text, out var lp) ? lp : 7777;
        _options.Ssh.LocalPort = int.TryParse(_bLocal.Text, out var lo) ? lo : 7777;
        _options.Ssh.IdentityFile = _bIdentity.Text ?? "";
        _options.Ssh.ExtraArgs = _bExtra.Text ?? "";
        _options.Mqtt.Host = _mHost.Text ?? "";
        _options.Mqtt.Port = int.TryParse(_mPort.Text, out var mp) ? mp : 8883;
        _options.Mqtt.Username = _mUser.Text ?? "";
        _options.Mqtt.Password = _mPass.Text ?? "";
        _options.Mqtt.CaFile = _mCa.Text ?? "";
        _options.Mqtt.DeviceId = _mDevice.Text ?? "";
        Persist(b =>
        {
            b["Transport"] = _options.Transport;
            b["Ssh"] = new JsonObject
            {
                ["Host"] = _options.Ssh.Host, ["Port"] = _options.Ssh.Port, ["User"] = _options.Ssh.User,
                ["ListenPort"] = _options.Ssh.ListenPort, ["LocalPort"] = _options.Ssh.LocalPort,
                ["Executable"] = _options.Ssh.Executable, ["IdentityFile"] = _options.Ssh.IdentityFile,
                ["ExtraArgs"] = _options.Ssh.ExtraArgs,
            };
            b["Mqtt"] = new JsonObject
            {
                ["Host"] = _options.Mqtt.Host, ["Port"] = _options.Mqtt.Port,
                ["Username"] = _options.Mqtt.Username, ["Password"] = _options.Mqtt.Password,
                ["PasswordFile"] = _options.Mqtt.PasswordFile, ["CaFile"] = _options.Mqtt.CaFile,
                ["DeviceId"] = _options.Mqtt.DeviceId,
            };
        });
        _footer.Text = $"Saved ({_options.Transport} transport); restarting the bridge link…";
        await _restartBridge();
        Refresh();
    }

    // Device replies land here (on a thread-pool thread) → marshal to UI.
    private void Subscribe(BridgeRunner? r)
    {
        if (ReferenceEquals(r, _subscribedRunner)) return;
        Unsubscribe();
        if (r is null) return;
        r.DeviceLineReceived += OnDeviceLine;
        _subscribedRunner = r;
    }

    private void Unsubscribe()
    {
        if (_subscribedRunner is not null) _subscribedRunner.DeviceLineReceived -= OnDeviceLine;
        _subscribedRunner = null;
    }

    private void OnDeviceLine(JsonNode doc)
    {
        string? type;
        try { type = doc["type"]?.GetValue<string>(); } catch { return; }
        if (type is not ("pubkey" or "provisioned" or "hostkey_seen" or "tunnel_status" or "mqtt_status")) return;
        Dispatcher.UIThread.Post(() =>
        {
            switch (type)
            {
                case "pubkey":
                    var line = doc["authorized_keys_line"]?.GetValue<string>() ?? "";
                    _keyOut.Tag = line;
                    _keyOut.Text = $"{doc["key"]?.GetValue<string>()}\nfingerprint {doc["fingerprint"]?.GetValue<string>()}\n"
                                 + (doc["generated"]?.GetValue<bool>() == true ? "(newly generated — update authorized_keys on the server)\n" : "")
                                 + $"authorized_keys: {line}";
                    break;
                case "hostkey_seen":
                    _lastSeenFingerprint = doc["fingerprint"]?.GetValue<string>();
                    var pinned = doc["pinned"]?.GetValue<bool>() == true;
                    var match = doc["match"] is JsonValue mv && mv.TryGetValue<bool>(out var m) ? (bool?)m : null;
                    _hostkeyLabel.Text = $"Host key seen: {_lastSeenFingerprint} ({doc["keytype"]?.GetValue<string>()}) — "
                                       + (pinned ? (match == true ? "pinned, matches" : "PINNED, MISMATCH") : "not pinned; compare with `ssh-keygen -lf` on the server, then Pin");
                    break;
                case "mqtt_status":
                    _mqttOut.Text = doc.ToJsonString();
                    break;
                case "provisioned":
                    // A provision can carry SSH and/or MQTT settings; show the
                    // ack wherever the user is looking.
                    _statusOut.Text = doc.ToJsonString();
                    _mqttOut.Text = doc.ToJsonString();
                    break;
                default:
                    _statusOut.Text = doc.ToJsonString();
                    break;
            }
        });
    }

    private sealed record SessionRow(BridgeRunner.SessionInfo Info)
    {
        public static string Folder(BridgeRunner.SessionInfo i) =>
            string.IsNullOrEmpty(i.Cwd) ? i.SessionId[..Math.Min(8, i.SessionId.Length)]
                                        : (Path.GetFileName(i.Cwd.TrimEnd('/', '\\')) is { Length: > 0 } f ? f : i.Cwd);
        private static string Age(DateTimeOffset? t)
        {
            if (t is null) return "";
            var d = DateTimeOffset.Now - t.Value;
            return d.TotalHours >= 1 ? $"{(int)d.TotalHours}h" : $"{Math.Max(0, (int)d.TotalMinutes)}m";
        }
        public override string ToString() =>
            $"{(Info.Slot is null ? "[ — ]" : $"[{Info.Slot}]")}  {Folder(Info)}  ·  {Age(Info.StartedAt)}  ·  {Info.State ?? "?"}"
            + (string.IsNullOrEmpty(Info.LastPrompt) ? "" : $"  ·  “{Info.LastPrompt}”");
    }
}

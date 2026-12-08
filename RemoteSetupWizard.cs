using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ClaudeStatusBridge.RemoteSetup;
using System.Text.Json.Nodes;

namespace ClaudeStatusBridge;

/// <summary>
/// "Set up remote display…" — walks a user with no appetite for shell
/// scripts from "I have some Linux host" to a working MQTT remote link:
/// pick provider (prereq crib only; nothing branches on it), enter SSH +
/// broker details, preflight over ssh, generate + deploy + verify the
/// broker bundle (RemoteSetup/*), provision the display over USB, wait
/// for its presence on the broker, switch this bridge to mqtt. Every
/// secret is generated locally; the bundle's out/ dir never leaves this
/// machine.
/// </summary>
internal sealed class RemoteSetupWizard : Window
{
    private readonly BridgeOptions _options;
    private readonly Func<BridgeRunner?> _runner;
    private readonly Func<Task> _restartBridge;
    private readonly Func<List<Discovery.ProbeResult>> _scanPorts;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>--screenshot harness only: show a step without running its side effects (safe for 0, 1, 4, 6).</summary>
    internal void DevShowStep(int step) { if (step is 0 or 1 or 4 or 6) GoTo(step); }

    /// <summary>Set once generation succeeds; read by SettingsWindow after close.</summary>
    public BrokerBundle.Result? Bundle { get; private set; }
    public bool AppliedToBridge { get; private set; }

    private int _step;
    private bool _busy;
    private readonly ContentControl _content = new();
    // Step panels are built once and cached: the named controls inside them
    // (_deployLog, _usbPorts, …) are long-lived fields, and re-running a
    // Build method would try to give them a second visual parent.
    private readonly Control?[] _pages = new Control?[7];
    private readonly Button _back = new() { Content = "Back", Padding = new Thickness(16, 5) };
    private readonly Button _next = new() { Content = "Next", Padding = new Thickness(16, 5) };
    private readonly Button _cancel = new() { Content = "Cancel", Padding = new Thickness(16, 5) };

    // Step 0 — provider crib
    private readonly ComboBox _provider;
    private readonly TextBlock _prereqs;

    // Step 1 — details
    private readonly TextBox _sshDest, _sshPort, _sshIdentity;
    private readonly TextBox _brokerHost, _brokerPort;
    private readonly TextBox _displayName, _bridgeName;
    private readonly TextBox _wifiSsid, _wifiPsk;
    private readonly TextBlock _detailsError;

    // Step 2 — preflight
    private readonly TextBlock _pfSsh, _pfDocker, _pfPort;
    private readonly TextBlock _pfHint;
    private bool _preflightOk;
    private bool _remoteIsRoot;

    // Step 3 — deploy
    private readonly TextBox _deployLog;
    private bool _deployOk;

    // Step 4 — provision
    private readonly ListBox _usbPorts;
    private readonly TextBlock _provStatus;

    // Step 5 — presence
    private readonly TextBlock _presenceStatus;
    private bool _presenceSeen;

    // Step 6 — done
    private readonly TextBlock _doneSummary;

    public RemoteSetupWizard(
        BridgeOptions options, Func<BridgeRunner?> runner, Func<Task> restartBridge,
        Func<List<Discovery.ProbeResult>> scanPorts)
    {
        _options = options;
        _runner = runner;
        _restartBridge = restartBridge;
        _scanPorts = scanPorts;

        Title = "Set up remote display";
        Width = 700;
        Height = 620;
        CanResize = true;

        _provider = new ComboBox
        {
            ItemsSource = new[]
            {
                "Microsoft Azure", "Amazon Web Services", "DigitalOcean",
                "Raspberry Pi / home server", "My own host",
            },
            SelectedIndex = 4,
            Width = 260,
        };
        _prereqs = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, LineHeight = 20 };
        _provider.SelectionChanged += (_, _) => UpdatePrereqs();

        _sshDest = Field("", 240); _sshPort = Field("22", 70); _sshIdentity = Field("", 240);
        _brokerHost = Field("", 240); _brokerPort = Field("8883", 70);
        // Default the bridge identity to the username: machine names are
        // often auto-generated junk, and "whose laptop" is the useful fact.
        _displayName = Field("panel", 160); _bridgeName = Field(BrokerBundle.Slug(Environment.UserName), 160);
        _wifiSsid = Field("", 180); _wifiPsk = Field("", 180); _wifiPsk.PasswordChar = '•';
        _detailsError = Err();
        _sshDest.TextChanged += (_, _) =>
        {
            // Default the broker address to the ssh host until edited.
            if (_brokerHost.Tag is not true)
                _brokerHost.Text = HostPart(_sshDest.Text ?? "");
        };
        _brokerHost.TextChanged += (_, _) =>
        {
            if (_brokerHost.IsFocused) _brokerHost.Tag = true;
        };

        _pfSsh = Check(); _pfDocker = Check(); _pfPort = Check();
        _pfHint = Err();

        _deployLog = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontSize = 11, FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace"),
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        _usbPorts = new ListBox { Height = 140 };
        _provStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };

        _presenceStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        _doneSummary = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, LineHeight = 20 };

        _back.Click += (_, _) => GoTo(_step - 1);
        _next.Click += async (_, _) => await OnNext();
        _cancel.Click += (_, _) => Close();
        Closed += (_, _) => { try { _cts.Cancel(); } catch { } };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(16, 10),
        };
        buttons.Children.Add(_back);
        buttons.Children.Add(_next);
        buttons.Children.Add(_cancel);

        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        var scroll = new ScrollViewer { Content = _content };
        root.Children.Add(scroll);
        var bar = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = buttons,
        };
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);
        Content = root;

        UpdatePrereqs();
        GoTo(0);
    }

    // ================================================================ steps

    private void GoTo(int step)
    {
        _step = Math.Clamp(step, 0, 6);
        _content.Content = _pages[_step] ??= _step switch
        {
            0 => BuildStep0(),
            1 => BuildStep1(),
            2 => BuildStep2(),
            3 => BuildStep3(),
            4 => BuildStep4(),
            5 => BuildStep5(),
            _ => BuildStep6(),
        };
        UpdateButtons();
        switch (_step)
        {
            case 2: _ = RunPreflight(); break;
            case 3: _ = RunDeploy(); break;
            case 4: RefreshUsbPorts(); break;
            case 5: _ = RunPresenceWait(); break;
            case 6: UpdateDoneSummary(); break;
        }
    }

    private void UpdateButtons()
    {
        _back.IsEnabled = !_busy && _step is >= 1 and <= 4;
        _next.Content = _step switch
        {
            0 => "Proceed",
            4 => "Provision over USB",
            5 => _presenceSeen ? "Next" : "Skip for now",
            6 => "Finish",
            _ => "Next",
        };
        _next.IsEnabled = !_busy && _step switch
        {
            2 => _preflightOk,
            3 => _deployOk,
            _ => true,
        };
        _cancel.IsEnabled = _step != 6;
    }

    private async Task OnNext()
    {
        switch (_step)
        {
            case 1:
                if (!ValidateDetails()) return;
                GoTo(2);
                break;
            case 4:
                await ProvisionOverUsb();   // advances itself on success
                break;
            case 6:
                await ApplyAndFinish();
                break;
            default:
                GoTo(_step + 1);
                break;
        }
    }

    // ---------------------------------------------------------------- step 0

    private Control BuildStep0()
    {
        var p = Page("Where will your broker live?",
            "The display and this bridge are on networks that can't see each "
          + "other, so both dial out to a tiny message broker you control. "
          + "Any always-on Linux host that can run Docker works. Pick whichever "
          + "option you're most comfortable with — the setup steps are "
          + "identical afterwards; this choice only tailors the checklist below.");
        p.Children.Add(Row(Label("Host"), _provider));
        p.Children.Add(_prereqs);
        return p;
    }

    private void UpdatePrereqs()
    {
        var common = "\nIn every case you'll also need:\n"
          + "  •  ssh access to it from this machine without a password prompt (key or agent)\n"
          + "  •  its port 8883 (changeable) reachable from BOTH this machine's network and the display's\n"
          + "  •  Docker on the host — the wizard checks, and can install it for you\n\n"
          + "The wizard generates every certificate and password itself and "
          + "keeps them on this machine. Expect the whole thing to take about "
          + "five minutes.";
        _prereqs.Text = (_provider.SelectedIndex switch
        {
            0 => "Before proceeding you need:\n"
               + "  •  An Azure account with a small Linux VM (Create a resource → "
               + "Virtual machine; Ubuntu LTS; size B1s is plenty, ≈ $8/mo)\n"
               + "  •  Its public IP address (assigned at creation)\n"
               + "  •  An inbound rule for TCP 8883 in the VM's network security group "
               + "(VM → Networking → Add inbound port rule)\n"
               + "  •  Your SSH public key added when creating the VM",
            1 => "Before proceeding you need:\n"
               + "  •  An AWS account with a small EC2 instance (Ubuntu LTS; "
               + "t3.micro or t4g.micro is plenty)\n"
               + "  •  A public IP (auto-assign at launch, or an Elastic IP)\n"
               + "  •  An inbound rule for TCP 8883 in the instance's security group\n"
               + "  •  The key pair you chose at launch, available on this machine",
            2 => "Before proceeding you need:\n"
               + "  •  A DigitalOcean account with a basic droplet (Ubuntu LTS; "
               + "the $6/mo size is plenty; the \"Docker\" marketplace image skips a step)\n"
               + "  •  The droplet's public IP address\n"
               + "  •  TCP 8883 allowed, if you use a cloud firewall or ufw\n"
               + "  •  Your SSH key added when creating the droplet",
            3 => "Before proceeding you need:\n"
               + "  •  A Raspberry Pi (or any always-on Linux box) on your home "
               + "network with SSH enabled\n"
               + "  •  A port forward on your router: external TCP 8883 → the Pi\n"
               + "  •  Your home network's public IP, or a dynamic-DNS name — this "
               + "is the address the display and bridge will dial\n"
               + "  •  Heads-up: this only works if the display's network and your "
               + "dev machines can both reach your home connection",
            _ => "Before proceeding you need:\n"
               + "  •  Any Linux host you can ssh into that can run Docker\n"
               + "  •  That's it — if you can `ssh you@yourhost` from a terminal "
               + "on this machine, you're ready",
        }) + common;
    }

    // ---------------------------------------------------------------- step 1

    private Control BuildStep1()
    {
        var p = Page("Connection details",
            "The ssh address is how this wizard configures the host. The broker "
          + "address is what the display and bridge will dial afterwards — "
          + "usually the same machine's public name or IP.");
        p.Children.Add(Row(Label("ssh destination"), _sshDest, Label("port"), _sshPort));
        p.Children.Add(Hint("user@host — ~/.ssh/config aliases work too."));
        p.Children.Add(Row(Label("ssh identity file"), _sshIdentity));
        p.Children.Add(Hint("Optional; leave blank to use your agent / ssh config."));
        p.Children.Add(Row(Label("Broker address"), _brokerHost, Label("port"), _brokerPort));
        p.Children.Add(Hint("Public IP or DNS name. Goes into the TLS certificate, so it must be exactly what clients dial."));
        p.Children.Add(Row(Label("Display name"), _displayName, Label("This bridge's name"), _bridgeName));
        p.Children.Add(Hint("Short labels (a-z, 0-9, dashes). They become the MQTT identities."));
        p.Children.Add(Row(Label("Display's Wi-Fi SSID"), _wifiSsid, Label("Password"), _wifiPsk));
        p.Children.Add(Hint("The Wi-Fi the display should join. Sent to the device over USB only."));
        p.Children.Add(_detailsError);
        return p;
    }

    private bool ValidateDetails()
    {
        var dest = (_sshDest.Text ?? "").Trim();
        if (dest.Length == 0) { _detailsError.Text = "ssh destination is required."; return false; }
        if ((_brokerHost.Text ?? "").Trim().Length == 0) { _detailsError.Text = "Broker address is required."; return false; }
        if (!int.TryParse(_brokerPort.Text, out var bp) || bp is < 1 or > 65535) { _detailsError.Text = "Broker port must be 1–65535."; return false; }
        if (!int.TryParse(_sshPort.Text, out var sp) || sp is < 1 or > 65535) { _detailsError.Text = "ssh port must be 1–65535."; return false; }
        if ((_wifiSsid.Text ?? "").Trim().Length == 0) { _detailsError.Text = "Wi-Fi SSID is required (the display needs a network)."; return false; }
        _detailsError.Text = "";
        return true;
    }

    private SshExec.SshTarget Target() => new(
        (_sshDest.Text ?? "").Trim(),
        int.TryParse(_sshPort.Text, out var p) ? p : 22,
        (_sshIdentity.Text ?? "").Trim());

    private string BrokerHost() => (_brokerHost.Text ?? "").Trim();
    private int BrokerPort() => int.TryParse(_brokerPort.Text, out var p) ? p : 8883;
    private string DeviceId() => BrokerBundle.Slug(_displayName.Text ?? "panel");
    private string BridgeId() => BrokerBundle.Slug(_bridgeName.Text ?? Environment.MachineName);
    private string InstanceName() => DeviceId();
    private string RemoteDir() => $"csb-broker/{InstanceName()}";

    // ---------------------------------------------------------------- step 2

    private Control BuildStep2()
    {
        var p = Page("Checking the host…", "Everything here runs over your own ssh. Nothing is changed yet.");
        p.Children.Add(_pfSsh);
        p.Children.Add(_pfDocker);
        p.Children.Add(_pfPort);
        p.Children.Add(_pfHint);
        var again = SmallButton("Run checks again");
        again.Click += (_, _) => _ = RunPreflight();
        var installDocker = SmallButton("Install Docker for me");
        installDocker.Click += (_, _) => _ = InstallDocker();
        p.Children.Add(Row(again, installDocker));
        return p;
    }

    private async Task RunPreflight()
    {
        _busy = true; _preflightOk = false; UpdateButtons();
        _pfSsh.Text = "…  ssh connection"; _pfDocker.Text = "…  Docker"; _pfPort.Text = "…  broker port"; _pfHint.Text = "";

        var t = Target();
        var hello = await SshExec.RunAsync(t, "id -u && uname -sm", TimeSpan.FromSeconds(25));
        if (!hello.Ok)
        {
            _pfSsh.Text = "✗  ssh connection failed";
            _pfHint.Text = $"ssh said: {hello.FirstError}\nCheck the destination, and that your key works without a passphrase prompt (BatchMode).";
            _busy = false; UpdateButtons();
            return;
        }
        var outLines = hello.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _remoteIsRoot = outLines.ElementAtOrDefault(0) == "0";
        _pfSsh.Text = $"✓  ssh connection ({outLines.ElementAtOrDefault(1) ?? "ok"}, {(_remoteIsRoot ? "root" : "non-root user")})";

        var docker = await SshExec.RunAsync(t,
            "docker compose version >/dev/null 2>&1 && echo full || "
          + "(command -v docker >/dev/null 2>&1 && echo nocompose || echo none)",
            TimeSpan.FromSeconds(25));
        var dockerState = docker.Stdout.Trim();
        _pfDocker.Text = dockerState switch
        {
            "full" => "✓  Docker with the compose plugin",
            "nocompose" => "✗  Docker is present but the compose plugin is missing",
            _ => "✗  Docker is not installed",
        };

        var port = BrokerPort();
        var portCheck = await SshExec.RunAsync(t,
            $"(command -v ss >/dev/null 2>&1 && ss -tln || netstat -tln 2>/dev/null) | grep -q ':{port} ' && echo busy || echo free",
            TimeSpan.FromSeconds(25));
        var portBusy = portCheck.Stdout.Trim() == "busy";
        _pfPort.Text = portBusy
            ? $"•  port {port} already has a listener (fine if it's an earlier broker of yours — deploying replaces it)"
            : $"✓  port {port} is free";

        _preflightOk = dockerState == "full";
        if (!_preflightOk)
            _pfHint.Text = _remoteIsRoot
                ? "Click \"Install Docker for me\" (runs get.docker.com over ssh), or install it yourself and re-run the checks."
                : "Your ssh user can't install packages non-interactively. On the host, run:\n"
                + "    curl -fsSL https://get.docker.com | sudo sh\nthen re-run the checks.";
        _busy = false; UpdateButtons();
    }

    private async Task InstallDocker()
    {
        if (!_remoteIsRoot)
        {
            _pfHint.Text = "The ssh user isn't root, so the installer would stall at a sudo prompt. Run it on the host yourself:\n"
                         + "    curl -fsSL https://get.docker.com | sudo sh";
            return;
        }
        _busy = true; UpdateButtons();
        _pfDocker.Text = "…  installing Docker (a few minutes on a small host)";
        var r = await SshExec.RunAsync(Target(),
            "curl -fsSL https://get.docker.com | sh", TimeSpan.FromMinutes(6));
        _busy = false;
        if (r.Ok) await RunPreflight();
        else
        {
            _pfDocker.Text = "✗  Docker install failed";
            _pfHint.Text = r.FirstError;
            UpdateButtons();
        }
    }

    // ---------------------------------------------------------------- step 3

    private Control BuildStep3()
    {
        var p = Page("Setting up the broker…",
            "Generating certificates and credentials locally, shipping the "
          + "bundle to the host, starting the broker, then proving from here "
          + "that TLS and authentication work.");
        p.Children.Add(_deployLog);
        return p;
    }

    private async Task RunDeploy()
    {
        _busy = true; _deployOk = false; UpdateButtons();
        _deployLog.Text = "";
        void log(string line) => _deployLog.Text += line + "\n";

        try
        {
            log($"Generating instance '{InstanceName()}' (CA, server cert, credentials)…");
            var bundle = await Task.Run(() => BrokerBundle.Generate(
                InstanceName(), BrokerHost(), BrokerPort(),
                DeviceId(), BridgeId(),
                (_wifiSsid.Text ?? "").Trim(), _wifiPsk.Text ?? ""));
            Bundle = bundle;
            log($"  bundle: {bundle.Dir}");

            log($"Deploying to {Target().Destination}:{RemoteDir()}…");
            var dep = await SshExec.DeployDirectoryAsync(Target(), bundle.Dir, RemoteDir(), TimeSpan.FromMinutes(2));
            if (!dep.Ok) { log($"  ✗ upload failed: {dep.FirstError}"); Fail(); return; }
            log("  uploaded (credentials and provision files stayed local)");

            log("Starting the broker (docker compose up -d)…");
            var up = await SshExec.RunAsync(Target(),
                $"cd '{RemoteDir()}' && docker compose up -d --force-recreate", TimeSpan.FromMinutes(4));
            if (!up.Ok) { log($"  ✗ compose failed: {up.FirstError}"); Fail(); return; }
            log("  broker container is up");

            log($"Verifying from this machine ({BrokerHost()}:{BrokerPort()})…");
            await Task.Delay(1500, _cts.Token);   // give mosquitto a beat to bind
            var (ok, detail) = await BrokerProbe.VerifyAsync(
                bundle.BrokerHost, bundle.Port, bundle.CaPem,
                bundle.BridgeUser, bundle.BridgePassword, bundle.DeviceId, _cts.Token);
            if (!ok)
            {
                log($"  ✗ {detail}");
                log("");
                log($"If the container is running, this is usually the firewall: open TCP {BrokerPort()} "
                  + "to the internet in your provider's firewall / security group / router, then press Back and Next to retry.");
                Fail(); return;
            }
            log($"  ✓ {detail}");
            log("");
            log("Broker is ready.");
            _deployOk = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            log($"✗ {ex.GetBaseException().Message}");
        }
        finally
        {
            _busy = false; UpdateButtons();
        }

        void Fail() { _busy = false; UpdateButtons(); }
    }

    // ---------------------------------------------------------------- step 4

    private Control BuildStep4()
    {
        var p = Page("Provision the display (USB)",
            "Connect the display to this machine with a USB cable. Its Wi-Fi "
          + "and broker credentials transfer over the cable — plugging it in "
          + "is what authorizes the change. If the display lives elsewhere, "
          + "skip this and send the provision file from Settings → MQTT on "
          + "the machine it's plugged into.");
        var rescan = SmallButton("Rescan");
        rescan.Click += (_, _) => RefreshUsbPorts();
        var skip = SmallButton("Skip — provision later");
        skip.Click += (_, _) => GoTo(5);
        p.Children.Add(_usbPorts);
        p.Children.Add(Row(rescan, skip));
        p.Children.Add(_provStatus);
        return p;
    }

    private void RefreshUsbPorts()
    {
        _provStatus.Text = "Scanning USB ports…";
        Task.Run(() =>
        {
            var results = _scanPorts();
            Dispatcher.UIThread.Post(() =>
            {
                var rows = results.Where(r => r.IsClaudePanel)
                                  .Select(r => new PortRow(r)).ToList();
                _usbPorts.ItemsSource = rows;
                if (rows.Count > 0) _usbPorts.SelectedIndex = 0;
                _provStatus.Text = rows.Count == 0
                    ? "No display found on USB. Plug it in and rescan, or skip."
                    : $"Found {rows.Count} display(s). Select one and click \"Provision over USB\".";
            });
        });
    }

    private sealed record PortRow(Discovery.ProbeResult Result)
    {
        public override string ToString() => $"{Result.Port} — {Result.Detail}";
    }

    private async Task ProvisionOverUsb()
    {
        if (Bundle is null) return;
        if (_usbPorts.SelectedItem is not PortRow row)
        {
            _provStatus.Text = "Select a port first (or skip).";
            return;
        }
        _busy = true; UpdateButtons();
        _provStatus.Text = $"Provisioning over {row.Result.Port}…";

        var line = (await File.ReadAllTextAsync(Bundle.DeviceNdjsonPath)).Trim();
        var (ok, detail) = await Task.Run(() => SendOverUsb(row.Result.Port, line));
        _busy = false; UpdateButtons();
        if (ok)
        {
            _provStatus.Text = "Device accepted the settings.";
            GoTo(5);
        }
        else
        {
            _provStatus.Text = $"Provisioning failed: {detail}";
        }
    }

    /// <summary>
    /// Fire the provision line at the device and wait for its
    /// {"type":"provisioned"} verdict. Uses the live runner when it already
    /// holds this port (serial transport); otherwise opens a temporary
    /// SerialOutput of its own.
    /// </summary>
    private (bool ok, string detail) SendOverUsb(string port, string line)
    {
        var runner = _runner();
        var viaRunner = runner is not null && runner.LinkIsOpen
            && !_options.UsesSsh && !_options.UsesMqtt
            && string.Equals(_options.ComPort, port, StringComparison.OrdinalIgnoreCase);

        var verdict = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLine(JsonNode doc)
        {
            try
            {
                if (doc["type"]?.GetValue<string>() != "provisioned") return;
                var ok = doc["ok"]?.GetValue<bool>() == true;
                verdict.TrySetResult((ok, ok ? "ok" : doc["error"]?.GetValue<string>() ?? "device refused"));
            }
            catch { }
        }

        if (viaRunner)
        {
            runner!.DeviceLineReceived += OnLine;
            try
            {
                if (!runner.SendDeviceCommand(JsonNode.Parse(line)!.AsObject()))
                    return (false, "bridge link did not accept the write");
                return Await(verdict);
            }
            finally { runner.DeviceLineReceived -= OnLine; }
        }

        var temp = new BridgeOptions { ComPort = port, BaudRate = _options.BaudRate };
        using var serial = new SerialOutput(temp);
        serial.LineReceived += OnLine;
        if (!serial.TryOpen()) return (false, $"could not open {port}");
        if (!serial.WriteLine(line)) return (false, "write failed");
        return Await(verdict);

        static (bool, string) Await(TaskCompletionSource<(bool, string)> tcs)
        {
            try
            {
                return tcs.Task.Wait(TimeSpan.FromSeconds(8))
                    ? tcs.Task.Result
                    : (false, "no reply from the device (8s)");
            }
            catch (Exception ex) { return (false, ex.GetBaseException().Message); }
        }
    }

    // ---------------------------------------------------------------- step 5

    private Control BuildStep5()
    {
        var p = Page("Waiting for the display…",
            "Power the display on its own network now (Wi-Fi reach matters, "
          + "USB is no longer needed). The moment it reaches the broker, its "
          + "presence shows up here — that's the end-to-end proof.");
        p.Children.Add(_presenceStatus);
        return p;
    }

    private async Task RunPresenceWait()
    {
        if (Bundle is null) return;
        _presenceSeen = false;
        _presenceStatus.Text = "⏳  Listening on the broker for the display's presence…";
        UpdateButtons();
        try
        {
            while (!_cts.IsCancellationRequested && _step == 5 && !_presenceSeen)
            {
                var (ok, detail) = await BrokerProbe.WaitForPresenceAsync(
                    Bundle.BrokerHost, Bundle.Port, Bundle.CaPem,
                    Bundle.BridgeUser, Bundle.BridgePassword, Bundle.DeviceId,
                    TimeSpan.FromSeconds(30), _cts.Token);
                if (ok)
                {
                    _presenceSeen = true;
                    _presenceStatus.Text = $"✓  {detail} — the remote link works end to end.";
                    UpdateButtons();
                    return;
                }
                _presenceStatus.Text = $"⏳  Still waiting ({detail}). The display retries every few seconds once powered; "
                                     + "first boot on a new Wi-Fi can take a minute.";
            }
        }
        catch (OperationCanceledException) { }
    }

    // ---------------------------------------------------------------- step 6

    private Control BuildStep6()
    {
        var p = Page("Switch this bridge over", "");
        p.Children.Add(_doneSummary);
        return p;
    }

    private void UpdateDoneSummary()
    {
        _doneSummary.Text =
            (_presenceSeen
                ? "The display is online at the broker. "
                : "The display hasn't been seen yet — the settings below are still correct, "
                + "and the bridge will connect to it whenever it appears. ")
          + "Clicking Finish saves this bridge's MQTT settings and restarts its link.\n\n"
          + $"Everything generated lives in:\n    {Bundle?.Dir}\n\n"
          + $"•  device provision file (if you skipped USB): out/device-{Bundle?.DeviceId}.ndjson\n"
          + "•  creds.txt holds every password; the whole folder is secret material\n"
          + "•  re-running the wizard for the same display name rotates everything";
    }

    private async Task ApplyAndFinish()
    {
        if (Bundle is null) { Close(); return; }
        _busy = true; UpdateButtons();
        _options.Transport = "mqtt";
        _options.Mqtt.Host = Bundle.BrokerHost;
        _options.Mqtt.Port = Bundle.Port;
        _options.Mqtt.Username = Bundle.BridgeUser;
        _options.Mqtt.Password = Bundle.BridgePassword;
        _options.Mqtt.CaFile = Bundle.CaCrtPath;
        _options.Mqtt.DeviceId = Bundle.DeviceId;
        Installer.TryUpdateBridgeConfig(b =>
        {
            b["Transport"] = "mqtt";
            b["Mqtt"] = new JsonObject
            {
                ["Host"] = Bundle.BrokerHost, ["Port"] = Bundle.Port,
                ["Username"] = Bundle.BridgeUser, ["Password"] = Bundle.BridgePassword,
                ["PasswordFile"] = _options.Mqtt.PasswordFile,
                ["CaFile"] = Bundle.CaCrtPath, ["DeviceId"] = Bundle.DeviceId,
            };
        }, out _, out _);
        AppliedToBridge = true;
        await _restartBridge();
        _busy = false;
        Close();
    }

    // ---------------------------------------------------------------- ui kit

    private static StackPanel Page(string title, string intro)
    {
        var p = new StackPanel { Margin = new Thickness(24, 18), Spacing = 10 };
        p.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold });
        if (intro.Length > 0)
            p.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = new SolidColorBrush(Color.Parse("#57606a")) });
        return p;
    }

    private static TextBlock Label(string text) =>
        new() { Text = text, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private static TextBlock Hint(string text) =>
        new() { Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#57606a")) };
    private static TextBlock Err() =>
        new() { Text = "", FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#c0392b")) };
    private static TextBlock Check() => new() { FontSize = 13 };
    private static TextBox Field(string initial, double width) =>
        new() { Text = initial, Width = width, FontSize = 12 };
    private static Button SmallButton(string text) => new() { Content = text, Padding = new Thickness(14, 4) };
    private static StackPanel Row(params Control[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in items) row.Children.Add(c);
        return row;
    }

    private static string HostPart(string sshDest)
    {
        var s = sshDest.Trim();
        var at = s.LastIndexOf('@');
        return at >= 0 ? s[(at + 1)..] : s;
    }
}

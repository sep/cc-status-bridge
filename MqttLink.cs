using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;

namespace ClaudeStatusBridge;

/// <summary>
/// Device link over MQTT (wire protocol v1.5, FIRMWARE.md §8 "Remote link
/// over MQTT"). Both the display and this bridge dial out to a broker the
/// user controls; neither needs a network path to the other.
///
/// Topics (suffix = this bridge's username, enforced by the broker ACL):
///   publish    csb/{device}/h2d/{username}   wire lines, QoS 1
///   subscribe  csb/{device}/d2h/{username}   replies, QoS 1
///   subscribe  csb/{device}/presence         retained; LWT marks the device offline
///
/// The broker's certificate is validated ONLY against the instance CA in
/// Mqtt.CaFile (tools/broker); the OS trust store is never consulted.
///
/// "Open" means "connected to the broker": a dark device shows up as missed
/// pongs and an offline presence, not as a closed link. When a presence
/// message carries a new boot_id while the link is open, the link closes
/// itself so BridgeRunner's monitor reopens it and re-emits every snapshot
/// (same catch-up path as a USB or SSH reconnect).
///
/// Threading: MQTTnet raises ApplicationMessageReceivedAsync on its packet
/// receive loop. That handler must never block on _lock (a concurrent
/// WriteLine holds it while waiting for a PUBACK processed by the same
/// loop), so the presence-triggered close hops to the thread pool.
/// </summary>
public sealed class MqttLink : IDeviceLink
{
    private readonly BridgeOptions _o;
    private readonly object _lock = new();

    private IMqttClient?      _client;
    private X509Certificate2? _ca;
    private DateTime          _nextConnectAt = DateTime.MinValue;
    private bool              _configWarned;
    private string?           _lastBootId;

    public event Action<JsonNode>? LineReceived;

    public MqttLink(BridgeOptions options)
    {
        _o = options;
        var caPath = ExpandHome(_o.Mqtt.CaFile);
        if (string.IsNullOrWhiteSpace(caPath)) return;
        try
        {
            _ca = X509Certificate2.CreateFromPem(File.ReadAllText(caPath));
        }
        catch (Exception ex)
        {
            Log.Warn($"[mqtt] cannot load CA file '{caPath}': {ex.GetBaseException().Message}");
        }
    }

    private string TopicH2d      => $"csb/{_o.Mqtt.DeviceId}/h2d/{_o.Mqtt.Username}";
    private string TopicD2h      => $"csb/{_o.Mqtt.DeviceId}/d2h/{_o.Mqtt.Username}";
    private string TopicPresence => $"csb/{_o.Mqtt.DeviceId}/presence";

    public string Describe =>
        $"mqtt {_o.Mqtt.Host}:{_o.Mqtt.Port} device {_o.Mqtt.DeviceId} as {_o.Mqtt.Username}";

    public bool IsOpen
    {
        get { lock (_lock) return _client?.IsConnected == true; }
    }

    // "Available" = configured well enough to try. Reachability is what
    // TryOpen discovers; probing the broker here would just double the
    // connection churn on every poll.
    public bool IsDeviceAvailable()
    {
        var ok = !string.IsNullOrWhiteSpace(_o.Mqtt.Host)
              && !string.IsNullOrWhiteSpace(_o.Mqtt.Username)
              && !string.IsNullOrWhiteSpace(_o.Mqtt.DeviceId)
              && _ca is not null;
        if (!ok && !_configWarned)
        {
            _configWarned = true;
            Log.Warn("[mqtt] Bridge:Mqtt Host / Username / DeviceId / CaFile not all configured; transport idle");
        }
        return ok;
    }

    public bool TryOpen()
    {
        lock (_lock)
        {
            if (_client?.IsConnected == true) return true;
            if (!IsDeviceAvailable()) return false;
            if (DateTime.UtcNow < _nextConnectAt) return false;
            _nextConnectAt = DateTime.UtcNow.AddSeconds(2);

            try
            {
                if (_client is null)
                {
                    _client = new MqttFactory().CreateMqttClient();
                    _client.ApplicationMessageReceivedAsync += OnMessage;
                    _client.DisconnectedAsync += e =>
                    {
                        Log.Warn($"[mqtt] disconnected: {e.ReasonString ?? e.Reason.ToString()}");
                        return Task.CompletedTask;
                    };
                }

                var options = new MqttClientOptionsBuilder()
                    .WithTcpServer(_o.Mqtt.Host, _o.Mqtt.Port)
                    .WithCredentials(_o.Mqtt.Username, ResolvePassword())
                    .WithClientId(_o.Mqtt.Username)
                    .WithCleanSession()
                    .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
                    .WithTlsOptions(tls => tls
                        .UseTls()
                        .WithCertificateValidationHandler(ValidateBrokerCertificate))
                    .Build();

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                _client.ConnectAsync(options, cts.Token).GetAwaiter().GetResult();
                _client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                        .WithTopicFilter(TopicD2h, MqttQualityOfServiceLevel.AtLeastOnce)
                        .WithTopicFilter(TopicPresence, MqttQualityOfServiceLevel.AtLeastOnce)
                        .Build(), cts.Token).GetAwaiter().GetResult();

                Log.Info($"[mqtt] connected to {_o.Mqtt.Host}:{_o.Mqtt.Port}; subscribed {TopicD2h}, {TopicPresence}");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn($"[mqtt] connect to {_o.Mqtt.Host}:{_o.Mqtt.Port} failed: {ex.GetBaseException().Message}");
                return false;
            }
        }
    }

    public void CloseIfOpen()
    {
        lock (_lock)
        {
            if (_client?.IsConnected != true) return;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                _client.DisconnectAsync(new MqttClientDisconnectOptions(), cts.Token).GetAwaiter().GetResult();
            }
            catch { }
        }
    }

    public bool WriteLine(string line)
    {
        lock (_lock)
        {
            if (_client?.IsConnected != true) return false;
            try
            {
                var msg = new MqttApplicationMessageBuilder()
                    .WithTopic(TopicH2d)
                    .WithPayload(Encoding.UTF8.GetBytes(line))
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                    .Build();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var result = _client.PublishAsync(msg, cts.Token).GetAwaiter().GetResult();
                if (result.IsSuccess) return true;
                Log.Warn($"[mqtt] publish refused: {result.ReasonString ?? result.ReasonCode.ToString()}");
                return false;
            }
            catch (Exception ex)
            {
                Log.Warn($"[mqtt] publish failed: {ex.GetBaseException().Message}");
                return false;
            }
        }
    }

    public void Dispose()
    {
        CloseIfOpen();
        lock (_lock)
        {
            try { _client?.Dispose(); } catch { }
            _client = null;
        }
        _ca?.Dispose();
    }

    // ------------------------------------------------------------------

    private Task OnMessage(MqttApplicationMessageReceivedEventArgs e)
    {
        string text;
        try { text = Encoding.UTF8.GetString(e.ApplicationMessage.PayloadSegment); }
        catch { return Task.CompletedTask; }

        JsonNode? doc = null;
        try { doc = JsonNode.Parse(text); } catch { }
        if (doc is null) return Task.CompletedTask;

        if (e.ApplicationMessage.Topic == TopicPresence)
            HandlePresence(doc);

        try { LineReceived?.Invoke(doc); } catch { }
        return Task.CompletedTask;
    }

    private void HandlePresence(JsonNode doc)
    {
        bool online = false;
        string? bootId = null;
        try
        {
            online = doc["online"]?.GetValue<bool>() == true;
            bootId = doc["boot_id"]?.GetValue<string>();
        }
        catch { return; }

        if (!online)
        {
            Log.Warn("[mqtt] device presence: offline (broker last-will)");
            return;
        }

        var previous = _lastBootId;
        _lastBootId = bootId;
        if (previous is not null && bootId is not null && previous != bootId)
        {
            // New boot while we were connected: cycle the link so the
            // monitor's reopen path re-sends configure-on-mismatch and
            // re-emits every session snapshot. Must not block this
            // (packet receive) thread on _lock — see class comment.
            Log.Info($"[mqtt] device rebooted (boot_id {previous} -> {bootId}); cycling link to resync");
            Task.Run(CloseIfOpen);
        }
        else if (previous is null)
        {
            Log.Info($"[mqtt] device presence: online (boot_id {bootId ?? "?"})");
        }
    }

    private bool ValidateBrokerCertificate(MqttClientCertificateValidationEventArgs e)
    {
        if (_ca is null) return false;
        // SslStream has already checked name and availability against the
        // target host; only the chain verdict is ours to replace (the
        // instance CA is private, so the default chain always fails).
        const SslPolicyErrors fatal = SslPolicyErrors.RemoteCertificateNameMismatch
                                    | SslPolicyErrors.RemoteCertificateNotAvailable;
        if ((e.SslPolicyErrors & fatal) != 0 || e.Certificate is null)
        {
            Log.Warn($"[mqtt] broker certificate rejected: {e.SslPolicyErrors}");
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        using var leaf = X509CertificateLoader.LoadCertificate(e.Certificate.GetRawCertData());
        var ok = chain.Build(leaf)
              && chain.ChainElements[^1].Certificate.Thumbprint == _ca.Thumbprint;
        if (!ok)
            Log.Warn("[mqtt] broker certificate does not chain to the instance CA (Bridge:Mqtt:CaFile)");
        return ok;
    }

    private string ResolvePassword()
    {
        var file = ExpandHome(_o.Mqtt.PasswordFile);
        if (string.IsNullOrWhiteSpace(file)) return _o.Mqtt.Password;
        try { return File.ReadAllText(file).Trim(); }
        catch (Exception ex)
        {
            Log.Warn($"[mqtt] cannot read password file '{file}': {ex.GetBaseException().Message}");
            return _o.Mqtt.Password;
        }
    }

    private static string ExpandHome(string path)
    {
        var p = path.Trim();
        if (p.StartsWith("~/") || p == "~")
            p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                             p.Length > 2 ? p[2..] : "");
        return p;
    }
}

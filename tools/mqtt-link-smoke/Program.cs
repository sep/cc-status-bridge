// Smoke test for MqttLink (wire v1.5): against a real instance-bundle broker
// (tools/broker, started by run.sh), run a device stand-in on the device
// credentials and the bridge's MqttLink on the bridge credentials, then:
//
//   1. ping -> pong through the broker (h2d -> stand-in -> d2h);
//   2. presence with a NEW boot_id  -> the link must cycle itself closed;
//   3. reopen -> ping -> pong again (the monitor's resync path).
//
// Exit 0 on success. args: host port bridgeUser bridgePass caFile device devUser devPass
using System.Text;
using System.Text.Json.Nodes;
using ClaudeStatusBridge;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;

if (args.Length != 8) { Console.WriteLine("args: host port bridgeUser bridgePass caFile device devUser devPass"); return 2; }
var (host, port) = (args[0], int.Parse(args[1]));
var (brUser, brPass, caFile, device, devUser, devPass) = (args[2], args[3], args[4], args[5], args[6], args[7]);

// ---------------------------------------------------------------- device stand-in
var standIn = new MqttFactory().CreateMqttClient();
standIn.ApplicationMessageReceivedAsync += async e =>
{
    var text = Encoding.UTF8.GetString(e.ApplicationMessage.PayloadSegment);
    Console.WriteLine($"  [dev] <- {e.ApplicationMessage.Topic}: {text}");
    JsonNode? doc = null;
    try { doc = JsonNode.Parse(text); } catch { }
    if (doc?["type"]?.GetValue<string>() != "ping") return;
    var suffix = e.ApplicationMessage.Topic.Split('/')[^1];
    var pong = $"{{\"type\":\"pong\",\"seq\":{doc["seq"]?.GetValue<long>() ?? 0},\"panel_count\":1,\"first_id\":1,\"clients\":{{}},\"mqtt\":{{\"state\":\"connected\",\"clients\":1}},\"uptime_ms\":1}}";
    await standIn.PublishAsync(new MqttApplicationMessageBuilder()
        .WithTopic($"csb/{device}/d2h/{suffix}").WithPayload(pong)
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
};

var caPem = File.ReadAllText(caFile);
MqttClientOptions DevOptions() => new MqttClientOptionsBuilder()
    .WithTcpServer(host, port)
    .WithCredentials(devUser, devPass)
    .WithClientId(devUser)
    .WithTlsOptions(t => t.UseTls().WithCertificateValidationHandler(e =>
    {
        // The stand-in trusts the instance CA the lazy way; MqttLink itself
        // does the real chain validation under test.
        var ca = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(caPem);
        using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
        chain.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
        return e.Certificate is not null &&
               chain.Build(System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(e.Certificate.GetRawCertData()));
    }))
    .Build();

await standIn.ConnectAsync(DevOptions());
await standIn.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
    .WithTopicFilter($"csb/{device}/h2d/+", MqttQualityOfServiceLevel.AtLeastOnce).Build());

async Task Presence(string bootId) =>
    await standIn.PublishAsync(new MqttApplicationMessageBuilder()
        .WithTopic($"csb/{device}/presence")
        .WithPayload($"{{\"type\":\"presence\",\"online\":true,\"boot_id\":\"{bootId}\",\"uptime_ms\":1}}")
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
        .WithRetainFlag()
        .Build());
await Presence("boot-aaaa");
Console.WriteLine("[dev] stand-in connected, subscribed, presence boot-aaaa retained");

// ---------------------------------------------------------------- link under test
var o = new BridgeOptions
{
    Transport = "mqtt",
    Mqtt = new MqttOptions
    {
        Host = host, Port = port, Username = brUser, Password = brPass,
        CaFile = caFile, DeviceId = device,
    },
};
using var link = new MqttLink(o);
Console.WriteLine($"link: {link.Describe}");

var pongs = 0;
var gotPong = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
link.LineReceived += doc =>
{
    Console.WriteLine($"  <- {doc.ToJsonString()}");
    if (doc["type"]?.GetValue<string>() == "pong") { pongs++; gotPong.TrySetResult(true); }
};

async Task<bool> OpenWithin(TimeSpan budget)
{
    var deadline = DateTime.UtcNow + budget;
    while (DateTime.UtcNow < deadline)
    {
        if (link.IsDeviceAvailable() && link.TryOpen()) return true;
        await Task.Delay(500);
    }
    return link.IsOpen;
}

async Task<bool> PingPong()
{
    gotPong = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    for (var seq = 1; seq <= 3 && !gotPong.Task.IsCompleted; seq++)
    {
        var ok = link.WriteLine($"{{\"type\":\"ping\",\"seq\":{seq}}}");
        Console.WriteLine($"  -> ping {seq} written={ok}");
        await Task.WhenAny(gotPong.Task, Task.Delay(2000));
    }
    return gotPong.Task.IsCompleted;
}

// 1. open + ping/pong
if (!await OpenWithin(TimeSpan.FromSeconds(15))) { Console.WriteLine("FAIL: link never opened"); return 1; }
Console.WriteLine("link open");
if (!await PingPong()) { Console.WriteLine("FAIL: no pong through the broker"); return 1; }
Console.WriteLine("PASS: pong received through the MQTT link");

// 2. a new boot_id must cycle the link closed (resync trigger)
await Presence("boot-bbbb");
var closeDeadline = DateTime.UtcNow.AddSeconds(10);
while (link.IsOpen && DateTime.UtcNow < closeDeadline) await Task.Delay(200);
if (link.IsOpen) { Console.WriteLine("FAIL: link did not cycle on a new boot_id"); return 1; }
Console.WriteLine("PASS: link cycled itself on the device's new boot_id");

// 3. the monitor's reopen path works and traffic resumes
if (!await OpenWithin(TimeSpan.FromSeconds(15))) { Console.WriteLine("FAIL: link did not reopen"); return 1; }
if (!await PingPong()) { Console.WriteLine("FAIL: no pong after the reopen"); return 1; }
Console.WriteLine($"PASS: reopened and ponged again ({pongs} pongs total)");

await standIn.DisconnectAsync();
Console.WriteLine("ALL PASS");
return 0;

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using MQTTnet;
using MQTTnet.Client;

namespace ClaudeStatusBridge.RemoteSetup;

/// <summary>
/// The wizard's post-deploy checks, done with the same MQTTnet client the
/// MqttLink transport uses: prove TLS against the instance CA, prove the
/// bridge credentials, prove anonymous is refused, and finally wait for
/// the display's retained presence message — the end-to-end "it works"
/// signal across the network partition.
/// </summary>
internal static class BrokerProbe
{
    public static async Task<(bool ok, string detail)> VerifyAsync(
        string host, int port, string caPem, string username, string password,
        string deviceId, CancellationToken ct)
    {
        using var ca = X509Certificate2.CreateFromPem(caPem);

        // 1. TLS + credentials + ACL'd subscribe.
        using (var client = new MqttFactory().CreateMqttClient())
        {
            try
            {
                await client.ConnectAsync(Options(host, port, ca)
                    .WithCredentials(username, password)
                    .WithClientId($"{username}-setup")
                    .Build(), ct);
                var sub = await client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                    .WithTopicFilter($"csb/{deviceId}/presence")
                    .Build(), ct);
                await client.DisconnectAsync(cancellationToken: ct);
            }
            catch (Exception ex)
            {
                return (false, $"connect as {username} failed: {ex.GetBaseException().Message}");
            }
        }

        // 2. Anonymous must be refused — proves the password file is live.
        using (var client = new MqttFactory().CreateMqttClient())
        {
            try
            {
                await client.ConnectAsync(Options(host, port, ca)
                    .WithClientId("csb-anon-probe")
                    .Build(), ct);
                await client.DisconnectAsync(cancellationToken: ct);
                return (false, "broker accepted an anonymous connection — config not applied?");
            }
            catch (OperationCanceledException) { throw; }
            catch { /* refused: exactly what we want */ }
        }

        return (true, "TLS, credentials, and anonymous-refusal all check out");
    }

    /// <summary>
    /// Wait for the device's presence message (retained, so an
    /// already-online display answers instantly).
    /// </summary>
    public static async Task<(bool ok, string detail)> WaitForPresenceAsync(
        string host, int port, string caPem, string username, string password,
        string deviceId, TimeSpan timeout, CancellationToken ct)
    {
        using var ca = X509Certificate2.CreateFromPem(caPem);
        using var client = new MqttFactory().CreateMqttClient();
        var online = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        client.ApplicationMessageReceivedAsync += e =>
        {
            try
            {
                var json = Encoding.UTF8.GetString(e.ApplicationMessage.PayloadSegment);
                var doc = JsonNode.Parse(json);
                if (doc?["online"]?.GetValue<bool>() == true)
                    online.TrySetResult(doc["boot_id"]?.GetValue<string>() ?? "?");
            }
            catch { }
            return Task.CompletedTask;
        };

        try
        {
            await client.ConnectAsync(Options(host, port, ca)
                .WithCredentials(username, password)
                .WithClientId($"{username}-wait")
                .Build(), ct);
            await client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter($"csb/{deviceId}/presence")
                .Build(), ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                var bootId = await online.Task.WaitAsync(timeoutCts.Token);
                return (true, $"display is online (boot {bootId})");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (false, "no presence message yet");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, $"broker connection failed: {ex.GetBaseException().Message}");
        }
        finally
        {
            try { await client.DisconnectAsync(); } catch { }
        }
    }

    private static MqttClientOptionsBuilder Options(string host, int port, X509Certificate2 ca) =>
        new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithCleanSession()
            .WithTimeout(TimeSpan.FromSeconds(10))
            .WithTlsOptions(tls => tls
                .UseTls()
                .WithCertificateValidationHandler(e => Validate(e, ca)));

    // Same custom-root chain check as MqttLink.ValidateBrokerCertificate.
    private static bool Validate(MqttClientCertificateValidationEventArgs e, X509Certificate2 ca)
    {
        const SslPolicyErrors fatal = SslPolicyErrors.RemoteCertificateNameMismatch
                                    | SslPolicyErrors.RemoteCertificateNotAvailable;
        if ((e.SslPolicyErrors & fatal) != 0 || e.Certificate is null) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        using var leaf = X509CertificateLoader.LoadCertificate(e.Certificate.GetRawCertData());
        return chain.Build(leaf)
            && chain.ChainElements[^1].Certificate.Thumbprint == ca.Thumbprint;
    }
}

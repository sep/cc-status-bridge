using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace ClaudeStatusBridge.RemoteSetup;

/// <summary>
/// C# port of tools/broker/gen.sh: generates a complete broker instance
/// bundle (EC P-256 CA + server cert, per-client credentials, mosquitto
/// config/ACL, compose file, device provision line, bridge settings
/// fragment) under ~/.llm-status-bridge/instances/&lt;name&gt;/. The remote
/// setup wizard is the interactive consumer; gen.sh remains the
/// scriptable path. Keep the emitted file shapes in sync with
/// tools/broker/templates/ (MAINTENANCE.md).
/// </summary>
internal static class BrokerBundle
{
    public sealed record Result(
        string Dir,
        string CaPem,
        string CaCrtPath,
        string DeviceNdjsonPath,
        string BrokerHost,
        int Port,
        string DeviceId,
        string DeviceUser,
        string DevicePassword,
        string BridgeUser,
        string BridgePassword);

    public static string InstancesDir =>
        Path.Combine(ConfigPaths.Dir, "instances");

    /// <summary>a-z 0-9 '-' , 1..32, no edge hyphens — FIRMWARE.md §8 v1.5.</summary>
    public static string Slug(string raw)
    {
        var sb = new StringBuilder();
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (ch is ' ' or '-' or '_' or '.') sb.Append('-');
        }
        var s = sb.ToString().Trim('-');
        while (s.Contains("--")) s = s.Replace("--", "-");
        if (s.Length > 32) s = s[..32].Trim('-');
        return s.Length == 0 ? "display" : s;
    }

    public static Result Generate(
        string name, string brokerHost, int port,
        string deviceId, string bridgeId,
        string wifiSsid, string wifiPsk)
    {
        var dir = Path.Combine(InstancesDir, name);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        var certs = Path.Combine(dir, "certs");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(certs);
        Directory.CreateDirectory(outDir);
        Tighten(dir, isDir: true);

        // ----------------------------------------------------------- certs
        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        var notAfter = notBefore.AddYears(10);

        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caReq = new CertificateRequest(
            $"CN=csb-{name} CA", caKey, HashAlgorithmName.SHA256);
        caReq.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(true, true, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        caReq.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));
        using var caCert = caReq.CreateSelfSigned(notBefore, notAfter);
        var caPem = caCert.ExportCertificatePem() + "\n";

        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var serverReq = new CertificateRequest(
            $"CN={brokerHost}", serverKey, HashAlgorithmName.SHA256);
        serverReq.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, false));
        serverReq.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature, true));
        serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") /* serverAuth */ }, false));
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(brokerHost, out var ip)) san.AddIpAddress(ip);
        else san.AddDnsName(brokerHost);
        serverReq.CertificateExtensions.Add(san.Build());
        var serial = RandomNumberGenerator.GetBytes(12);
        using var serverCert = serverReq.Create(caCert, notBefore, notAfter, serial);

        File.WriteAllText(Path.Combine(certs, "ca.crt"), caPem);
        WriteSecret(Path.Combine(certs, "ca.key"), caKey.ExportPkcs8PrivateKeyPem() + "\n");
        File.WriteAllText(Path.Combine(certs, "server.crt"), serverCert.ExportCertificatePem() + "\n");
        WriteSecret(Path.Combine(certs, "server.key"), serverKey.ExportPkcs8PrivateKeyPem() + "\n");

        // ----------------------------------------------------- credentials
        var deviceUser = $"dev-{deviceId}";
        var devicePass = NewPassword();
        var bridgeUser = $"br-{bridgeId}";
        var bridgePass = NewPassword();

        WriteSecret(Path.Combine(dir, "passwd.plain"),
            $"{deviceUser}:{devicePass}\n{bridgeUser}:{bridgePass}\n");

        var acl = new StringBuilder();
        acl.Append($"user {deviceUser}\n");
        acl.Append($"topic read csb/{deviceId}/h2d/+\n");
        acl.Append($"topic write csb/{deviceId}/d2h/+\n");
        acl.Append($"topic write csb/{deviceId}/presence\n\n");
        acl.Append($"user {bridgeUser}\n");
        acl.Append($"topic write csb/{deviceId}/h2d/{bridgeUser}\n");
        acl.Append($"topic read csb/{deviceId}/d2h/{bridgeUser}\n");
        acl.Append($"topic read csb/{deviceId}/presence\n\n");
        File.WriteAllText(Path.Combine(dir, "acl"), acl.ToString());

        WriteSecret(Path.Combine(outDir, "creds.txt"),
            $"device {deviceId}  user {deviceUser}  pass {devicePass}\n"
          + $"bridge {bridgeId}  user {bridgeUser}  pass {bridgePass}\n");

        // ---------------------------------------------------- static files
        File.WriteAllText(Path.Combine(dir, "mosquitto.conf"), MosquittoConf(port));
        File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), ComposeYml(port));
        // No exec bit needed: the compose file runs it via /bin/sh, which
        // also keeps bundles generated on Windows deployable.
        File.WriteAllText(Path.Combine(dir, "entrypoint.sh"), EntrypointSh());

        // -------------------------------------------------- client configs
        var provision = new JsonObject
        {
            ["type"] = "provision",
            ["wifi"] = new JsonObject
            {
                ["ssid"] = wifiSsid.Length > 0 ? wifiSsid : "YOUR_WIFI_SSID",
                ["psk"] = wifiPsk.Length > 0 ? wifiPsk : "YOUR_WIFI_PSK",
            },
            ["mqtt"] = new JsonObject
            {
                ["host"] = brokerHost,
                ["port"] = port,
                ["user"] = deviceUser,
                ["pass"] = devicePass,
                ["device"] = deviceId,
                ["ca"] = caPem,
                ["enabled"] = true,
            },
        };
        var ndjsonPath = Path.Combine(outDir, $"device-{deviceId}.ndjson");
        WriteSecret(ndjsonPath, provision.ToJsonString() + "\n");

        var caCrtPath = Path.Combine(outDir, $"bridge-{bridgeId}.ca.crt");
        File.WriteAllText(caCrtPath, caPem);
        var fragment = new JsonObject
        {
            ["Bridge"] = new JsonObject
            {
                ["Transport"] = "mqtt",
                ["Mqtt"] = new JsonObject
                {
                    ["Host"] = brokerHost, ["Port"] = port,
                    ["Username"] = bridgeUser, ["Password"] = bridgePass,
                    ["CaFile"] = caCrtPath, ["DeviceId"] = deviceId,
                },
            },
        };
        WriteSecret(Path.Combine(outDir, $"bridge-{bridgeId}.appsettings.json"),
            fragment.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");

        return new Result(dir, caPem, caCrtPath, ndjsonPath, brokerHost, port,
            deviceId, deviceUser, devicePass, bridgeUser, bridgePass);
    }

    private static string NewPassword() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

    private static void WriteSecret(string path, string content)
    {
        File.WriteAllText(path, content);
        Tighten(path, isDir: false);
    }

    private static void Tighten(string path, bool isDir)
    {
        if (OperatingSystem.IsWindows()) return;  // per-user profile ACLs suffice
        File.SetUnixFileMode(path, isDir
            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    // Mirrors tools/broker/templates/mosquitto.conf.
    private static string MosquittoConf(int port) => $"""
        # claude-status instance broker (wire v1.5). Generated by the bridge's
        # remote setup wizard; entrypoint.sh copies this (and the hashed
        # passwd) to /mosquitto/config_rt.
        per_listener_settings false

        persistence true
        persistence_location /mosquitto/data/
        log_dest stdout
        log_type error
        log_type warning
        log_type notice

        allow_anonymous false
        password_file /mosquitto/config_rt/passwd
        acl_file /mosquitto/config_rt/acl

        listener {port} 0.0.0.0
        certfile /mosquitto/config_rt/server.crt
        keyfile /mosquitto/config_rt/server.key
        tls_version tlsv1.2

        """;

    // Mirrors tools/broker/templates/docker-compose.yml.
    private static string ComposeYml(int port) => $"""
        # claude-status instance broker (bridge remote setup wizard). The bundle
        # directory this file sits in is mounted read-only; entrypoint.sh
        # prepares a runtime config inside the container. Image pin: see
        # MAINTENANCE.md "eclipse-mosquitto".
        services:
          mosquitto:
            image: eclipse-mosquitto:2.0.22
            restart: unless-stopped
            ports:
              - "{port}:{port}"
            volumes:
              - .:/bundle:ro
              - mosquitto-data:/mosquitto/data
            entrypoint: ["/bin/sh", "/bundle/entrypoint.sh"]

        volumes:
          mosquitto-data:

        """;

    // Mirrors tools/broker/templates/entrypoint.sh.
    private static string EntrypointSh() => """
        #!/bin/sh
        # Boot a stock eclipse-mosquitto container from a read-only instance bundle
        # mounted at /bundle (bridge remote setup wizard). The plaintext passwd is
        # hashed into a runtime copy here, so the image carries no secrets and
        # rotation is "replace the bundle, restart the container".
        set -eu

        CFG=/mosquitto/config_rt
        mkdir -p "$CFG"
        cp /bundle/mosquitto.conf /bundle/acl "$CFG/"
        cp /bundle/certs/server.crt /bundle/certs/server.key "$CFG/"
        cp /bundle/passwd.plain "$CFG/passwd"
        chmod 600 "$CFG/passwd" "$CFG/server.key"
        mosquitto_passwd -U "$CFG/passwd"
        chown -R mosquitto:mosquitto "$CFG" /mosquitto/data

        exec mosquitto -c "$CFG/mosquitto.conf"

        """;
}

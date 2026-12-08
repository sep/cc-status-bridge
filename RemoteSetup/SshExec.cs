using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;

namespace ClaudeStatusBridge.RemoteSetup;

/// <summary>
/// Runs commands on the user's broker host over their own ssh client —
/// same philosophy as SshTunnelLink: ~/.ssh/config and the agent apply,
/// BatchMode so nothing ever prompts inside the GUI. Deploys an instance
/// bundle as a tar.gz streamed over stdin (no rsync dependency; macOS
/// openrsync has already burned us once).
/// </summary>
internal static class SshExec
{
    public sealed record SshTarget(string Destination, int Port, string IdentityFile)
    {
        public override string ToString() =>
            Port == 22 ? Destination : $"{Destination} (port {Port})";
    }

    public sealed record ExecResult(int ExitCode, string Stdout, string Stderr)
    {
        public bool Ok => ExitCode == 0;
        public string FirstError =>
            Stderr.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim()
            ?? $"exit code {ExitCode}";
    }

    public static async Task<ExecResult> RunAsync(
        SshTarget target, string command, TimeSpan timeout, byte[]? stdin = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ssh",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("ConnectTimeout=10");
        if (target.Port != 22)
        {
            psi.ArgumentList.Add("-p"); psi.ArgumentList.Add(target.Port.ToString());
        }
        var identity = ExpandHome(target.IdentityFile);
        if (identity.Length > 0)
        {
            psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(identity);
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("IdentitiesOnly=yes");
        }
        psi.ArgumentList.Add(target.Destination);
        psi.ArgumentList.Add(command);

        using var proc = new Process { StartInfo = psi };
        try { proc.Start(); }
        catch (Exception ex)
        {
            return new ExecResult(127, "", $"could not run ssh: {ex.Message}");
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        try
        {
            if (stdin is not null)
                await proc.StandardInput.BaseStream.WriteAsync(stdin);
            proc.StandardInput.Close();
        }
        catch { /* remote may have exited early; the exit code tells the story */ }

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return new ExecResult(124, await stdoutTask, "timed out");
        }
        return new ExecResult(proc.ExitCode, await stdoutTask, await stderrTask);
    }

    /// <summary>
    /// Ship a directory to the host as tar.gz over stdin and unpack it at
    /// remoteDir (created if missing; contents replaced, not merged-over —
    /// stale files from an earlier bundle generation are removed first).
    /// The bundle's out/ subdirectory (client credentials, provision lines)
    /// never leaves this machine, same as tools/broker/deploy.sh.
    /// </summary>
    public static async Task<ExecResult> DeployDirectoryAsync(
        SshTarget target, string localDir, string remoteDir, TimeSpan timeout)
    {
        byte[] payload;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
            {
                var root = Path.GetFullPath(localDir);
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                    if (rel == "out" || rel.StartsWith("out/")) continue;
                    tar.WriteEntry(file, rel);
                }
            }
            payload = ms.ToArray();
        }
        // remoteDir comes from our own code (slug-based), so single-quote
        // wrapping is enough.
        var cmd = $"mkdir -p '{remoteDir}' && find '{remoteDir}' -mindepth 1 -maxdepth 1 "
                + $"! -name out -exec rm -rf {{}} + && tar xzf - -C '{remoteDir}' "
                + $"&& chmod -R u+rwX,go-rwx '{remoteDir}'";
        return await RunAsync(target, cmd, timeout, payload);
    }

    public static string ExpandHome(string path)
    {
        var p = (path ?? "").Trim();
        if (p.StartsWith("~/") || p == "~")
            p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                             p.Length > 2 ? p[2..] : "");
        return p;
    }
}

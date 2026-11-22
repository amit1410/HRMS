using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HRMSBackupPublisher;

public sealed record WindowsMySqlProvisioningOptions(
    string InstanceId, string Host, int Port, string Database, string OwnerId, string DataDirectory,
    string BaseDirectory, string MysqldPath, string MysqlPath, string MysqlAdminPath,
    string LiveServerUuid, string LiveDataDirectory);

/// <summary>
/// Provisions and owns a direct mysqld.exe process in a new disposable datadir.
/// It never uses ServiceController, sc.exe, the MySQL80 service, or a live datadir.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsMySqlIsolatedInstanceProvisioner
{
    private const string MarkerName = ".hrms-isolated-owner.json";
    private readonly WindowsMySqlProvisioningOptions options;

    public WindowsMySqlIsolatedInstanceProvisioner(WindowsMySqlProvisioningOptions options)
    {
        this.options = options;
        ValidateOptions(options, requireNewDatadir: false);
    }

    public static void ValidateOptions(WindowsMySqlProvisioningOptions value, bool requireNewDatadir)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The isolated MySQL adapter requires Windows.");
        if (string.IsNullOrWhiteSpace(value.InstanceId) || value.InstanceId.Equals("MySQL80", StringComparison.OrdinalIgnoreCase) || value.InstanceId.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_'))) throw new ArgumentException("Instance identity is invalid or production-like.");
        if (!System.Net.IPAddress.TryParse(value.Host, out var host) || !System.Net.IPAddress.IsLoopback(host)) throw new ArgumentException("Isolated host must be a literal loopback address.");
        if (value.Port is < 34060 or > 34999 || value.Port == 3306) throw new ArgumentException("Isolated port is outside the approved disposable range.");
        if (!value.Database.StartsWith("hrms_restore_", StringComparison.OrdinalIgnoreCase) || value.Database.Equals("hrms_web1", StringComparison.OrdinalIgnoreCase) || value.Database.Equals("hrms_catalog", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Database is not an explicitly disposable name.");
        if (string.IsNullOrWhiteSpace(value.OwnerId) || string.IsNullOrWhiteSpace(value.LiveServerUuid) || string.IsNullOrWhiteSpace(value.LiveDataDirectory)) throw new ArgumentException("Owner and live identity fields are required.");
        var data = Path.GetFullPath(value.DataDirectory); var live = Path.GetFullPath(value.LiveDataDirectory);
        if (data.Equals(live, StringComparison.OrdinalIgnoreCase) || data.Contains("MySQL Server 8.0\\Data", StringComparison.OrdinalIgnoreCase) || data.Contains("hrms_web1", StringComparison.OrdinalIgnoreCase) || (Directory.Exists(data) && (new DirectoryInfo(data).Attributes & FileAttributes.ReparsePoint) != 0)) throw new ArgumentException("Datadir is production-like, live, or reparse-linked.");
        if (requireNewDatadir && Directory.Exists(data)) throw new IOException("Disposable datadir already exists; refusing reuse or overwrite.");
        foreach (var executable in new[] { value.MysqldPath, value.MysqlPath, value.MysqlAdminPath }) if (!Path.IsPathRooted(executable) || !File.Exists(executable)) throw new FileNotFoundException("Required MySQL executable is unavailable.", executable);
        if (!Path.GetFileName(value.MysqldPath).Equals("mysqld.exe", StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(value.MysqlPath).Equals("mysql.exe", StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(value.MysqlAdminPath).Equals("mysqladmin.exe", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Unexpected MySQL executable path.");
    }

    public async Task<WindowsMySqlIsolatedTarget> ProvisionAsync(CancellationToken cancellationToken = default)
    {
        ValidateOptions(options, requireNewDatadir: true);
        var data = Path.GetFullPath(options.DataDirectory); var parent = Directory.GetParent(data)?.FullName ?? throw new InvalidOperationException("Datadir parent is required.");
        if (!Directory.Exists(parent) || (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Datadir parent must exist and cannot be reparse-linked.");
        Directory.CreateDirectory(data); WindowsAcl.ProtectDirectory(data);
        var markerPath = Path.Combine(data, MarkerName); var marker = JsonSerializer.Serialize(new { options.InstanceId, options.OwnerId, options.Database, options.Port, CreatedUtc = DateTimeOffset.UtcNow });
        await File.WriteAllTextAsync(markerPath, marker, Encoding.UTF8, cancellationToken); WindowsAcl.ProtectFile(markerPath);
        var configPath = Path.Combine(data, "isolated.my.ini");
        await File.WriteAllTextAsync(configPath, $"[mysqld]{Environment.NewLine}datadir={data}{Environment.NewLine}port={options.Port}{Environment.NewLine}bind-address={options.Host}{Environment.NewLine}event-scheduler=OFF{Environment.NewLine}skip-name-resolve{Environment.NewLine}skip-log-bin{Environment.NewLine}", Encoding.UTF8, cancellationToken); WindowsAcl.ProtectFile(configPath);
        Process? server = null;
        try
        {
            await RunAsync(options.MysqldPath, new[] { "--initialize-insecure", "--datadir=" + data, "--basedir=" + options.BaseDirectory, "--log-error=" + Path.Combine(data, "initialize.err") }, null, cancellationToken);
            server = StartOwnedProcess(options.MysqldPath, new[] { "--defaults-file=" + configPath, "--console" });
            _ = server.StandardOutput.ReadToEndAsync(); _ = server.StandardError.ReadToEndAsync();
            var target = new WindowsMySqlIsolatedTarget(options, data, markerPath, configPath, server);
            await target.WaitUntilReadyAsync(cancellationToken);
            await target.CreateDedicatedCredentialAsync(cancellationToken);
            return target;
        }
        catch { await CleanupOwnedDatadirAsync(data, markerPath, server, options.InstanceId, options.OwnerId, options.Database, options.Port); throw; }
    }

    internal static async Task CleanupOwnedDatadirAsync(string data, string markerPath, Process? process, string instanceId, string ownerId, string database, int port)
    {
        if (process is not null && !process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        if (process is not null) process.Dispose();
        if (!File.Exists(markerPath)) throw new InvalidOperationException("Cleanup ownership marker is missing; refusing deletion.");
        var marker = JsonSerializer.Deserialize<OwnerMarker>(await File.ReadAllTextAsync(markerPath)) ?? throw new InvalidOperationException("Cleanup ownership marker is invalid; refusing deletion.");
        if (marker.InstanceId != instanceId || marker.OwnerId != ownerId || marker.Database != database || marker.Port != port) throw new InvalidOperationException("Cleanup ownership marker does not match the requested disposable instance.");
        Directory.Delete(data, true);
    }

    private sealed record OwnerMarker(string InstanceId, string OwnerId, string Database, int Port, DateTimeOffset CreatedUtc);

    private static Process StartOwnedProcess(string executable, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo { FileName = executable, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("Isolated MySQL process did not start.");
    }

    internal static async Task<int> RunAsync(string executable, IEnumerable<string> arguments, string? standardInput, CancellationToken cancellationToken)
    {
        using var process = StartOwnedProcess(executable, arguments); var error = process.StandardError.ReadToEndAsync();
        if (standardInput is not null) { await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken); process.StandardInput.Close(); }
        await process.WaitForExitAsync(cancellationToken); await error; if (process.ExitCode != 0) throw new InvalidOperationException("Isolated MySQL utility failed."); return process.ExitCode;
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsMySqlIsolatedTarget : IIsolatedMySqlRestoreTarget
{
    private const string CredentialFileName = "restore-client.cnf";
    private readonly WindowsMySqlProvisioningOptions options; private readonly string data; private readonly string marker; private readonly string config; private Process server; private Process? import; private string? credentialFile; private string? username;
    internal WindowsMySqlIsolatedTarget(WindowsMySqlProvisioningOptions options, string data, string marker, string config, Process server) => (this.options, this.data, this.marker, this.config, this.server) = (options, data, marker, config, server);

    internal async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 60; attempt++) { cancellationToken.ThrowIfCancellationRequested(); if (server.HasExited) throw new InvalidOperationException("Isolated MySQL exited before readiness."); try { await WindowsMySqlIsolatedInstanceProvisioner.RunAsync(options.MysqlAdminPath, new[] { "--no-defaults", "--protocol=TCP", "--host=" + options.Host, "--port=" + options.Port, "--user=root", "ping" }, null, cancellationToken); return; } catch { await Task.Delay(250, cancellationToken); } }
        throw new TimeoutException("Isolated MySQL readiness timed out.");
    }

    internal async Task CreateDedicatedCredentialAsync(CancellationToken cancellationToken)
    {
        username = "hrms_restore_" + options.InstanceId.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant()[..Math.Min(24, options.InstanceId.Length)]; var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace("+", "A", StringComparison.Ordinal).Replace("/", "B", StringComparison.Ordinal).Replace("=", "C", StringComparison.Ordinal); var escapedPassword = password.Replace("'", "''", StringComparison.Ordinal); var sql = $"CREATE DATABASE IF NOT EXISTS `{options.Database}`; CREATE USER '{username}'@'127.0.0.1' IDENTIFIED BY '{escapedPassword}'; GRANT ALL PRIVILEGES ON `{options.Database}`.* TO '{username}'@'127.0.0.1';";
        await WindowsMySqlIsolatedInstanceProvisioner.RunAsync(options.MysqlPath, new[] { "--no-defaults", "--protocol=TCP", "--host=" + options.Host, "--port=" + options.Port, "--user=root" }, sql, cancellationToken);
        credentialFile = Path.Combine(data, CredentialFileName); var content = $"[client]{Environment.NewLine}protocol=TCP{Environment.NewLine}host={options.Host}{Environment.NewLine}port={options.Port}{Environment.NewLine}user={username}{Environment.NewLine}password={password}{Environment.NewLine}"; await File.WriteAllTextAsync(credentialFile, content, Encoding.UTF8, cancellationToken); WindowsAcl.ProtectFile(credentialFile); CryptographicOperations.ZeroMemory(Encoding.UTF8.GetBytes(password));
    }

    public async Task<IsolatedTargetIdentity> InspectAsync(CancellationToken cancellationToken) { var identity = await ReadIdentityAsync(cancellationToken); return new(options.InstanceId, options.Host, options.Port, options.Database, identity.ServerUuid, data, options.OwnerId, true, identity.EventSchedulerDisabled, true); }
    public Task<Stream> StartImportAsync(CancellationToken cancellationToken)
    {
        if (credentialFile is null) throw new InvalidOperationException("Dedicated isolated credential is unavailable."); var start = new ProcessStartInfo { FileName = options.MysqlPath, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true }; foreach (var arg in new[] { "--defaults-extra-file=" + credentialFile, "--database=" + options.Database, "--binary-mode" }) start.ArgumentList.Add(arg); import = Process.Start(start) ?? throw new InvalidOperationException("Isolated mysql restore process did not start."); return Task.FromResult<Stream>(import.StandardInput.BaseStream);
    }
    public async Task<int> CompleteImportAsync(CancellationToken cancellationToken) { if (import is null) throw new InvalidOperationException("Import was not started."); import.StandardInput.Close(); await import.WaitForExitAsync(cancellationToken); var exit = import.ExitCode; import.Dispose(); import = null; return exit; }
    public async Task AbortAndCleanupAsync(CancellationToken cancellationToken) { if (import is not null && !import.HasExited) import.Kill(entireProcessTree: true); if (import is not null) { try { await import.WaitForExitAsync(); } catch { } import.Dispose(); import = null; } await WindowsMySqlIsolatedInstanceProvisioner.CleanupOwnedDatadirAsync(data, marker, server, options.InstanceId, options.OwnerId, options.Database, options.Port); }
    private async Task<(string ServerUuid, bool EventSchedulerDisabled)> ReadIdentityAsync(CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo { FileName = options.MysqlPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true }; foreach (var arg in new[] { "--no-defaults", "--protocol=TCP", "--host=" + options.Host, "--port=" + options.Port, "--user=root", "--batch", "--skip-column-names", "--execute=SELECT @@server_uuid, @@event_scheduler" }) start.ArgumentList.Add(arg); using var process = Process.Start(start) ?? throw new InvalidOperationException("Isolated identity probe did not start."); var output = await process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync(cancellationToken); await error; if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output)) throw new InvalidOperationException("Isolated identity probe failed."); var fields = output.Trim().Split('\t'); if (fields.Length != 2 || string.IsNullOrWhiteSpace(fields[0])) throw new InvalidOperationException("Isolated identity probe was ambiguous."); return (fields[0], fields[1].Equals("OFF", StringComparison.OrdinalIgnoreCase));
    }
}

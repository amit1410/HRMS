using System.Diagnostics;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

namespace HRMSBackupPublisher;

public sealed record WindowsMySqlProvisioningOptions(
    string InstanceId, string Host, int Port, string Database, string OwnerId, string DataDirectory,
    string BaseDirectory, string MysqldPath, string MysqlPath, string MysqlAdminPath,
    string LiveServerUuid, string LiveDataDirectory, string? LoginFilePath = null);

/// <summary>
/// Provisions and owns a direct mysqld.exe process in a new disposable datadir.
/// It never uses ServiceController, sc.exe, the MySQL80 service, or a live datadir.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsMySqlIsolatedInstanceProvisioner
{
    private const string MarkerNamePrefix = ".hrms-isolated-owner-";
    private const int MaxMySqlIdentifierLength = 32;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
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
        if (data.Equals(live, StringComparison.OrdinalIgnoreCase) || data.Contains("MySQL Server 8.0\\Data", StringComparison.OrdinalIgnoreCase) || data.Contains("hrms_web1", StringComparison.OrdinalIgnoreCase) || IsUnder(data, live) || IsUnder(live, data) || (Directory.Exists(data) && (new DirectoryInfo(data).Attributes & FileAttributes.ReparsePoint) != 0)) throw new ArgumentException("Datadir is production-like, live, or reparse-linked.");
        if (requireNewDatadir && (Directory.Exists(data) || File.Exists(data))) throw new IOException("Disposable datadir already exists; refusing reuse or overwrite.");
        var baseDirectory = Path.GetFullPath(value.BaseDirectory); if (!Directory.Exists(baseDirectory) || (File.GetAttributes(baseDirectory) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("MySQL base directory is unavailable or reparse-linked.");
        foreach (var executable in new[] { value.MysqldPath, value.MysqlPath, value.MysqlAdminPath }) if (!Path.IsPathRooted(executable) || !File.Exists(executable) || !IsUnder(Path.GetFullPath(executable), baseDirectory) || (File.GetAttributes(executable) & FileAttributes.ReparsePoint) != 0) throw new FileNotFoundException("Required MySQL executable is unavailable or outside the approved base directory.", executable);
        if (!Path.GetFileName(value.MysqldPath).Equals("mysqld.exe", StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(value.MysqlPath).Equals("mysql.exe", StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(value.MysqlAdminPath).Equals("mysqladmin.exe", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Unexpected MySQL executable path.");
        if (!string.IsNullOrWhiteSpace(value.LoginFilePath) && (!IsUnder(Path.GetFullPath(value.LoginFilePath), data) || File.Exists(value.LoginFilePath) || Directory.Exists(value.LoginFilePath))) throw new ArgumentException("Login-path storage must be a new file under the disposable datadir.");
    }

    private static bool IsUnder(string child, string parent) => child.TrimEnd(Path.DirectorySeparatorChar).StartsWith(parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static string MarkerName(string instanceId) => MarkerNamePrefix + instanceId + ".json";

    internal static void EnsureEmptyDatadirForInitialization(string data)
    {
        if (!Directory.Exists(data) || (File.GetAttributes(data) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Disposable datadir must exist and be non-reparse immediately before initialization.");
        if (Directory.EnumerateFileSystemEntries(data).Any()) throw new InvalidOperationException("Disposable datadir must be empty immediately before MySQL initialization.");
    }

    public async Task<WindowsMySqlIsolatedTarget> ProvisionAsync(CancellationToken cancellationToken = default)
    {
        ValidateOptions(options, requireNewDatadir: true);
        var data = Path.GetFullPath(options.DataDirectory); var parent = Directory.GetParent(data)?.FullName ?? throw new InvalidOperationException("Datadir parent is required.");
        if (!Directory.Exists(parent) || (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Datadir parent must exist and cannot be reparse-linked.");
        EnsurePortFree(options.Port);
        var markerPath = Path.Combine(parent, MarkerName(options.InstanceId)); var marker = JsonSerializer.Serialize(new { options.InstanceId, options.OwnerId, options.Database, options.Port, CreatedUtc = DateTimeOffset.UtcNow });
        Process? server = null;
        try
        {
            await File.WriteAllTextAsync(markerPath, marker, Encoding.UTF8, cancellationToken); WindowsAcl.ProtectFile(markerPath);
            Directory.CreateDirectory(data); WindowsAcl.ProtectDirectory(data); EnsureEmptyDatadirForInitialization(data);
            var initializationLogPath = Path.Combine(parent, ".hrms-isolated-initialize-" + options.InstanceId + ".err");
            await RunAsync(options.MysqldPath, new[] { "--no-defaults", "--initialize-insecure", "--datadir=" + data, "--basedir=" + options.BaseDirectory, "--log-error=" + initializationLogPath, "--log-error-verbosity=3" }, null, cancellationToken, "initialize disposable datadir", initializationLogPath);
            var tls = await CreateTlsMaterialAsync(data, cancellationToken);
            var configPath = Path.Combine(data, "isolated.my.ini");
            await File.WriteAllBytesAsync(configPath, EncodeMySqlOptionFile(BuildServerConfiguration(data, options.Port, options.Host, tls.CaPath, tls.ServerCertificatePath, tls.ServerKeyPath)), cancellationToken); WindowsAcl.ProtectFile(configPath);
            EnsurePortFree(options.Port);
            var startupLogPath = Path.Combine(parent, ".hrms-isolated-startup-" + options.InstanceId + ".err");
            if (File.Exists(startupLogPath)) throw new IOException("Disposable startup diagnostic already exists; refusing overwrite.");
            server = StartOwnedProcess(options.MysqldPath, new[] { "--defaults-file=" + configPath, "--log-error=" + startupLogPath, "--log-error-verbosity=3", "--console" });
            var serverOutput = server.StandardOutput.ReadToEndAsync(); var serverError = server.StandardError.ReadToEndAsync();
            var target = new WindowsMySqlIsolatedTarget(options, data, markerPath, configPath, tls.CaPath, startupLogPath, server, serverOutput, serverError);
            await target.WaitUntilReadyAsync(cancellationToken);
            await target.CreateDedicatedCredentialAsync(cancellationToken);
            return target;
        }
        catch { await CleanupOwnedDatadirAsync(data, markerPath, server, options.InstanceId, options.OwnerId, options.Database, options.Port, options.MysqldPath); throw; }
    }

    internal static async Task CleanupOwnedDatadirAsync(string data, string markerPath, Process? process, string instanceId, string ownerId, string database, int port, string expectedExecutablePath, int deleteAttempts = 20, TimeSpan? deleteRetryDelay = null)
    {
        var dataFullPath = Path.GetFullPath(data); var parent = Directory.GetParent(dataFullPath)?.FullName ?? throw new InvalidOperationException("Cleanup datadir parent is missing; refusing deletion."); var expectedMarkerPath = Path.Combine(parent, MarkerName(instanceId)); if (!Path.GetFullPath(markerPath).Equals(expectedMarkerPath, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Cleanup ownership marker path is not the expected sibling marker; refusing deletion.");
        if (!File.Exists(markerPath)) throw new InvalidOperationException("Cleanup ownership marker is missing; refusing deletion.");
        var marker = JsonSerializer.Deserialize<OwnerMarker>(await File.ReadAllTextAsync(markerPath)) ?? throw new InvalidOperationException("Cleanup ownership marker is invalid; refusing deletion.");
        if (marker.InstanceId != instanceId || marker.OwnerId != ownerId || marker.Database != database || marker.Port != port) throw new InvalidOperationException("Cleanup ownership marker does not match the requested disposable instance.");
        if (process is not null && !process.HasExited)
        {
            string executable; try { executable = GetProcessImagePath(process); } catch (Exception ex) { throw new InvalidOperationException("Owned process identity could not be verified; refusing cleanup.", ex); }
            if (!Path.GetFullPath(executable).Equals(Path.GetFullPath(expectedExecutablePath), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Cleanup process identity does not match the owned mysqld executable.");
            process.Kill(entireProcessTree: true); await process.WaitForExitAsync();
        }
        if (process is not null) process.Dispose();
        await DeleteOwnedDatadirWithRetryAsync(data, deleteAttempts, deleteRetryDelay ?? TimeSpan.FromMilliseconds(250)); File.Delete(markerPath);
    }

    internal static async Task DeleteOwnedDatadirWithRetryAsync(string data, int attempts, TimeSpan retryDelay)
    {
        if (attempts < 1) throw new ArgumentOutOfRangeException(nameof(attempts));
        Exception? last = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (!Directory.Exists(data)) return;
            try { Directory.Delete(data, true); return; }
            catch (IOException ex) when (attempt + 1 < attempts) { last = ex; }
            catch (UnauthorizedAccessException ex) when (attempt + 1 < attempts) { last = ex; }
            await Task.Delay(retryDelay);
        }
        throw new IOException($"Owned disposable datadir could not be deleted after {attempts} attempts; a file may still be locked: {data}", last);
    }

    private sealed record OwnerMarker(string InstanceId, string OwnerId, string Database, int Port, DateTimeOffset CreatedUtc);

    internal static string GetProcessImagePath(Process process)
    {
        const uint queryLimitedInformation = 0x1000;
        var handle = OpenProcess(queryLimitedInformation, false, process.Id);
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "The owned process could not be opened for identity verification.");
        try
        {
            var buffer = new StringBuilder(1024); var length = buffer.Capacity;
            if (!QueryFullProcessImageName(handle, 0, buffer, ref length)) throw new Win32Exception(Marshal.GetLastWin32Error(), "The owned process image path could not be queried.");
            return buffer.ToString();
        }
        finally { CloseHandle(handle); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder imageName, ref int imageNameLength);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);

    private sealed record TlsMaterial(string CaPath, string ServerCertificatePath, string ServerKeyPath);

    private static async Task<TlsMaterial> CreateTlsMaterialAsync(string data, CancellationToken cancellationToken)
    {
        var caPath = Path.Combine(data, "test-ca.pem"); var serverCertificatePath = Path.Combine(data, "server-cert.pem"); var serverKeyPath = Path.Combine(data, "server-key.pem");
        using var caKey = RSA.Create(3072); var caRequest = new CertificateRequest("CN=HRMS disposable test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 1, true)); caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true)); using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(2));
        using var serverKey = RSA.Create(2048); var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); var names = new SubjectAlternativeNameBuilder(); names.AddDnsName("localhost"); names.AddIpAddress(IPAddress.Loopback); serverRequest.CertificateExtensions.Add(names.Build()); serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true)); using var server = serverRequest.Create(ca, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1), RandomNumberGenerator.GetBytes(16));
        await File.WriteAllTextAsync(caPath, ca.ExportCertificatePem(), Encoding.UTF8, cancellationToken); await File.WriteAllTextAsync(serverCertificatePath, server.ExportCertificatePem(), Encoding.UTF8, cancellationToken); await File.WriteAllTextAsync(serverKeyPath, serverKey.ExportPkcs8PrivateKeyPem(), Encoding.UTF8, cancellationToken); WindowsAcl.ProtectFile(caPath); WindowsAcl.ProtectFile(serverCertificatePath); WindowsAcl.ProtectFile(serverKeyPath); return new(caPath, serverCertificatePath, serverKeyPath);
    }

    private static Process StartOwnedProcess(string executable, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo { FileName = executable, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("Isolated MySQL process did not start.");
    }

    private static void EnsurePortFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port); listener.Start();
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException("The disposable loopback port is unavailable immediately before startup.", ex);
        }
    }

    internal static async Task<int> RunAsync(string executable, IEnumerable<string> arguments, string? standardInput, CancellationToken cancellationToken, string operation, string? diagnosticFilePath = null, TimeSpan? timeout = null)
    {
        var utility = Path.GetFileName(executable);
        Process process;
        try { process = StartOwnedProcess(executable, arguments); }
        catch (Exception ex) { throw new InvalidOperationException($"Isolated MySQL utility launch failed: utility={utility}; operation={operation}; details={SanitizeDiagnostic(ex.Message)}", ex); }
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        if (standardInput is not null) { await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken); process.StandardInput.Close(); }
        var wait = process.WaitForExitAsync(cancellationToken);
        var operationTimeout = timeout ?? TimeSpan.FromSeconds(30);
        if (await Task.WhenAny(wait, Task.Delay(operationTimeout)) != wait)
        {
            if (!await TerminateProcessAsync(process, TimeSpan.FromSeconds(2))) throw new TimeoutException($"Isolated MySQL utility timed out and did not terminate: utility={utility}; operation={operation}; timeout_seconds={operationTimeout.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}.");
            try { await Task.WhenAny(Task.WhenAll(output, error), Task.Delay(TimeSpan.FromSeconds(2))); } catch { }
            throw new TimeoutException($"Isolated MySQL utility timed out: utility={utility}; operation={operation}; timeout_seconds={operationTimeout.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}.");
        }
        await wait; var outputText = await output; var errorText = await error; var fileDiagnostic = string.Empty; if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(outputText) && string.IsNullOrWhiteSpace(errorText) && diagnosticFilePath is not null && File.Exists(diagnosticFilePath)) { try { fileDiagnostic = await File.ReadAllTextAsync(diagnosticFilePath, cancellationToken); } catch (Exception ex) { fileDiagnostic = "diagnostic_log_read_failed=" + ex.GetType().Name; } } if (process.ExitCode != 0) throw new InvalidOperationException($"Isolated MySQL utility failed: utility={utility}; operation={operation}; exit_code={process.ExitCode}; stderr={SanitizeDiagnostic(errorText)}; stdout={SanitizeDiagnostic(outputText)}; diagnostic_log={SanitizeDiagnostic(fileDiagnostic)}"); return process.ExitCode;
        }
    }

    private static async Task<bool> TerminateProcessAsync(Process process, TimeSpan timeout)
    {
        try
        {
            var kill = Task.Run(() => { if (!process.HasExited) process.Kill(entireProcessTree: true); });
            if (await Task.WhenAny(kill, Task.Delay(timeout)) != kill) return false;
            await kill;
            var exit = process.WaitForExitAsync();
            return await Task.WhenAny(exit, Task.Delay(timeout)) == exit;
        }
        catch
        {
            return false;
        }
    }

    internal static string SanitizeDiagnostic(string value)
    {
        var sanitized = Regex.Replace(value ?? string.Empty, @"(?i)\b(password|passwd|secret|token|private[-_ ]?key|credential)\b(\s*[:=]\s*|\s+)\S+", "$1=<redacted>");
        sanitized = sanitized.ReplaceLineEndings(" ").Trim();
        return sanitized.Length <= 1024 ? sanitized : sanitized[..1024] + "…";
    }
    internal static string FormatExceptionDiagnostic(Exception exception)
    {
        var builder = new StringBuilder();
        var current = exception;
        var depth = 0;
        while (current is not null && depth++ < 8)
        {
            if (builder.Length > 0) builder.Append(" inner=");
            var stage = current.Data["operation_stage"]?.ToString();
            if (!string.IsNullOrWhiteSpace(stage)) builder.Append("stage=").Append(SanitizeDiagnostic(stage)).Append("; ");
            builder.Append(current.GetType().Name).Append(": ").Append(SanitizeDiagnostic(current.Message));
            if (!string.IsNullOrWhiteSpace(current.StackTrace)) builder.Append("; stack=").Append(SanitizeDiagnostic(current.StackTrace));
            current = current.InnerException!;
        }
        return builder.ToString();
    }
    internal static string ToMySqlOptionFilePath(string path) => Path.GetFullPath(path).Replace('\\', '/');

    internal static string[] RootBootstrapArguments(string caPath, int port) => new[] { "--no-defaults", "--protocol=TCP", "--host=localhost", "--port=" + port, "--ssl-mode=VERIFY_IDENTITY", "--ssl-ca=" + caPath, "--user=root" };

    internal static string CreateDisposableIdentifier(string prefix, string instanceId)
    {
        if (string.IsNullOrWhiteSpace(prefix) || prefix.Length >= MaxMySqlIdentifierLength) throw new ArgumentException("Disposable identifier prefix is empty or too long.", nameof(prefix));
        if (string.IsNullOrWhiteSpace(instanceId)) throw new ArgumentException("Disposable instance ID is required.", nameof(instanceId));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instanceId))).ToLowerInvariant();
        return prefix + hash[..(MaxMySqlIdentifierLength - prefix.Length)];
    }

    internal static string CreateDisposableAccountName(string role, string instanceId) => role switch
    {
        "source" => CreateDisposableIdentifier("hrms_source_", instanceId),
        "restore" => CreateDisposableIdentifier("hrms_restore_", instanceId),
        _ => throw new ArgumentException("Unknown disposable account role.", nameof(role))
    };

    internal static string CreateDisposableLoginPath(string role, string instanceId) => role switch
    {
        "source" => CreateDisposableIdentifier("hrms-source-", instanceId),
        "restore" => CreateDisposableIdentifier("hrms-restore-", instanceId),
        _ => throw new ArgumentException("Unknown disposable login-path role.", nameof(role))
    };

    internal static string BuildProtectedClientOptionFile(string host, int port, string user, string password, string caPath) => $"[client]{Environment.NewLine}protocol=TCP{Environment.NewLine}host={host}{Environment.NewLine}port={port}{Environment.NewLine}user={user}{Environment.NewLine}password={password}{Environment.NewLine}ssl-mode=VERIFY_IDENTITY{Environment.NewLine}ssl-ca={ToMySqlOptionFilePath(caPath)}{Environment.NewLine}";

    internal static string[] BuildOptionFileConnectionArguments(string optionFile, string caPath, string database) => new[] { "--defaults-extra-file=" + optionFile, "--ssl-mode=VERIFY_IDENTITY", "--ssl-ca=" + caPath, "--database=" + database, "--binary-mode" };

    internal static string[] BuildOptionFileIdentityProbeArguments(string optionFile, string host, int port, string caPath) => new[] { "--defaults-extra-file=" + optionFile, "--protocol=TCP", "--host=" + host, "--port=" + port, "--ssl-mode=VERIFY_IDENTITY", "--ssl-ca=" + caPath, "--batch", "--skip-column-names", "--execute=SELECT @@server_uuid, @@event_scheduler" };

    internal static string BuildServerConfiguration(string data, int port, string host, string caPath, string certificatePath, string keyPath) => $"[mysqld]{Environment.NewLine}datadir={ToMySqlOptionFilePath(data)}{Environment.NewLine}port={port}{Environment.NewLine}bind-address={host}{Environment.NewLine}event-scheduler=OFF{Environment.NewLine}skip-log-bin{Environment.NewLine}require_secure_transport=ON{Environment.NewLine}ssl-ca={ToMySqlOptionFilePath(caPath)}{Environment.NewLine}ssl-cert={ToMySqlOptionFilePath(certificatePath)}{Environment.NewLine}ssl-key={ToMySqlOptionFilePath(keyPath)}{Environment.NewLine}";

    internal static byte[] EncodeMySqlOptionFile(string configuration) => Utf8NoBom.GetBytes(configuration);

    internal static string FormatStartupExitDiagnostic(int exitCode, string config, string stderr, string stdout, string log) => $"Isolated MySQL exited before readiness: utility=mysqld.exe; operation=start disposable server; exit_code={exitCode}; config={SanitizeDiagnostic(config)}; stderr={SanitizeDiagnostic(stderr)}; stdout={SanitizeDiagnostic(stdout)}; diagnostic_log={SanitizeDiagnostic(log)}";
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsMySqlIsolatedTarget : IIsolatedMySqlRestoreTarget
{
    private readonly WindowsMySqlProvisioningOptions options; private readonly string data; private readonly string marker; private readonly string config; private readonly string caPath; private readonly string startupLogPath; private readonly Task<string> serverOutput; private readonly Task<string> serverError; private Process server; private Process? import; private string? restoreCredentialFile;
    internal WindowsMySqlIsolatedTarget(WindowsMySqlProvisioningOptions options, string data, string marker, string config, string caPath, string startupLogPath, Process server, Task<string> serverOutput, Task<string> serverError) => (this.options, this.data, this.marker, this.config, this.caPath, this.startupLogPath, this.server, this.serverOutput, this.serverError) = (options, data, marker, config, caPath, startupLogPath, server, serverOutput, serverError);

    internal async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        Exception? lastFailure = null;
        for (var attempt = 0; attempt < 60; attempt++) { cancellationToken.ThrowIfCancellationRequested(); if (server.HasExited) throw await StartupExitExceptionAsync(); try { await WindowsMySqlIsolatedInstanceProvisioner.RunAsync(options.MysqlAdminPath, WindowsMySqlIsolatedInstanceProvisioner.RootBootstrapArguments(caPath, options.Port).Append("ping"), null, cancellationToken, "readiness ping via verified TLS loopback"); return; } catch (Exception ex) { lastFailure = ex; await Task.Delay(250, cancellationToken); } }
        throw new TimeoutException($"Isolated MySQL readiness timed out: utility=mysqladmin.exe; operation=readiness ping; last_failure={WindowsMySqlIsolatedInstanceProvisioner.SanitizeDiagnostic(lastFailure?.Message ?? "no diagnostic")}", lastFailure);
    }

    private async Task<InvalidOperationException> StartupExitExceptionAsync()
    {
        var stdout = await serverOutput; var stderr = await serverError; var log = string.Empty;
        if (File.Exists(startupLogPath)) { try { log = await File.ReadAllTextAsync(startupLogPath); } catch (Exception ex) { log = "startup_log_read_failed=" + ex.GetType().Name; } }
        return new InvalidOperationException(WindowsMySqlIsolatedInstanceProvisioner.FormatStartupExitDiagnostic(server.ExitCode, config, stderr, stdout, log));
    }

    internal async Task CreateDedicatedCredentialAsync(CancellationToken cancellationToken)
    {
        var sourceUser = WindowsMySqlIsolatedInstanceProvisioner.CreateDisposableAccountName("source", options.InstanceId); var restoreUser = WindowsMySqlIsolatedInstanceProvisioner.CreateDisposableAccountName("restore", options.InstanceId); var sourcePassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace("+", "A", StringComparison.Ordinal).Replace("/", "B", StringComparison.Ordinal).Replace("=", "C", StringComparison.Ordinal); var restorePassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace("+", "A", StringComparison.Ordinal).Replace("/", "B", StringComparison.Ordinal).Replace("=", "C", StringComparison.Ordinal); var sql = $"CREATE DATABASE IF NOT EXISTS `{options.Database}`; CREATE USER '{sourceUser}'@'127.0.0.1' IDENTIFIED BY '{sourcePassword}'; GRANT SELECT, SHOW VIEW, TRIGGER ON `{options.Database}`.* TO '{sourceUser}'@'127.0.0.1'; CREATE USER '{restoreUser}'@'127.0.0.1' IDENTIFIED BY '{restorePassword}'; GRANT SELECT, INSERT, UPDATE, DELETE, CREATE, ALTER, DROP, INDEX, REFERENCES, LOCK TABLES ON `{options.Database}`.* TO '{restoreUser}'@'127.0.0.1';";
        await WindowsMySqlIsolatedInstanceProvisioner.RunAsync(options.MysqlPath, WindowsMySqlIsolatedInstanceProvisioner.RootBootstrapArguments(caPath, options.Port), sql, cancellationToken, "create isolated database and credentials via verified TLS loopback");
        var sourceCredentialFile = Path.Combine(data, "source-client.cnf"); restoreCredentialFile = options.LoginFilePath ?? Path.Combine(data, "restore-client.cnf"); if (Path.GetFullPath(sourceCredentialFile).Equals(Path.GetFullPath(restoreCredentialFile), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Disposable source and restore credential files must be distinct."); await WriteProtectedCredentialFileAsync(sourceCredentialFile, WindowsMySqlIsolatedInstanceProvisioner.BuildProtectedClientOptionFile(options.Host, options.Port, sourceUser, sourcePassword, caPath), cancellationToken); await WriteProtectedCredentialFileAsync(restoreCredentialFile, WindowsMySqlIsolatedInstanceProvisioner.BuildProtectedClientOptionFile(options.Host, options.Port, restoreUser, restorePassword, caPath), cancellationToken); CryptographicOperations.ZeroMemory(Encoding.UTF8.GetBytes(sourcePassword)); CryptographicOperations.ZeroMemory(Encoding.UTF8.GetBytes(restorePassword));
    }

    private async Task WriteProtectedCredentialFileAsync(string path, string content, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path); if (!fullPath.StartsWith(Path.GetFullPath(data).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || File.Exists(fullPath) || Directory.Exists(fullPath)) throw new UnauthorizedAccessException("Disposable credential file path is outside the owned datadir or already exists.");
        var bytes = Encoding.UTF8.GetBytes(content); try { await using var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough); await stream.WriteAsync(bytes, cancellationToken); await stream.FlushAsync(cancellationToken); stream.Flush(true); } finally { CryptographicOperations.ZeroMemory(bytes); }
        WindowsAcl.ProtectFile(fullPath);
    }

    public async Task<IsolatedTargetIdentity> InspectAsync(CancellationToken cancellationToken) { var identity = await ReadIdentityAsync(cancellationToken); return new(options.InstanceId, options.Host, options.Port, options.Database, identity.ServerUuid, data, options.OwnerId, true, identity.EventSchedulerDisabled, true); }
    public Task<Stream> StartImportAsync(CancellationToken cancellationToken)
    {
        if (restoreCredentialFile is null) throw new InvalidOperationException("Disposable restore credential file is unavailable."); var start = new ProcessStartInfo { FileName = options.MysqlPath, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true }; foreach (var arg in WindowsMySqlIsolatedInstanceProvisioner.BuildOptionFileConnectionArguments(restoreCredentialFile, caPath, options.Database)) start.ArgumentList.Add(arg); try { import = Process.Start(start) ?? throw new InvalidOperationException("process did not start"); } catch (Exception ex) { throw new InvalidOperationException($"Isolated MySQL utility launch failed: utility=mysql.exe; operation=restore import; details={WindowsMySqlIsolatedInstanceProvisioner.SanitizeDiagnostic(ex.Message)}", ex); } return Task.FromResult<Stream>(import.StandardInput.BaseStream);
    }
    public async Task<int> CompleteImportAsync(CancellationToken cancellationToken) { if (import is null) throw new InvalidOperationException("Import was not started."); import.StandardInput.Close(); var error = import.StandardError.ReadToEndAsync(); var output = import.StandardOutput.ReadToEndAsync(); await import.WaitForExitAsync(cancellationToken); var exit = import.ExitCode; var errorText = await error; var outputText = await output; import.Dispose(); import = null; if (exit != 0) throw new InvalidOperationException($"Isolated MySQL utility failed: utility=mysql.exe; operation=restore import; exit_code={exit}; stderr={WindowsMySqlIsolatedInstanceProvisioner.SanitizeDiagnostic(errorText)}; stdout={WindowsMySqlIsolatedInstanceProvisioner.SanitizeDiagnostic(outputText)}"); return exit; }
    public async Task AbortAndCleanupAsync(CancellationToken cancellationToken) { if (import is not null && !import.HasExited) { ValidateOwnedProcess(import, options.MysqlPath); import.Kill(entireProcessTree: true); } if (import is not null) { try { await import.WaitForExitAsync(); } catch { } import.Dispose(); import = null; } if (!server.HasExited) { ValidateOwnedProcess(server, options.MysqldPath); server.Kill(entireProcessTree: true); } try { await server.WaitForExitAsync(cancellationToken); } catch (InvalidOperationException) { } try { await Task.WhenAll(serverOutput, serverError); } catch { } await WindowsMySqlIsolatedInstanceProvisioner.CleanupOwnedDatadirAsync(data, marker, server, options.InstanceId, options.OwnerId, options.Database, options.Port, options.MysqldPath); }
    private static void ValidateOwnedProcess(Process process, string expectedPath) { string executable; try { executable = WindowsMySqlIsolatedInstanceProvisioner.GetProcessImagePath(process); } catch (Exception ex) { throw new InvalidOperationException("Owned process identity could not be verified; refusing cleanup.", ex); } if (!Path.GetFullPath(executable).Equals(Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Cleanup process identity does not match the owned executable."); }
    private async Task<(string ServerUuid, bool EventSchedulerDisabled)> ReadIdentityAsync(CancellationToken cancellationToken)
    {
        if (restoreCredentialFile is null) throw new InvalidOperationException("Disposable restore credential file is unavailable for identity probe.");
        var start = new ProcessStartInfo { FileName = options.MysqlPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true }; foreach (var arg in WindowsMySqlIsolatedInstanceProvisioner.BuildOptionFileIdentityProbeArguments(restoreCredentialFile, options.Host, options.Port, caPath)) start.ArgumentList.Add(arg); Process process; try { process = Process.Start(start) ?? throw new InvalidOperationException("process did not start"); } catch (Exception ex) { throw new InvalidOperationException($"Isolated MySQL utility launch failed: utility=mysql.exe; operation=identity probe; details={WindowsMySqlIsolatedInstanceProvisioner.SanitizeDiagnostic(ex.Message)}", ex); } using (process) { var output = await process.StandardOutput.ReadToEndAsync(); var error = await process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync(cancellationToken); if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output)) throw new InvalidOperationException($"Isolated MySQL utility failed: utility=mysql.exe; operation=identity probe; exit_code={process.ExitCode}; stderr={WindowsMySqlIsolatedInstanceProvisioner.SanitizeDiagnostic(error)}; stdout={WindowsMySqlIsolatedInstanceProvisioner.SanitizeDiagnostic(output)}"); var fields = output.Trim().Split('\t'); if (fields.Length != 2 || string.IsNullOrWhiteSpace(fields[0])) throw new InvalidOperationException("Isolated identity probe was ambiguous."); return (fields[0], fields[1].Equals("OFF", StringComparison.OrdinalIgnoreCase)); }
    }
}

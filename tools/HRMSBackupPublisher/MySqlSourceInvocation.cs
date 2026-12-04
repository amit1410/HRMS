using System.Diagnostics;
using System.Text;

namespace HRMSBackupPublisher;

/// <summary>
/// Validation-only policy for a future production mysqldump adapter. This type does not
/// connect to MySQL or start a process; it rejects invocations that cannot prove protected
/// credentials, TLS identity verification, and a consistent schema-only dump shape.
/// </summary>
public sealed record MySqlSourceInvocationPolicy(
    string ExpectedHost,
    int ExpectedPort,
    string ExpectedDatabase,
    string ExpectedLoginPath,
    string LoginFilePath = "");

public sealed record VerifiedMySqlSourceIdentity(
    string Host,
    int Port,
    string Database,
    string ServerUuid,
    string User,
    bool ReadOnly,
    bool TlsIdentityVerified,
    string ServerHostname = "");

public sealed record MySqlSourceAdapterPolicy(
    MySqlSourceInvocationPolicy Invocation,
    string ExpectedServerUuid,
    string ExpectedReadOnlyUser,
    string ExpectedExecutablePath,
    string ExpectedServerHostname = "");

public sealed record MySqlIdentityProbePolicy(
    MySqlSourceAdapterPolicy Source,
    string MysqlExecutablePath,
    TimeSpan Timeout,
    IReadOnlySet<string> AllowedPrivileges);

public interface IMySqlProducerProcess : IAsyncDisposable
{
    Stream StandardOutput { get; }
    int ExitCode { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken);
    Task DrainDiagnosticsAsync();
    void Kill();
}

public interface IMySqlProducerLauncher
{
    IMySqlProducerProcess Start(ProcessStartInfo startInfo);
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class MySqlSourceIdentityProbe
{
    private const int MaxProbeOutputBytes = 64 * 1024;
    private readonly MySqlIdentityProbePolicy policy;
    private readonly IMySqlProducerLauncher launcher;

    public MySqlSourceIdentityProbe(MySqlIdentityProbePolicy policy, IMySqlProducerLauncher launcher)
    {
        if (policy.Timeout <= TimeSpan.Zero || policy.Timeout > TimeSpan.FromMinutes(5)) throw new ArgumentOutOfRangeException(nameof(policy));
        this.policy = policy;
        this.launcher = launcher;
    }

    public async Task<VerifiedMySqlSourceIdentity> ProbeAsync(CancellationToken cancellationToken = default)
    {
        var source = policy.Source.Invocation;
        var start = new ProcessStartInfo
        {
            FileName = policy.MysqlExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ClearCredentialEnvironment(start);
        if (!string.IsNullOrWhiteSpace(policy.Source.Invocation.LoginFilePath)) start.Environment["MYSQL_TEST_LOGIN_FILE"] = policy.Source.Invocation.LoginFilePath;
        foreach (var argument in new[]
        {
            "--login-path=" + source.ExpectedLoginPath,
            "--host=" + source.ExpectedHost,
            "--port=" + source.ExpectedPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--ssl-mode=VERIFY_IDENTITY",
            "--batch",
            "--skip-column-names",
            "--raw",
            "--execute=SELECT '__HRMS_IDENTITY__', DATABASE(), @@hostname, @@port, @@server_uuid, CURRENT_USER(), @@read_only; SELECT '__HRMS_ROLE__', CURRENT_ROLE(); SHOW GRANTS FOR CURRENT_USER();"
        }) start.ArgumentList.Add(argument);

        await using var process = launcher.Start(start);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(policy.Timeout);
        try
        {
            var outputTask = ReadBoundedAsync(process.StandardOutput, MaxProbeOutputBytes, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await process.DrainDiagnosticsAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException("MySQL identity probe failed.");
            var output = await outputTask;
            return ParseAndValidate(output);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(); } catch { }
            throw new TimeoutException("MySQL identity probe timed out.");
        }
        catch
        {
            try { process.Kill(); } catch { }
            throw;
        }
    }

    private VerifiedMySqlSourceIdentity ParseAndValidate(string output)
    {
        var lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) throw new InvalidDataException("MySQL identity probe returned incomplete evidence.");
        var fields = lines[0].Split('\t');
        if (fields.Length != 7 || fields[0] != "__HRMS_IDENTITY__" || string.IsNullOrWhiteSpace(fields[1]) || string.IsNullOrWhiteSpace(fields[2]) ||
            !int.TryParse(fields[3], out var port) || string.IsNullOrWhiteSpace(fields[4]) || string.IsNullOrWhiteSpace(fields[5]))
            throw new InvalidDataException("MySQL identity probe returned ambiguous identity evidence.");
        if (!fields[1].Equals(policy.Source.Invocation.ExpectedDatabase, StringComparison.Ordinal) ||
            !fields[2].Equals(policy.Source.ExpectedServerHostname, StringComparison.OrdinalIgnoreCase) ||
            port != policy.Source.Invocation.ExpectedPort ||
            !fields[4].Equals(policy.Source.ExpectedServerUuid, StringComparison.OrdinalIgnoreCase) ||
            !fields[5].Equals(policy.Source.ExpectedReadOnlyUser, StringComparison.Ordinal) ||
            !IsKnownReadOnlyVariable(fields[6]))
            throw new InvalidOperationException("MySQL identity does not match the approved endpoint, server, database, or read-only account.");
        if (lines[1].Split('\t') is not ["__HRMS_ROLE__", var activeRole] || !activeRole.Equals("NONE", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The MySQL account has an active role outside the explicit grant policy.");
        ValidateGrants(lines.Skip(2));
        return new(policy.Source.Invocation.ExpectedHost, port, fields[1], fields[4], fields[5], true, true, fields[2]);
    }

    private void ValidateGrants(IEnumerable<string> lines)
    {
        var foundSelect = false;
        foreach (var line in lines)
        {
            if (!line.StartsWith("GRANT ", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("MySQL grant evidence is malformed.");
            var onIndex = line.IndexOf(" ON ", StringComparison.OrdinalIgnoreCase);
            if (onIndex < 0) throw new InvalidDataException("MySQL grant evidence is malformed.");
            if (line.Contains("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("The MySQL source account has grant-option authority.");
            var privileges = line[6..onIndex].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var objectEnd = line.IndexOf(" TO ", onIndex, StringComparison.OrdinalIgnoreCase);
            if (objectEnd < 0) throw new InvalidDataException("MySQL grant evidence is malformed.");
            var grantObject = line[(onIndex + 4)..objectEnd].Trim();
            foreach (var privilege in privileges)
            {
                if (!policy.AllowedPrivileges.Any(allowed => allowed.Equals(privilege, StringComparison.OrdinalIgnoreCase)) || privilege.Equals("ALL PRIVILEGES", StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("The MySQL source account has a privilege outside the explicit read-only grant policy.");
                if (!privilege.Equals("USAGE", StringComparison.OrdinalIgnoreCase))
                {
                    var expectedObject = $"`{policy.Source.Invocation.ExpectedDatabase}`.*";
                    if (!grantObject.Equals(expectedObject, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException("SELECT is not restricted to the approved source database.");
                }
                if (privilege.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    foundSelect = true;
                }
            }
        }
        if (!foundSelect) throw new UnauthorizedAccessException("The MySQL source account has no approved database-scoped SELECT grant.");
    }

    private static bool IsKnownReadOnlyVariable(string value) => value is "0" or "1" or "OFF" or "ON" or "FALSE" or "TRUE";
    private static async Task<string> ReadBoundedAsync(Stream source, int limit, CancellationToken cancellationToken)
    {
        await using var output = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > limit) throw new InvalidDataException("MySQL identity probe output exceeded its safety bound.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static void ClearCredentialEnvironment(ProcessStartInfo start)
    {
        foreach (var name in new[] { "MYSQL_PWD", "MYSQL_PWD_FILE", "MYSQL_USER", "MYSQL_HOST", "MYSQL_TCP_PORT", "MYSQL_UNIX_PORT", "MYSQL_HOME", "MYSQL_TEST_LOGIN_FILE" })
            start.Environment.Remove(name);
    }
}

public sealed class SystemMySqlProducerLauncher : IMySqlProducerLauncher
{
    public IMySqlProducerProcess Start(ProcessStartInfo startInfo)
    {
        if (!File.Exists(startInfo.FileName)) throw new FileNotFoundException("The approved mysqldump executable was not found.", startInfo.FileName);
        return new SystemMySqlProducerProcess(Process.Start(startInfo) ?? throw new InvalidOperationException("The mysqldump producer did not start."));
    }
}

internal sealed class SystemMySqlProducerProcess : IMySqlProducerProcess
{
    private readonly Process process;
    private readonly Task diagnostics;

    public SystemMySqlProducerProcess(Process process)
    {
        this.process = process;
        diagnostics = DrainAsync(process.StandardError.BaseStream);
    }

    public Stream StandardOutput => process.StandardOutput.BaseStream;
    public int ExitCode => process.ExitCode;
    public Task WaitForExitAsync(CancellationToken cancellationToken) => process.WaitForExitAsync(cancellationToken);
    public Task DrainDiagnosticsAsync() => diagnostics;
    public void Kill() { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    public ValueTask DisposeAsync() { process.Dispose(); return ValueTask.CompletedTask; }

    private static async Task DrainAsync(Stream source)
    {
        var buffer = new byte[8192];
        while (await source.ReadAsync(buffer) > 0) { }
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class MySqlSourceDumpAdapter
{
    private readonly MySqlSourceAdapterPolicy policy;
    private readonly IMySqlProducerLauncher launcher;

    public MySqlSourceDumpAdapter(MySqlSourceAdapterPolicy policy, IMySqlProducerLauncher launcher)
    {
        this.policy = policy;
        this.launcher = launcher;
    }

    public async Task<BackupArchive.ProcessPublicationResult> PublishAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        VerifiedMySqlSourceIdentity verifiedIdentity,
        string outputPath,
        BackupScope scope,
        IKeyWrapper wrapper,
        int chunkSize = BackupArchive.DefaultChunkSize,
        CancellationToken cancellationToken = default,
        bool enforceFilesystemAcl = true)
    {
        ValidateIdentity(verifiedIdentity);
        if (!scope.Host.Equals(verifiedIdentity.Host, StringComparison.OrdinalIgnoreCase) || scope.Port != verifiedIdentity.Port ||
            !scope.Database.Equals(verifiedIdentity.Database, StringComparison.Ordinal) ||
            !scope.SourceServerUuid.Equals(verifiedIdentity.ServerUuid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Backup scope does not match the independently verified MySQL source identity.");
        if (!Path.GetFullPath(executablePath).Equals(Path.GetFullPath(policy.ExpectedExecutablePath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The producer path is not the explicitly approved mysqldump path.", nameof(executablePath));
        MySqlSourceInvocation.Validate(executablePath, arguments, policy.Invocation);

        var start = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ClearCredentialEnvironment(start);
        if (!string.IsNullOrWhiteSpace(policy.Invocation.LoginFilePath)) start.Environment["MYSQL_TEST_LOGIN_FILE"] = policy.Invocation.LoginFilePath;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        await using var producer = launcher.Start(start);
        try
        {
            await BackupArchive.PublishAsync(producer.StandardOutput, outputPath, scope, wrapper, chunkSize, cancellationToken,
                async () =>
                {
                    await producer.WaitForExitAsync(cancellationToken);
                    await producer.DrainDiagnosticsAsync();
                    if (producer.ExitCode != 0) throw new ProducerProcessException(producer.ExitCode);
                    return producer.ExitCode;
                }, enforceFilesystemAcl);
            return new(producer.ExitCode, 0, outputPath);
        }
        catch
        {
            try { producer.Kill(); } catch { }
            try { await producer.WaitForExitAsync(CancellationToken.None); } catch { }
            try { await producer.DrainDiagnosticsAsync(); } catch { }
            throw;
        }
    }

    private void ValidateIdentity(VerifiedMySqlSourceIdentity identity)
    {
        var expected = policy.Invocation;
        if (!identity.Host.Equals(expected.ExpectedHost, StringComparison.OrdinalIgnoreCase) ||
            identity.Port != expected.ExpectedPort ||
            !identity.Database.Equals(expected.ExpectedDatabase, StringComparison.Ordinal) ||
            !identity.ServerUuid.Equals(policy.ExpectedServerUuid, StringComparison.OrdinalIgnoreCase) ||
            !identity.User.Equals(policy.ExpectedReadOnlyUser, StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(policy.ExpectedServerHostname) && !identity.ServerHostname.Equals(policy.ExpectedServerHostname, StringComparison.OrdinalIgnoreCase)) ||
            !identity.ReadOnly || !identity.TlsIdentityVerified)
            throw new InvalidOperationException("The independently verified MySQL source identity is missing, read-write, unencrypted, or does not match the approved source.");
    }

    private static void ClearCredentialEnvironment(ProcessStartInfo start)
    {
        foreach (var name in new[] { "MYSQL_PWD", "MYSQL_PWD_FILE", "MYSQL_USER", "MYSQL_HOST", "MYSQL_TCP_PORT", "MYSQL_UNIX_PORT", "MYSQL_HOME", "MYSQL_TEST_LOGIN_FILE" })
            start.Environment.Remove(name);
    }
}

public static class MySqlSourceInvocation
{
    public static void Validate(string executablePath, IReadOnlyList<string> arguments, MySqlSourceInvocationPolicy policy)
    {
        if (!Path.GetFileName(executablePath).Equals("mysqldump.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The source producer must be the approved mysqldump.exe executable.", nameof(executablePath));
        if (string.IsNullOrWhiteSpace(policy.ExpectedHost) || policy.ExpectedPort is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(policy.ExpectedDatabase) || string.IsNullOrWhiteSpace(policy.ExpectedLoginPath))
            throw new ArgumentException("The source invocation policy is incomplete.", nameof(policy));
        if (!string.IsNullOrWhiteSpace(policy.LoginFilePath) && !Path.IsPathRooted(policy.LoginFilePath))
            throw new ArgumentException("The disposable login-path file must be an explicit absolute path.", nameof(policy));

        var normalized = arguments.Select(static argument => argument.Trim()).ToArray();
        RequireOption(normalized, "--single-transaction");
        RequireOption(normalized, "--quick");
        RequireOption(normalized, "--skip-comments");
        RequireOption(normalized, "--skip-triggers");
        RequireOptionValue(normalized, "--login-path", policy.ExpectedLoginPath);
        RequireOptionValue(normalized, "--host", policy.ExpectedHost);
        RequireOptionValue(normalized, "--port", policy.ExpectedPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        RequireOptionValue(normalized, "--ssl-mode", "VERIFY_IDENTITY");
        if (normalized.Any(static argument => argument.Equals("--databases", StringComparison.OrdinalIgnoreCase) ||
                                               argument.StartsWith("--databases=", StringComparison.OrdinalIgnoreCase) ||
                                               argument.Equals("--all-databases", StringComparison.OrdinalIgnoreCase) ||
                                               argument.StartsWith("--all-databases=", StringComparison.OrdinalIgnoreCase) ||
                                               argument.Equals("--result-file", StringComparison.OrdinalIgnoreCase) ||
                                               argument.StartsWith("--result-file=", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The source dump must be schema-only for the isolated restore adapter and must stream to stdout.");
        if (normalized.Any(static argument => argument.Equals("--password", StringComparison.OrdinalIgnoreCase) ||
                                               argument.StartsWith("--password=", StringComparison.OrdinalIgnoreCase) ||
                                               argument.Equals("-p", StringComparison.OrdinalIgnoreCase) ||
                                               argument.StartsWith("-p", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Passwords are not permitted in producer arguments; use the protected login path.");
        if (normalized.Count(argument => argument.Equals(policy.ExpectedDatabase, StringComparison.Ordinal)) != 1 ||
            !normalized[^1].Equals(policy.ExpectedDatabase, StringComparison.Ordinal))
            throw new ArgumentException("The source database is not the explicitly approved database.");
    }

    private static void RequireOption(IReadOnlyList<string> arguments, string option)
    {
        if (!arguments.Any(argument => argument.Equals(option, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"Required producer option is missing: {option}.");
    }

    private static void RequireOptionValue(IReadOnlyList<string> arguments, string option, string expected)
    {
        var inline = option + "=";
        var matches = arguments.Where(argument => argument.StartsWith(inline, StringComparison.OrdinalIgnoreCase))
            .Select(argument => argument[inline.Length..]).ToArray();
        if (matches.Length == 0)
        {
            for (var index = 0; index < arguments.Count - 1; index++)
                if (arguments[index].Equals(option, StringComparison.OrdinalIgnoreCase)) matches = new[] { arguments[index + 1] };
        }
        if (matches.Length != 1 || !matches[0].Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Producer option does not match the approved source policy: {option}.");
    }
}

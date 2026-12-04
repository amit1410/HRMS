using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace HRMSBackupPublisher;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length > 0 && args[0].Equals("backup-anevra01", StringComparison.OrdinalIgnoreCase))
                AnevraBackupBoundary.RejectUnimplementedExecution();
            if (args.Length > 0 && args[0].Equals("--disposable-snapshot-transport-test", StringComparison.OrdinalIgnoreCase))
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                var transportOptions = CommandLine.Parse(args[1..]);
                return await SnapshotTransportHarness.RunAsync(transportOptions);
            }
            if (args.Length == 1 && args[0].Equals("--self-test", StringComparison.OrdinalIgnoreCase))
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The publisher requires Windows ACL enforcement.");
                await SelfTests.RunAsync();
                Console.WriteLine("HRMS backup publisher synthetic tests: PASS");
                return 0;
            }
            if (args.Length > 0 && args[0].Equals("--disposable-mysql-integration-test", StringComparison.OrdinalIgnoreCase))
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The disposable integration harness requires Windows.");
                return await DisposableIntegrationCommandAsync(args[1..]);
            }
            if (args.Length > 0 && (args[0].Equals("encrypt", StringComparison.OrdinalIgnoreCase) || args[0].Equals("restore", StringComparison.OrdinalIgnoreCase)))
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The publisher requires Windows certificate and ACL support.");
                return args[0].Equals("encrypt", StringComparison.OrdinalIgnoreCase) ? await EncryptCommandAsync(args[1..]) : await RestoreCommandAsync(args[1..]);
            }
            Console.Error.WriteLine("This build is a security-reviewed component candidate only. Use --self-test for synthetic validation.");
            return 2;
        }
        catch (ProducerProcessException ex)
        {
            Console.Error.WriteLine($"Backup producer failed: producer_exit={ex.ProducerExitCode}; publisher_exit={ex.PublisherExitCode}");
            return ex.PublisherExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Backup publisher failed: {FormatExceptionDiagnostic(ex)}");
            return 1;
        }
    }

    private static string FormatExceptionDiagnostic(Exception exception)
    {
        static string Sanitize(string value)
        {
            var sanitized = System.Text.RegularExpressions.Regex.Replace(value ?? string.Empty, @"(?i)\b(password|passwd|secret|token|private[-_ ]?key|credential)\b(\s*[:=]\s*|\s+)\S+", "$1=<redacted>");
            sanitized = sanitized.ReplaceLineEndings(" ").Trim();
            return sanitized.Length <= 1024 ? sanitized : sanitized[..1024] + "…";
        }
        var builder = new StringBuilder();
        var current = exception;
        var depth = 0;
        while (current is not null && depth++ < 8)
        {
            if (builder.Length > 0) builder.Append(" inner=");
            var stage = current.Data["operation_stage"]?.ToString();
            if (!string.IsNullOrWhiteSpace(stage)) builder.Append("stage=").Append(Sanitize(stage)).Append("; ");
            builder.Append(current.GetType().Name).Append(": ").Append(Sanitize(current.Message));
            if (!string.IsNullOrWhiteSpace(current.StackTrace)) builder.Append("; stack=").Append(Sanitize(current.StackTrace));
            current = current.InnerException!;
        }
        return builder.ToString();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<int> DisposableIntegrationCommandAsync(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < args.Length; index++)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal) || index + 1 >= args.Length) throw new ArgumentException("Integration arguments must use --name value form.");
            var name = args[index][2..]; if (!values.TryAdd(name, args[++index])) throw new ArgumentException($"Integration option --{name} was supplied more than once.");
        }
        if (!values.TryGetValue("dry-run", out var dryRun) || !bool.TryParse(dryRun, out var isDryRun)) throw new ArgumentException("Integration option --dry-run must be true or false.");
        if (!isDryRun)
        {
            if (!values.TryGetValue("start-disposable", out var start) || !start.Equals("true", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Execution requires the explicit --start-disposable true switch.");
            var plan = DisposableIntegrationHarness.ValidateExecutionGate(values);
            return await ExecuteSyntheticDisposableIntegrationAsync(values);
        }
        var dryRunPlan = DisposableIntegrationHarness.ValidateDryRun(values);
        Console.WriteLine($"Disposable integration dry-run: PASS; mode={dryRunPlan.Mode}; instance={dryRunPlan.Provisioning.InstanceId}; host={dryRunPlan.Provisioning.Host}; port={dryRunPlan.Provisioning.Port}; database={dryRunPlan.Provisioning.Database}; datadir={dryRunPlan.Provisioning.DataDirectory}; marker={dryRunPlan.MarkerPath}");
        return 0;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<int> ExecuteSyntheticDisposableIntegrationAsync(IReadOnlyDictionary<string, string> values)
    {
        if (!values.TryGetValue("synthetic-fixture", out var fixture) || !fixture.Equals("true", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Execution requires --synthetic-fixture true; external or production artifacts are not accepted by this path.");
        var authorizationPath = values.TryGetValue("owner-authorization-file", out var path) ? path : throw new ArgumentException("Missing required integration option --owner-authorization-file.");
        var dryRunValues = values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase); dryRunValues["dry-run"] = "true";
        var stage = "validate synthetic execution plan";
        var plan = DisposableIntegrationHarness.ValidateDryRun(dryRunValues);
        var record = OwnerAuthorization.Validate(authorizationPath, plan, consume: false);
        if (record.CleanupOwner != plan.Provisioning.OwnerId) throw new UnauthorizedAccessException("Owner authorization cleanup owner does not match the disposable plan owner.");
        using var rsa = RSA.Create(2048); using var certificate = new CertificateRequest("CN=HRMS synthetic disposable fixture", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var wrapper = new RsaCertificateKeyWrapper(certificate, true);
        var artifact = Path.Combine(plan.TestRoot, "synthetic-fixture-" + record.AuthorizationId + ".hrb");
        var backupId = "synthetic-disposable-" + record.AuthorizationId;
        var scope = new BackupScope(backupId, "synthetic-disposable-source", "SYNTHETIC", plan.Provisioning.Database, plan.Provisioning.Host, plan.Provisioning.Port, wrapper.KeyReference);
        var sql = Encoding.UTF8.GetBytes("SET NAMES utf8mb4;\nCREATE TABLE parent (id INT PRIMARY KEY, name VARCHAR(64) NOT NULL, UNIQUE KEY uq_parent_name (name)) ENGINE=InnoDB;\nCREATE TABLE child (id INT PRIMARY KEY, parent_id INT NOT NULL, INDEX ix_child_parent (parent_id), CONSTRAINT fk_child_parent FOREIGN KEY (parent_id) REFERENCES parent(id)) ENGINE=InnoDB;\nINSERT INTO parent VALUES (1, 'synthetic');\nINSERT INTO child VALUES (10, 1);\n");
        stage = "publish authenticated synthetic artifact";
        await BackupArchive.PublishAsync(new MemoryStream(sql), artifact, scope, wrapper, 4096, default, null, false); WindowsAcl.ProtectFile(artifact);
        var executableHashes = HashApprovedExecutables(plan.Provisioning);
        var artifactSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(artifact)));
        // Repeat the plan and authorization checks after artifact creation so port and datadir state are fresh immediately before consumption/startup.
        plan = DisposableIntegrationHarness.ValidateDryRun(dryRunValues);
        record = OwnerAuthorization.Validate(authorizationPath, plan, consume: true);
        WindowsMySqlIsolatedTarget? target = null; var cleaned = false;
        try
        {
            stage = "provision disposable MySQL instance";
            var provisioner = new WindowsMySqlIsolatedInstanceProvisioner(plan.Provisioning);
            target = await provisioner.ProvisionAsync();
            var restore = new IsolatedMySqlRestoreAdapter(new IsolatedRestorePolicy(plan.Provisioning.InstanceId, plan.Provisioning.Host, plan.Provisioning.Port, plan.Provisioning.Database, plan.Provisioning.OwnerId, plan.Provisioning.LiveServerUuid, plan.Provisioning.LiveDataDirectory));
            stage = "restore and verify authenticated synthetic artifact";
            await restore.RestoreAsync(artifact, wrapper, backupId, target);
            stage = "cleanup disposable MySQL instance";
            await target.AbortAndCleanupAsync(CancellationToken.None); cleaned = true;
            OwnerAuthorization.AppendAudit(plan, record.AuthorizationId, "PASS", "owned disposable target cleaned", executableHashes, artifactSha256);
            Console.WriteLine($"Disposable synthetic integration: PASS; authorization={record.AuthorizationId}; instance={plan.Provisioning.InstanceId}; database={plan.Provisioning.Database}; cleanup=PASS");
            return 0;
        }
        catch (Exception ex)
        {
            ex.Data["operation_stage"] = stage;
            if (target is not null && !cleaned) { try { await target.AbortAndCleanupAsync(CancellationToken.None); } catch { } }
            try { OwnerAuthorization.AppendAudit(plan, record.AuthorizationId, "FAIL", "cleanup attempted; inspect sanitized evidence", executableHashes, artifactSha256); } catch { }
            throw;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IReadOnlyDictionary<string, string> HashApprovedExecutables(WindowsMySqlProvisioningOptions options)
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal) { ["mysqld.exe"] = options.MysqldPath, ["mysql.exe"] = options.MysqlPath, ["mysqladmin.exe"] = options.MysqlAdminPath };
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in paths)
        {
            var fullPath = Path.GetFullPath(pair.Value);
            if (!fullPath.StartsWith(Path.GetFullPath(options.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("Approved MySQL executable path is outside the fixed base directory or reparse-linked.");
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            hashes[pair.Key] = Convert.ToHexString(SHA256.HashData(stream));
        }
        return hashes;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<int> EncryptCommandAsync(string[] args)
    {
        var options = CommandLine.Parse(args); var output = options.Required("output"); var certificate = CertificateStore.Find(options.Required("certificate-thumbprint"), false);
        var scope = new BackupScope(options.Required("backup-id"), options.Required("source-server-uuid"), options.Required("tenant"), options.Required("database"), options.Required("host"), int.Parse(options.Required("port")), certificate.Thumbprint!);
        var wrapper = new RsaCertificateKeyWrapper(certificate, false);
        if (options.TryGetValue("producer", out var producer))
        {
            var result = await BackupArchive.PublishProcessAsync(producer, options.All("producer-arg"), output, scope, wrapper);
            Console.WriteLine($"Published encrypted artifact: {result.ArtifactPath}; producer_exit={result.ProducerExitCode}; publisher_exit={result.PublisherExitCode}");
        }
        else
        {
            await BackupArchive.PublishAsync(Console.OpenStandardInput(), output, scope, wrapper);
            Console.WriteLine($"Published encrypted artifact: {output}; producer_exit=not-applicable; publisher_exit=0");
        }
        return 0;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<int> RestoreCommandAsync(string[] args)
    {
        var options = CommandLine.Parse(args); var certificate = CertificateStore.Find(options.Required("certificate-thumbprint"), true);
        var verification = await BackupArchive.VerifyAndDecryptAsync(options.Required("input"), Console.OpenStandardOutput(), new RsaCertificateKeyWrapper(certificate, true), options.Required("backup-id"));
        Console.Error.WriteLine($"Authenticated restore stream verified: bytes={verification.PlaintextLength}; chunks={verification.ChunkCount}; destination=stdout");
        return 0;
    }
}

internal static class CertificateStore
{
    public static X509Certificate2 Find(string thumbprint, bool requirePrivateKey)
    {
        var normalized = thumbprint.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
        if (normalized.Length == 0 || normalized.Any(c => !Uri.IsHexDigit(c))) throw new ArgumentException("Certificate thumbprint is invalid.");
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser); store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var found = store.Certificates.Find(X509FindType.FindByThumbprint, normalized, validOnly: false).OfType<X509Certificate2>().SingleOrDefault();
        if (found is null || (requirePrivateKey && !found.HasPrivateKey)) throw new InvalidOperationException("Approved certificate was not found with the required key access.");
        return found;
    }
}

internal sealed class CommandLine : Dictionary<string, string>
{
    private readonly Dictionary<string, List<string>> repeated = new(StringComparer.OrdinalIgnoreCase);
    private CommandLine() : base(StringComparer.OrdinalIgnoreCase) { }
    public static CommandLine Parse(string[] args)
    {
        var result = new CommandLine(); for (var i = 0; i < args.Length; i++) { if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length) throw new ArgumentException("Arguments must use --name value form."); var name = args[i][2..]; var value = args[++i]; if (name.Equals("producer-arg", StringComparison.OrdinalIgnoreCase)) { if (!result.repeated.TryGetValue(name, out var list)) result.repeated[name] = list = new(); list.Add(value); } else result[name] = value; } return result;
    }
    public string Required(string name) => TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException($"Missing required argument --{name}.");
    public IReadOnlyList<string> All(string name) => repeated.TryGetValue(name, out var list) ? list : Array.Empty<string>();
}

public sealed record BackupScope(string BackupId, string SourceServerUuid, string TenantCode, string Database,
    string Host, int Port, string CertificateThumbprint);

public interface IKeyWrapper
{
    string Algorithm { get; }
    string KeyReference { get; }
    byte[] Wrap(ReadOnlySpan<byte> key);
    byte[] Unwrap(ReadOnlySpan<byte> wrappedKey);
}

public sealed class ProducerProcessException : InvalidOperationException
{
    public ProducerProcessException(int producerExitCode)
        : base("The backup producer exited unsuccessfully; the encrypted artifact was not published.")
        => ProducerExitCode = producerExitCode;

    public int ProducerExitCode { get; }
    public int PublisherExitCode => 1;
}

public sealed class RsaCertificateKeyWrapper : IKeyWrapper
{
    private readonly X509Certificate2 certificate;
    private readonly bool canUnwrap;

    public RsaCertificateKeyWrapper(X509Certificate2 certificate, bool requirePrivateKey)
    {
        this.certificate = certificate;
        canUnwrap = certificate.HasPrivateKey;
        using var publicKey = certificate.GetRSAPublicKey();
        if (publicKey is null) throw new InvalidOperationException("Key-wrapping certificate is not RSA.");
        if (requirePrivateKey && !canUnwrap) throw new InvalidOperationException("Restore requires the private key for the approved certificate.");
    }

    public string Algorithm => "RSA-OAEP-SHA256";
    public string KeyReference => certificate.Thumbprint ?? throw new InvalidOperationException("Certificate thumbprint is unavailable.");

    public byte[] Wrap(ReadOnlySpan<byte> key)
    {
        using RSA rsa = certificate.GetRSAPublicKey() ?? throw new InvalidOperationException("RSA public key unavailable.");
        return rsa.Encrypt(key.ToArray(), RSAEncryptionPadding.OaepSHA256);
    }

    public byte[] Unwrap(ReadOnlySpan<byte> wrappedKey)
    {
        using RSA rsa = certificate.GetRSAPrivateKey() ?? throw new InvalidOperationException("RSA private key unavailable.");
        return rsa.Decrypt(wrappedKey.ToArray(), RSAEncryptionPadding.OaepSHA256);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class BackupArchive
{
    private static readonly byte[] Magic = "HRMSBG02"u8.ToArray();
    private static readonly byte[] EndMagic = "HRMSEND2"u8.ToArray();
    private const int HeaderLimit = 64 * 1024;
    private const int TagSize = 16;
    private const int NonceSize = 12;
    public const int DefaultChunkSize = 1024 * 1024;
    public const int MaxChunkSize = 4 * 1024 * 1024;
    public const ulong MaxChunkCount = 1_000_000;

    private sealed record Header(string Format, BackupScope Scope, string KeyWrapAlgorithm, string KeyReference, string WrappedKeyBase64, string NoncePrefixBase64, int ChunkSize);
    public sealed record Verification(HeaderData Header, long PlaintextLength, ulong ChunkCount);
    public sealed record HeaderData(string BackupId, string SourceServerUuid, string TenantCode, string Database, string Host,
        int Port, string CertificateThumbprint, string KeyWrapAlgorithm, int ChunkSize);

    public static async Task PublishAsync(Stream producer, string outputPath, BackupScope scope, IKeyWrapper wrapper,
        int chunkSize = DefaultChunkSize, CancellationToken cancellationToken = default, Func<Task<int>>? producerCompletion = null, bool enforceFilesystemAcl = true)
    {
        if (!producer.CanRead) throw new ArgumentException("Producer stream must be readable.", nameof(producer));
        ValidateScope(scope); ValidateChunkSize(chunkSize);
        var fullOutput = Path.GetFullPath(outputPath);
        var parent = Directory.GetParent(fullOutput)?.FullName ?? throw new InvalidOperationException("Output must have a parent directory.");
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        if (File.Exists(fullOutput) || Directory.Exists(fullOutput)) throw new IOException("Refusing to overwrite an existing artifact.");
        var staging = Path.Combine(parent, ".staging-" + Guid.NewGuid().ToString("N"));
        var key = RandomNumberGenerator.GetBytes(32);
        var committed = false;
        try
        {
            Directory.CreateDirectory(staging);
            if (enforceFilesystemAcl) WindowsAcl.ProtectDirectory(staging);
            var staged = Path.Combine(staging, Path.GetFileName(fullOutput));
            await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan | FileOptions.WriteThrough))
            {
                await EncryptAsync(producer, output, scope, wrapper, key, chunkSize, cancellationToken);
                if (producerCompletion is not null && await producerCompletion() != 0) throw new InvalidOperationException("Producer exited unsuccessfully; artifact publication was cancelled.");
                await output.FlushAsync(cancellationToken);
                output.Flush(true);
            }
            if (enforceFilesystemAcl) WindowsAcl.ProtectFile(staged);
            File.Move(staged, fullOutput);
            committed = true;
            if (enforceFilesystemAcl) WindowsAcl.ProtectFile(fullOutput);
        }
        catch (Exception failure)
        {
            Exception? cleanupFailure = null;
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch (Exception ex) { cleanupFailure = ex; }
            if (committed) { try { if (File.Exists(fullOutput)) File.Delete(fullOutput); } catch (Exception ex) { cleanupFailure = cleanupFailure is null ? ex : new AggregateException(cleanupFailure, ex); } }
            if (cleanupFailure is not null) throw new IOException("Publication failed and cleanup could not be verified.", new AggregateException(failure, cleanupFailure));
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(key); TryDeleteDirectory(staging); }
    }

    public sealed record ProcessPublicationResult(int ProducerExitCode, int PublisherExitCode, string ArtifactPath);

    public static async Task<ProcessPublicationResult> PublishProcessAsync(string producerPath, IReadOnlyList<string> producerArguments,
        string outputPath, BackupScope scope, IKeyWrapper wrapper, int chunkSize = DefaultChunkSize, CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo { FileName = producerPath, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in producerArguments) { if (LooksSecretLike(argument)) throw new ArgumentException("Producer arguments contain a possible secret; use a protected login path instead."); start.ArgumentList.Add(argument); }
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Producer process did not start.");
        var diagnostic = child.StandardError.ReadToEndAsync();
        try
        {
            await PublishAsync(child.StandardOutput.BaseStream, outputPath, scope, wrapper, chunkSize, cancellationToken,
                async () =>
                {
                    await child.WaitForExitAsync(cancellationToken);
                    if (child.ExitCode != 0) throw new ProducerProcessException(child.ExitCode);
                    return child.ExitCode;
                });
            await diagnostic;
            return new(child.ExitCode, 0, outputPath);
        }
        catch
        {
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); } catch { }
            try { await child.WaitForExitAsync(); } catch { }
            await diagnostic;
            throw;
        }
    }

    public static async Task<Verification> VerifyAndDecryptAsync(string artifactPath, Stream plaintextDestination,
        IKeyWrapper wrapper, string expectedBackupId, CancellationToken cancellationToken = default)
    {
        var full = Path.GetFullPath(artifactPath);
        if (!File.Exists(full)) throw new FileNotFoundException("Backup artifact not found.", full);
        await using var first = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        var verified = await VerifyPassAsync(first, wrapper, expectedBackupId, cancellationToken);
        first.Position = 0;
        // Keep the authenticated handle open for the decrypt pass. Reopening the path would
        // create a TOCTOU window in which a replaced artifact could be emitted to the restore
        // target after the first pass authenticated a different file.
        var secondResult = await DecryptPassAsync(first, plaintextDestination, wrapper, expectedBackupId, cancellationToken);
        if (secondResult.PlaintextLength != verified.PlaintextLength || secondResult.ChunkCount != verified.ChunkCount) throw new InvalidDataException("Artifact changed between verification and restore pass.");
        return verified;
    }

    public static async Task<Verification> VerifyAsync(string artifactPath, IKeyWrapper wrapper, string expectedBackupId, CancellationToken cancellationToken = default)
    {
        var full = Path.GetFullPath(artifactPath);
        if (!File.Exists(full)) throw new FileNotFoundException("Backup artifact not found.", full);
        await using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        return await VerifyPassAsync(input, wrapper, expectedBackupId, cancellationToken);
    }

    private static async Task EncryptAsync(Stream input, Stream output, BackupScope scope, IKeyWrapper wrapper, byte[] key, int chunkSize, CancellationToken ct)
    {
        var prefix = RandomNumberGenerator.GetBytes(4);
        var header = new Header("HRMS-AES256-GCM-STREAM-1", scope, wrapper.Algorithm, wrapper.KeyReference,
            Convert.ToBase64String(wrapper.Wrap(key)), Convert.ToBase64String(prefix), chunkSize);
        var headerBytes = JsonSerializer.SerializeToUtf8Bytes(header);
        if (headerBytes.Length > HeaderLimit) throw new InvalidDataException("Authenticated header exceeds limit.");
        await output.WriteAsync(Magic, ct); await WriteUInt32Async(output, (uint)headerBytes.Length, ct); await output.WriteAsync(headerBytes, ct);
        using var aes = new AesGcm(key, TagSize);
        var tag = new byte[TagSize];
        aes.Encrypt(Nonce(prefix, 0), ReadOnlySpan<byte>.Empty, Span<byte>.Empty, tag, headerBytes);
        await output.WriteAsync(tag, ct);
        var plain = new byte[chunkSize]; var cipher = new byte[chunkSize]; ulong sequence = 1; ulong total = 0;
        try
        {
            while (true)
            {
                var read = await input.ReadAsync(plain.AsMemory(0, chunkSize), ct);
                if (read == 0) break;
                if (sequence > MaxChunkCount) throw new InvalidDataException("Backup exceeds the maximum authenticated chunk count.");
                var aad = ChunkAad(headerBytes, sequence, (uint)read);
                aes.Encrypt(Nonce(prefix, sequence), plain.AsSpan(0, read), cipher.AsSpan(0, read), tag, aad);
                await WriteUInt64Async(output, sequence, ct); await WriteUInt32Async(output, (uint)read, ct);
                await output.WriteAsync(cipher.AsMemory(0, read), ct); await output.WriteAsync(tag, ct);
                total = checked(total + (uint)read); sequence++;
                CryptographicOperations.ZeroMemory(plain.AsSpan(0, read)); CryptographicOperations.ZeroMemory(cipher.AsSpan(0, read));
            }
            await output.WriteAsync(EndMagic, ct); await WriteUInt64Async(output, sequence - 1, ct); await WriteUInt64Async(output, total, ct);
            aes.Encrypt(Nonce(prefix, sequence), ReadOnlySpan<byte>.Empty, Span<byte>.Empty, tag, EndAad(headerBytes, sequence, sequence - 1, total));
            await output.WriteAsync(tag, ct);
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(cipher); CryptographicOperations.ZeroMemory(tag); }
    }

    private static async Task<Verification> VerifyPassAsync(Stream input, IKeyWrapper wrapper, string expectedBackupId, CancellationToken ct)
        => await ReadPassAsync(input, Stream.Null, wrapper, expectedBackupId, false, ct);

    private static async Task<Verification> DecryptPassAsync(Stream input, Stream output, IKeyWrapper wrapper, string expectedBackupId, CancellationToken ct)
        => await ReadPassAsync(input, output, wrapper, expectedBackupId, true, ct);

    private static async Task<Verification> ReadPassAsync(Stream input, Stream output, IKeyWrapper wrapper, string expectedBackupId, bool emit, CancellationToken ct)
    {
        if (!await ReadExactAndCompareAsync(input, Magic, ct)) throw new InvalidDataException("Invalid backup format.");
        var headerLength = await ReadUInt32Async(input, ct); if (headerLength == 0 || headerLength > HeaderLimit) throw new InvalidDataException("Invalid header length.");
        var headerBytes = await ReadExactAsync(input, checked((int)headerLength), ct); var header = JsonSerializer.Deserialize<Header>(headerBytes) ?? throw new InvalidDataException("Invalid header.");
        ValidateHeader(header, expectedBackupId);
        var key = wrapper.Unwrap(Convert.FromBase64String(header.WrappedKeyBase64)); if (key.Length != 32) throw new InvalidDataException("Unwrapped key length is invalid.");
        var prefix = Convert.FromBase64String(header.NoncePrefixBase64); if (prefix.Length != 4) throw new InvalidDataException("Nonce prefix is invalid.");
        using var aes = new AesGcm(key, TagSize); var tag = await ReadExactAsync(input, TagSize, ct);
        try
        {
            aes.Decrypt(Nonce(prefix, 0), ReadOnlySpan<byte>.Empty, tag, Span<byte>.Empty, headerBytes);
            ulong expectedSequence = 1, total = 0;
            var plain = new byte[header.ChunkSize];
            try
            {
                while (true)
                {
                    var marker = await ReadExactAsync(input, 8, ct);
                    if (marker.AsSpan().SequenceEqual(EndMagic))
                    {
                        var chunks = await ReadUInt64Async(input, ct); var declaredTotal = await ReadUInt64Async(input, ct); var endTag = await ReadExactAsync(input, TagSize, ct);
                        if (chunks != expectedSequence - 1 || declaredTotal != total) throw new InvalidDataException("Authenticated end counts do not match.");
                        aes.Decrypt(Nonce(prefix, expectedSequence), ReadOnlySpan<byte>.Empty, endTag, Span<byte>.Empty, EndAad(headerBytes, expectedSequence, chunks, declaredTotal));
                        if (input.ReadByte() != -1) throw new InvalidDataException("Trailing bytes after authenticated end.");
                        return new(new HeaderData(header.Scope.BackupId, header.Scope.SourceServerUuid, header.Scope.TenantCode, header.Scope.Database, header.Scope.Host, header.Scope.Port, header.Scope.CertificateThumbprint, header.KeyWrapAlgorithm, header.ChunkSize), checked((long)total), chunks);
                    }
                    var sequence = BinaryPrimitives.ReadUInt64BigEndian(marker); var length = await ReadUInt32Async(input, ct);
                    if (sequence != expectedSequence || length == 0 || length > header.ChunkSize) throw new InvalidDataException("Chunk sequence or length is invalid.");
                    if (expectedSequence > MaxChunkCount) throw new InvalidDataException("Backup exceeds the maximum authenticated chunk count.");
                    var encrypted = await ReadExactAsync(input, checked((int)length), ct); var chunkTag = await ReadExactAsync(input, TagSize, ct);
                    aes.Decrypt(Nonce(prefix, sequence), encrypted, chunkTag, plain.AsSpan(0, (int)length), ChunkAad(headerBytes, sequence, length));
                    if (emit) await output.WriteAsync(plain.AsMemory(0, (int)length), ct);
                    CryptographicOperations.ZeroMemory(plain.AsSpan(0, (int)length)); CryptographicOperations.ZeroMemory(encrypted); CryptographicOperations.ZeroMemory(chunkTag);
                    total = checked(total + length); expectedSequence++;
                }
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(tag); }
    }

    private static void ValidateScope(BackupScope s)
    {
        var production = s.TenantCode == "WEB1" && s.Database == "hrms_web1" && s.Host == "127.0.0.1" && s.Port == 3306;
        var synthetic = s.TenantCode == "SYNTHETIC" && s.Database.StartsWith("hrms_restore_", StringComparison.OrdinalIgnoreCase) && s.Host == "127.0.0.1" && s.Port is >= 34060 and <= 34999 && s.SourceServerUuid == "synthetic-disposable-source";
        if (string.IsNullOrWhiteSpace(s.BackupId) || string.IsNullOrWhiteSpace(s.SourceServerUuid) || (!production && !synthetic) || string.IsNullOrWhiteSpace(s.CertificateThumbprint)) throw new ArgumentException("Backup scope is not an approved production or synthetic shape.");
    }
    private static void ValidateHeader(Header h, string expectedId) { ValidateScope(h.Scope); if (h.Scope.BackupId != expectedId || h.Scope.CertificateThumbprint != h.KeyReference || h.Format != "HRMS-AES256-GCM-STREAM-1" || h.KeyWrapAlgorithm != "RSA-OAEP-SHA256" || h.ChunkSize is < 4096 or > MaxChunkSize) throw new InvalidDataException("Backup header does not match the expected context."); }
    private static void ValidateChunkSize(int n) { if (n is < 4096 or > MaxChunkSize) throw new ArgumentOutOfRangeException(nameof(n)); }
    private static bool LooksSecretLike(string argument) => argument.Contains("password", StringComparison.OrdinalIgnoreCase) || argument.Contains("secret", StringComparison.OrdinalIgnoreCase) || argument.Contains("token", StringComparison.OrdinalIgnoreCase) || argument.Contains("private-key", StringComparison.OrdinalIgnoreCase) || argument.Contains("connection-string", StringComparison.OrdinalIgnoreCase);
    private static byte[] Nonce(byte[] prefix, ulong sequence) { var n = new byte[NonceSize]; prefix.CopyTo(n, 0); BinaryPrimitives.WriteUInt64BigEndian(n.AsSpan(4), sequence); return n; }
    private static byte[] ChunkAad(byte[] header, ulong sequence, uint length) => header.Concat(BitConverter.GetBytes(sequence).Reverse()).Concat(BitConverter.GetBytes(length).Reverse()).ToArray();
    private static byte[] EndAad(byte[] header, ulong sequence, ulong chunks, ulong total) => header.Concat(BitConverter.GetBytes(sequence).Reverse()).Concat(BitConverter.GetBytes(chunks).Reverse()).Concat(BitConverter.GetBytes(total).Reverse()).ToArray();
    private static async Task WriteUInt32Async(Stream s, uint v, CancellationToken ct) => await s.WriteAsync(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(v)), ct);
    private static async Task WriteUInt64Async(Stream s, ulong v, CancellationToken ct) => await s.WriteAsync(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(v)), ct);
    private static async Task<uint> ReadUInt32Async(Stream s, CancellationToken ct) => BinaryPrimitives.ReadUInt32BigEndian(await ReadExactAsync(s, 4, ct));
    private static async Task<ulong> ReadUInt64Async(Stream s, CancellationToken ct) => BinaryPrimitives.ReadUInt64BigEndian(await ReadExactAsync(s, 8, ct));
    private static async Task<byte[]> ReadExactAsync(Stream s, int length, CancellationToken ct) { var b = new byte[length]; var offset = 0; while (offset < length) { var n = await s.ReadAsync(b.AsMemory(offset, length - offset), ct); if (n == 0) throw new EndOfStreamException("Backup stream is truncated."); offset += n; } return b; }
    private static async Task<bool> ReadExactAndCompareAsync(Stream s, byte[] expected, CancellationToken ct) { var actual = await ReadExactAsync(s, expected.Length, ct); return actual.AsSpan().SequenceEqual(expected); }
    private static void TryDeleteFile(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
    private static void TryDeleteDirectory(string p) { try { if (Directory.Exists(p)) Directory.Delete(p, true); } catch { } }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class WindowsAcl
{
    internal static void ProvisionSyntheticRestrictedDirectory(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Synthetic ACL fixtures require Windows.");
        if (!Directory.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Synthetic ACL directory must already exist and cannot be a reparse point.");
        RunIcacls(path, "remove inherited ACL entries", "/inheritance:r");
        RunIcacls(path, "apply restricted directory grants", "/grant:r", "*" + CurrentSid() + ":(OI)(CI)F", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F");
        VerifyDirectory(path);
    }

    internal static void ProvisionSyntheticRestrictedFile(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Synthetic ACL fixtures require Windows.");
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Synthetic ACL file must already exist and cannot be a reparse point.");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
        var security = new FileSecurity(); security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { new SecurityIdentifier(CurrentSid()), new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") }) security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
        VerifyFile(path);
    }

    internal static void ProvisionSyntheticBroadFile(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Synthetic ACL fixtures require Windows.");
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Synthetic ACL file must already exist and cannot be a reparse point.");
        var security = new FileSecurity(); security.SetAccessRuleProtection(true, false); security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-1-0"), FileSystemRights.FullControl, AccessControlType.Allow)); new FileInfo(path).SetAccessControl(security);
    }

    private static string CurrentSid() => (WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Current Windows identity unavailable.")).Value;
    private static void RunIcacls(string path, string operation, params string[] arguments)
    {
        var start = new ProcessStartInfo { FileName = Path.Combine(Environment.SystemDirectory, "icacls.exe"), UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add(path); foreach (var argument in arguments) start.ArgumentList.Add(argument);
        RunBoundedProcessAsync(start, TimeSpan.FromSeconds(15), "Synthetic ACL operation: " + operation).GetAwaiter().GetResult();
    }

    internal static async Task AssertSyntheticTimeoutHandlingAsync()
    {
        var start = new ProcessStartInfo { FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"), UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-Command"); start.ArgumentList.Add("Start-Sleep -Seconds 30");
        try { await RunBoundedProcessAsync(start, TimeSpan.FromMilliseconds(250), "Synthetic timeout regression"); throw new Exception("Synthetic timeout regression did not time out."); }
        catch (TimeoutException) { }
    }

    private static async Task RunBoundedProcessAsync(ProcessStartInfo start, TimeSpan timeout, string operation)
    {
        var stopwatch = Stopwatch.StartNew(); Console.WriteLine(operation + " starting.");
        using var process = Process.Start(start) ?? throw new InvalidOperationException(operation + " process did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var wait = process.WaitForExitAsync();
        if (await Task.WhenAny(wait, Task.Delay(timeout)) != wait)
        {
            var terminated = await TerminateProcessAsync(process, TimeSpan.FromSeconds(2));
            if (!terminated) throw new TimeoutException(operation + " exceeded its timeout and the child process did not terminate within the cleanup bound.");
            try { await Task.WhenAny(Task.WhenAll(stdout, stderr), Task.Delay(TimeSpan.FromSeconds(2))); } catch { }
            throw new TimeoutException(operation + " exceeded its timeout after " + stopwatch.Elapsed.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " seconds.");
        }
        await wait; await Task.WhenAll(stdout, stderr);
        Console.WriteLine(operation + " completed in " + stopwatch.Elapsed.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " seconds.");
        if (process.ExitCode != 0) throw new InvalidOperationException(operation + " failed.");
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

    public static void ProtectDirectory(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Production publication requires Windows ACL enforcement.");
        var current = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Current Windows identity unavailable.");
        var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { current, new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") }) security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security); VerifyDirectory(path);
    }

    public static void ProtectFile(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Production publication requires Windows ACL enforcement.");
        var current = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Current Windows identity unavailable.");
        var security = new FileSecurity(); security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { current, new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") }) security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security); VerifyFile(path);
    }

    private static void VerifyDirectory(string path)
    {
        var s = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner); var current = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Current Windows identity unavailable."); var allowed = new[] { current, new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") }; var rules = s.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (!s.AreAccessRulesProtected || rules.Length != allowed.Length || rules.Any(r => r.IsInherited || r.AccessControlType != AccessControlType.Allow || !allowed.Contains((SecurityIdentifier)r.IdentityReference) || (r.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl) || allowed.Any(sid => !rules.Any(r => sid.Equals(r.IdentityReference)))) throw new UnauthorizedAccessException("Backup directory ACL is not restricted to operator, SYSTEM, and Administrators.");
    }
    private static void VerifyFile(string path)
    {
        var s = new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner); var current = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Current Windows identity unavailable."); var allowed = new[] { current, new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") }; var rules = s.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (!s.AreAccessRulesProtected || rules.Length != allowed.Length || rules.Any(r => r.IsInherited || r.AccessControlType != AccessControlType.Allow || !allowed.Contains((SecurityIdentifier)r.IdentityReference) || (r.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl) || allowed.Any(sid => !rules.Any(r => sid.Equals(r.IdentityReference)))) throw new UnauthorizedAccessException("Backup file ACL is not restricted to operator, SYSTEM, and Administrators.");
    }
    internal static void VerifyDirectoryRestricted(string path) => VerifyDirectory(path);
    internal static void VerifyFileRestricted(string path) => VerifyFile(path);
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class SelfTests
{
    public static async Task RunAsync()
    {
        await MySqlSnapshotTests.RunAsync();
        ConnectorSnapshotSession.ValidateGrants(new[] { "GRANT USAGE ON *.* TO 'fixture'@'127.0.0.1'", "GRANT SELECT, SHOW VIEW ON `hrms_restore_synthetic_fixture`.* TO 'fixture'@'127.0.0.1'", "GRANT BACKUP_ADMIN ON *.* TO 'fixture'@'127.0.0.1'" }, "hrms_restore_synthetic_fixture");
        AssertFailsSync(() => ConnectorSnapshotSession.ValidateGrants(new[] { "GRANT ALL PRIVILEGES ON *.* TO 'root'@'localhost'" }, "hrms_restore_synthetic_fixture"), "admin transport account");
        AssertFailsSync(() => ConnectorSnapshotSession.ValidateGrants(new[] { "GRANT SELECT ON `hrms_restore_synthetic_fixture`.* TO 'fixture'@'127.0.0.1'" }, "hrms_restore_synthetic_fixture"), "missing fence privilege");
        AssertFailsSync(() => ConnectorSnapshotSession.ValidateOptions(new MySql.Data.MySqlClient.MySqlConnectionStringBuilder { Server = "127.0.0.1", Port = 3306, Database = "hrms_anevra01" }, "uuid", Guid.NewGuid().ToString()), "live transport endpoint");
        var inventory = new MySqlObjectInventory("synthetic", "source", "snapshot", new[] {
            new MySqlInventoryObject(MySqlObjectKind.DatabaseSettings, "settings", new string('A', 64)),
            new MySqlInventoryObject(MySqlObjectKind.Table, "parent", new string('B', 64)),
            new MySqlInventoryObject(MySqlObjectKind.Data, "parent", new string('C', 64)) });
        MySqlInventoryComparison.RequireExact(inventory, inventory, false);
        MySqlInventoryComparison.RequireExact(inventory, inventory with { ServerUuid = "isolated" }, true);
        AssertFailsSync(() => MySqlInventoryComparison.RequireExact(inventory, inventory with { ServerUuid = "wrong" }, false), "inventory identity mismatch");
        AssertFailsSync(() => MySqlInventoryComparison.RequireExact(inventory, inventory with { SnapshotId = "interrupted" }, false), "inventory snapshot mismatch");
        AssertFailsSync(() => MySqlInventoryComparison.RequireExact(inventory, inventory with { Objects = inventory.Objects.Take(2).ToArray() }, false), "incomplete table data export");
        AssertFailsSync(() => MySqlInventoryComparison.Validate(inventory with { Objects = inventory.Objects.Append(new MySqlInventoryObject((MySqlObjectKind)999, "unsupported", new string('D', 64))).ToArray() }), "unsupported inventory object");
        var anevra = new AnevraBackupEvidence(Guid.Parse("f92b6b9a-512a-42b2-b653-907cc2c1f70e"), "ANEVRA01", "hrms_anevra01", "427ae1f9-8277-11f1-8100-e0d55d3beb5a", "VERIFY_IDENTITY", true, true, true, true, true, true, true, true, true, true, true);
        AnevraBackupBoundary.Validate(anevra);
        foreach (var invalid in new[] { anevra with { AuthorizationVerified = false }, anevra with { GrantsVerified = false }, anevra with { RouteVerified = false }, anevra with { TlsMode = "REQUIRED" }, anevra with { ServerUuid = "wrong" }, anevra with { Database = "hrms_web1" }, anevra with { InventoryComplete = false }, anevra with { TablesAndData = false }, anevra with { Views = false }, anevra with { Triggers = false }, anevra with { Routines = false }, anevra with { Events = false }, anevra with { Constraints = false }, anevra with { Indexes = false } })
            AssertFailsSync(() => AnevraBackupBoundary.Validate(invalid), "ANEVRA01 bypass or incomplete coverage");
        AssertFailsSync(AnevraBackupBoundary.RejectUnimplementedExecution, "unimplemented ANEVRA01 execution");
        var longInstanceId = "hrms-synthetic-" + new string('x', 200); var sourceAccount = WindowsMySqlIsolatedInstanceProvisioner.CreateDisposableAccountName("source", longInstanceId); var restoreAccount = WindowsMySqlIsolatedInstanceProvisioner.CreateDisposableAccountName("restore", longInstanceId); var otherSourceAccount = WindowsMySqlIsolatedInstanceProvisioner.CreateDisposableAccountName("source", longInstanceId + "-other"); var sourceLoginPath = WindowsMySqlIsolatedInstanceProvisioner.CreateDisposableLoginPath("source", longInstanceId); var restoreLoginPath = WindowsMySqlIsolatedInstanceProvisioner.CreateDisposableLoginPath("restore", longInstanceId); if (sourceAccount.Length > 32 || restoreAccount.Length > 32 || sourceLoginPath.Length > 32 || restoreLoginPath.Length > 32 || sourceAccount == restoreAccount || sourceAccount == otherSourceAccount || sourceLoginPath == restoreLoginPath || !sourceAccount.StartsWith("hrms_source_", StringComparison.Ordinal) || !restoreAccount.StartsWith("hrms_restore_", StringComparison.Ordinal)) throw new Exception("Disposable MySQL username/login-path length or uniqueness regression failed.");
        var optionFileCaPath = Path.Combine(Path.GetTempPath(), "hrms-self-test-ca.pem"); var optionFile = WindowsMySqlIsolatedInstanceProvisioner.BuildProtectedClientOptionFile("127.0.0.1", 34060, sourceAccount, "synthetic-option-password", optionFileCaPath); var restoreConnectionArguments = WindowsMySqlIsolatedInstanceProvisioner.BuildOptionFileConnectionArguments("restore-client.cnf", optionFileCaPath, "hrms_restore_synthetic"); var identityProbeArguments = WindowsMySqlIsolatedInstanceProvisioner.BuildOptionFileIdentityProbeArguments("restore-client.cnf", "127.0.0.1", 34060, optionFileCaPath); if (!optionFile.Contains("ssl-mode=VERIFY_IDENTITY", StringComparison.Ordinal) || !optionFile.Contains("ssl-ca=" + WindowsMySqlIsolatedInstanceProvisioner.ToMySqlOptionFilePath(optionFileCaPath), StringComparison.Ordinal) || !optionFile.Contains("user=" + sourceAccount, StringComparison.Ordinal) || !optionFile.Contains("password=synthetic-option-password", StringComparison.Ordinal) || !restoreConnectionArguments.Contains("--defaults-extra-file=restore-client.cnf", StringComparer.Ordinal) || !restoreConnectionArguments.Contains("--ssl-mode=VERIFY_IDENTITY", StringComparer.Ordinal) || !restoreConnectionArguments.Contains("--ssl-ca=" + optionFileCaPath, StringComparer.Ordinal) || !identityProbeArguments.Contains("--defaults-extra-file=restore-client.cnf", StringComparer.Ordinal) || !identityProbeArguments.Contains("--ssl-mode=VERIFY_IDENTITY", StringComparer.Ordinal) || restoreConnectionArguments.Any(x => x.Contains("password", StringComparison.OrdinalIgnoreCase)) || identityProbeArguments.Any(x => x.Contains("password", StringComparison.OrdinalIgnoreCase))) throw new Exception("Disposable protected option-file TLS or password-redaction regression failed.");
        using var rsa = RSA.Create(2048); var request = new CertificateRequest("CN=HRMS synthetic backup test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var wrap = new RsaCertificateKeyWrapper(cert, true); var scope = new BackupScope("synthetic-" + Guid.NewGuid().ToString("N"), "synthetic-server", "WEB1", "hrms_web1", "127.0.0.1", 3306, wrap.KeyReference);
        var root = Path.Combine(Path.GetTempPath(), "hrms-backup-tests-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); string? ownerFixtureRoot = null; var artifact = Path.Combine(root, "backup.hrb");
        try
        {
            Console.WriteLine("Self-test stage: encrypted archive and restore");
            var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("synthetic backup data\n", 1000))); await using (var input = new MemoryStream(data)) await BackupArchive.PublishAsync(input, artifact, scope, wrap, 4096, default, null, false);
            await using var output = new MemoryStream(); var verification = await BackupArchive.VerifyAndDecryptAsync(artifact, output, wrap, scope.BackupId); if (!output.ToArray().AsSpan().SequenceEqual(data) || verification.PlaintextLength != data.Length) throw new Exception("Round-trip test failed.");
            var syntheticScope = new BackupScope("synthetic-fixture-" + Guid.NewGuid().ToString("N"), "synthetic-disposable-source", "SYNTHETIC", "hrms_restore_synthetic", "127.0.0.1", 34060, wrap.KeyReference); var syntheticArtifact = Path.Combine(root, "synthetic-fixture.hrb"); await BackupArchive.PublishAsync(new MemoryStream(Encoding.UTF8.GetBytes("CREATE TABLE synthetic_fixture (id INT PRIMARY KEY);\nINSERT INTO synthetic_fixture VALUES (1);\n")), syntheticArtifact, syntheticScope, wrap, 4096, default, null, false); await BackupArchive.VerifyAsync(syntheticArtifact, wrap, syntheticScope.BackupId);
            var emptyArtifact = Path.Combine(root, "empty.hrb"); await BackupArchive.PublishAsync(new MemoryStream(), emptyArtifact, scope with { BackupId = scope.BackupId + "-empty" }, wrap, 4096, default, null, false); await BackupArchive.VerifyAndDecryptAsync(emptyArtifact, Stream.Null, wrap, scope.BackupId + "-empty");
            var partialArtifact = Path.Combine(root, "partial.hrb"); await BackupArchive.PublishAsync(new ChunkedReadStream(data), partialArtifact, scope with { BackupId = scope.BackupId + "-partial" }, wrap, 4096, default, null, false); await BackupArchive.VerifyAndDecryptAsync(partialArtifact, Stream.Null, wrap, scope.BackupId + "-partial");
            var restoreArtifact = Path.Combine(root, "restore.hrb"); var restoreScope = scope with { BackupId = scope.BackupId + "-restore" }; await BackupArchive.PublishAsync(new MemoryStream(data), restoreArtifact, restoreScope, wrap, 4096, default, null, false);
            var restoreTarget = new SyntheticRestoreTarget(new IsolatedTargetIdentity("synthetic-instance", "127.0.0.1", 34062, "synthetic_restore", "synthetic-restore-server", Path.Combine(root, "restore-datadir"), "synthetic-owner", true, true, true));
            var restoreAdapter = new IsolatedMySqlRestoreAdapter(new IsolatedRestorePolicy("synthetic-instance", "127.0.0.1", 34062, "synthetic_restore", "synthetic-owner", "live-server", Path.Combine(root, "live-datadir")));
            await restoreAdapter.RestoreAsync(restoreArtifact, wrap, restoreScope.BackupId, restoreTarget); if (!restoreTarget.Started || !restoreTarget.Completed || !restoreTarget.Bytes.SequenceEqual(data)) throw new Exception("Synthetic isolated restore test failed.");
            var sqlData = Encoding.UTF8.GetBytes("SET NAMES utf8mb4;\nCREATE TABLE parent (id INT PRIMARY KEY, name VARCHAR(64) NOT NULL, UNIQUE KEY uq_parent_name (name)) ENGINE=InnoDB;\nCREATE TABLE child (id INT PRIMARY KEY, parent_id INT NOT NULL, INDEX ix_child_parent (parent_id), CONSTRAINT fk_child_parent FOREIGN KEY (parent_id) REFERENCES parent(id)) ENGINE=InnoDB;\nINSERT INTO parent VALUES (1, 'synthetic');\nINSERT INTO child VALUES (10, 1);\n");
            var sqlScope = scope with { BackupId = scope.BackupId + "-sql" }; var sqlArtifact = Path.Combine(root, "sql.hrb"); await BackupArchive.PublishAsync(new MemoryStream(sqlData), sqlArtifact, sqlScope, wrap, 4096, default, null, false); var sqlTarget = new SyntheticRestoreTarget(restoreTarget.Identity); await restoreAdapter.RestoreAsync(sqlArtifact, wrap, sqlScope.BackupId, sqlTarget); if (!SHA256.HashData(sqlTarget.Bytes).AsSpan().SequenceEqual(SHA256.HashData(sqlData)) || !sqlTarget.Completed) throw new Exception("Synthetic SQL fixture restore verification failed.");
            var unsafeArtifact = Path.Combine(root, "unsafe-sql.hrb"); var unsafeScope = scope with { BackupId = scope.BackupId + "-unsafe" }; await BackupArchive.PublishAsync(new MemoryStream(Encoding.UTF8.GetBytes("CREATE DATABASE other_schema;\n")), unsafeArtifact, unsafeScope, wrap, 4096, default, null, false); var unsafeTarget = new SyntheticRestoreTarget(restoreTarget.Identity); await AssertFailsAsync(() => restoreAdapter.RestoreAsync(unsafeArtifact, wrap, unsafeScope.BackupId, unsafeTarget), "unsafe cross-schema SQL"); if (unsafeTarget.Started) throw new Exception("Unsafe SQL started an isolated restore.");
            var versionedCommentArtifact = Path.Combine(root, "versioned-comment.hrb"); var versionedScope = scope with { BackupId = scope.BackupId + "-versioned" }; await BackupArchive.PublishAsync(new MemoryStream(Encoding.UTF8.GetBytes("/*!80000 CREATE DATABASE other_schema */;\n")), versionedCommentArtifact, versionedScope, wrap, 4096, default, null, false); var versionedTarget = new SyntheticRestoreTarget(restoreTarget.Identity); await AssertFailsAsync(() => restoreAdapter.RestoreAsync(versionedCommentArtifact, wrap, versionedScope.BackupId, versionedTarget), "versioned executable comment"); if (versionedTarget.Started) throw new Exception("Versioned executable comment started an isolated restore.");
            var wrongTarget = new SyntheticRestoreTarget(restoreTarget.Identity with { Database = "hrms_web1" }); await AssertFailsAsync(() => restoreAdapter.RestoreAsync(restoreArtifact, wrap, restoreScope.BackupId, wrongTarget), "wrong restore destination"); if (wrongTarget.Started) throw new Exception("Wrong restore target was started.");
            var restoreBytes = await File.ReadAllBytesAsync(restoreArtifact); await File.WriteAllBytesAsync(restoreArtifact, restoreBytes[..^1]); var interruptedTarget = new SyntheticRestoreTarget(restoreTarget.Identity); await AssertFailsAsync(() => restoreAdapter.RestoreAsync(restoreArtifact, wrap, restoreScope.BackupId, interruptedTarget), "partial restore artifact"); if (interruptedTarget.Started || interruptedTarget.Cleaned) throw new Exception("Partial artifact started or cleaned a target before authentication."); await File.WriteAllBytesAsync(restoreArtifact, restoreBytes);
            var failingTarget = new SyntheticRestoreTarget(restoreTarget.Identity) { FailCompletion = true }; await AssertFailsAsync(() => restoreAdapter.RestoreAsync(restoreArtifact, wrap, restoreScope.BackupId, failingTarget), "restore completion failure"); if (!failingTarget.Cleaned) throw new Exception("Restore cleanup test failed.");
            var mysqlBin = @"C:\Program Files\MySQL\MySQL Server 8.0\bin"; var provisioning = new WindowsMySqlProvisioningOptions("synthetic-isolated", "127.0.0.1", 34063, "hrms_restore_synthetic", "synthetic-owner", Path.Combine(root, "new-datadir"), @"C:\Program Files\MySQL\MySQL Server 8.0", Path.Combine(mysqlBin, "mysqld.exe"), Path.Combine(mysqlBin, "mysql.exe"), Path.Combine(mysqlBin, "mysqladmin.exe"), "live-server-uuid", Path.Combine(root, "live-datadir")); WindowsMySqlIsolatedInstanceProvisioner.ValidateOptions(provisioning, false); AssertFailsSync(() => WindowsMySqlIsolatedInstanceProvisioner.ValidateOptions(provisioning with { Port = 3306 }, false), "production port"); AssertFailsSync(() => WindowsMySqlIsolatedInstanceProvisioner.ValidateOptions(provisioning with { Database = "hrms_web1" }, false), "production database"); var emptyInitializationData = Path.Combine(root, "empty-initialization-datadir"); Directory.CreateDirectory(emptyInitializationData); WindowsMySqlIsolatedInstanceProvisioner.EnsureEmptyDatadirForInitialization(emptyInitializationData); File.WriteAllText(Path.Combine(emptyInitializationData, "preinit-marker.txt"), "must reject"); AssertFailsSync(() => WindowsMySqlIsolatedInstanceProvisioner.EnsureEmptyDatadirForInitialization(emptyInitializationData), "non-empty initialization datadir"); var caPath = Path.Combine(root, "test-ca.pem"); var serverConfig = WindowsMySqlIsolatedInstanceProvisioner.BuildServerConfiguration(Path.Combine(root, "mysql-data"), 34063, "127.0.0.1", caPath, Path.Combine(root, "server-cert.pem"), Path.Combine(root, "server-key.pem")); var serverLines = serverConfig.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None); var serverBytes = WindowsMySqlIsolatedInstanceProvisioner.EncodeMySqlOptionFile(serverConfig); var bootstrapArgs = WindowsMySqlIsolatedInstanceProvisioner.RootBootstrapArguments(caPath, 34063); if (serverLines[0] != "[mysqld]" || serverBytes.Length < 3 || serverBytes[0] == 0xEF || serverBytes[1] == 0xBB || serverBytes[2] == 0xBF || !serverConfig.Contains("datadir=" + WindowsMySqlIsolatedInstanceProvisioner.ToMySqlOptionFilePath(Path.Combine(root, "mysql-data")), StringComparison.Ordinal) || !serverConfig.Contains("port=34063", StringComparison.Ordinal) || !serverConfig.Contains("bind-address=127.0.0.1", StringComparison.Ordinal) || serverConfig.Contains("skip-name-resolve", StringComparison.Ordinal) || !serverConfig.Contains("require_secure_transport=ON", StringComparison.Ordinal) || !serverConfig.Contains("ssl-ca=" + WindowsMySqlIsolatedInstanceProvisioner.ToMySqlOptionFilePath(caPath), StringComparison.Ordinal) || serverConfig.Contains("ssl-ca=" + Path.Combine(root, "test-ca.pem"), StringComparison.Ordinal) || !bootstrapArgs.Contains("--protocol=TCP", StringComparer.Ordinal) || !bootstrapArgs.Contains("--host=localhost", StringComparer.Ordinal) || !bootstrapArgs.Contains("--ssl-mode=VERIFY_IDENTITY", StringComparer.Ordinal) || !bootstrapArgs.Contains("--ssl-ca=" + caPath, StringComparer.Ordinal) || bootstrapArgs.Contains("--protocol=PIPE", StringComparer.Ordinal)) throw new Exception("Complete MySQL option-file or secure root bootstrap regression failed."); var startupDiagnostic = WindowsMySqlIsolatedInstanceProvisioner.FormatStartupExitDiagnostic(1, Path.Combine(root, "isolated.my.ini"), "password=synthetic-secret", "", "TLS key load failed"); if (!startupDiagnostic.Contains("utility=mysqld.exe", StringComparison.Ordinal) || !startupDiagnostic.Contains("operation=start disposable server", StringComparison.Ordinal) || !startupDiagnostic.Contains("exit_code=1", StringComparison.Ordinal) || !startupDiagnostic.Contains("diagnostic_log=TLS key load failed", StringComparison.Ordinal) || startupDiagnostic.Contains("synthetic-secret", StringComparison.Ordinal)) throw new Exception("Early server-exit diagnostics regression failed.");
            var ownerParent = @"D:\HRMS-Synthetic-Test";
            if (!Directory.Exists(ownerParent)) throw new UnauthorizedAccessException($"The verified synthetic ACL root is missing: {ownerParent}");
            WindowsAcl.VerifyDirectoryRestricted(ownerParent);
            var cliRoot = Path.Combine(ownerParent, "owner-fixture-" + Guid.NewGuid().ToString("N"));
            try { Directory.CreateDirectory(cliRoot); } catch (Exception ex) { throw new UnauthorizedAccessException($"The verified synthetic ACL root is not writable; refusing an inherited-ACL fallback: {ownerParent}", ex); }
            ownerFixtureRoot = cliRoot;
            var cliValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["dry-run"] = "true", ["synthetic-only"] = "true", ["test-root"] = cliRoot, ["datadir"] = Path.Combine(cliRoot, "instance"), ["live-datadir"] = Path.Combine(root, "live-sentinel"), ["port"] = "34060", ["instance-id"] = "cli-synthetic", ["database"] = "hrms_restore_cli", ["owner-id"] = "cli-owner", ["base-dir"] = @"C:\Program Files\MySQL\MySQL Server 8.0", ["mysql-bin"] = mysqlBin, ["live-server-uuid"] = "cli-live-uuid" };
            var cliPlan = DisposableIntegrationHarness.ValidateDryRun(cliValues); if (cliPlan.Provisioning.LoginFilePath is null || !cliPlan.Provisioning.LoginFilePath.StartsWith(cliPlan.Provisioning.DataDirectory, StringComparison.OrdinalIgnoreCase)) throw new Exception("CLI login-path isolation test failed."); AssertFailsSync(() => DisposableIntegrationHarness.ValidateExecutionGate(cliValues), "missing execution authorization"); AssertFailsSync(() => DisposableIntegrationHarness.ValidateDryRun(new Dictionary<string, string>(cliValues) { ["datadir"] = Path.Combine(cliRoot, "..", "outside") }), "path traversal"); Directory.CreateDirectory(Path.Combine(cliRoot, "existing")); AssertFailsSync(() => DisposableIntegrationHarness.ValidateDryRun(new Dictionary<string, string>(cliValues) { ["datadir"] = Path.Combine(cliRoot, "existing") }), "existing datadir"); var occupied = new TcpListener(IPAddress.Loopback, 34061); occupied.Start(); try { AssertFailsSync(() => DisposableIntegrationHarness.ValidateDryRun(new Dictionary<string, string>(cliValues) { ["port"] = "34061" }), "occupied port"); } finally { occupied.Stop(); }
            Console.WriteLine("Self-test stage: ACL subprocess timeout handling"); await WindowsAcl.AssertSyntheticTimeoutHandlingAsync();
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"); await AssertFailsAsync(() => WindowsMySqlIsolatedInstanceProvisioner.RunAsync(powershell, new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 5" }, null, CancellationToken.None, "isolated utility timeout", timeout: TimeSpan.FromMilliseconds(250)), "isolated utility timeout");
            try
            {
                await WindowsMySqlIsolatedInstanceProvisioner.RunAsync(powershell, new[] { "-NoProfile", "-Command", "[Console]::Error.WriteLine('password=synthetic-secret'); exit 17" }, null, CancellationToken.None, "utility diagnostics regression");
                throw new Exception("Utility diagnostics regression did not fail.");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("utility=powershell.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!ex.Message.Contains("operation=utility diagnostics regression", StringComparison.Ordinal) || !ex.Message.Contains("exit_code=17", StringComparison.Ordinal) || !ex.Message.Contains("password=<redacted>", StringComparison.Ordinal) || ex.Message.Contains("synthetic-secret", StringComparison.Ordinal)) throw new Exception("Utility diagnostics regression did not identify and sanitize the failure details.");
            }
            var diagnosticLog = Path.Combine(root, "utility-diagnostics.log");
            try
            {
                var command = $"Set-Content -LiteralPath '{diagnosticLog}' -Value 'initialization failed; password=synthetic-secret'; exit 23";
                await WindowsMySqlIsolatedInstanceProvisioner.RunAsync(powershell, new[] { "-NoProfile", "-Command", command }, null, CancellationToken.None, "initialization log diagnostics regression", diagnosticLog);
                throw new Exception("Initialization log diagnostics regression did not fail.");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("utility=powershell.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!ex.Message.Contains("operation=initialization log diagnostics regression", StringComparison.Ordinal) || !ex.Message.Contains("exit_code=23", StringComparison.Ordinal) || !ex.Message.Contains("diagnostic_log=initialization failed; password=<redacted>", StringComparison.Ordinal) || ex.Message.Contains("synthetic-secret", StringComparison.Ordinal)) throw new Exception("Initialization log diagnostics regression did not capture and sanitize the diagnostic log.");
            }
            var fileAclProbe = Path.Combine(cliRoot, "file-acl-probe.json"); File.WriteAllText(fileAclProbe, "synthetic"); WindowsAcl.ProvisionSyntheticRestrictedFile(fileAclProbe); Console.WriteLine("Self-test stage: native file ACL fixture PASS");
            Console.WriteLine("Self-test stage: owner-authorization ACL fixture"); WindowsAcl.ProvisionSyntheticRestrictedDirectory(cliRoot);
            var ownerSid = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("Synthetic owner SID unavailable.");
            var ownerRecord = new OwnerAuthorizationRecord(true, Guid.NewGuid().ToString(), ownerSid, Environment.MachineName, "synthetic-disposable-mysql-test", "synthetic-only", cliPlan.TestRoot, cliPlan.Provisioning.DataDirectory, cliPlan.Provisioning.Port, cliPlan.Provisioning.InstanceId, cliPlan.Provisioning.Database, DateTimeOffset.UtcNow.AddMinutes(5), cliPlan.Provisioning.OwnerId);
            var ownerAuth = Path.Combine(cliRoot, "owner-authorization.json");
            File.WriteAllText(ownerAuth, JsonSerializer.Serialize(ownerRecord)); WindowsAcl.ProvisionSyntheticRestrictedFile(ownerAuth);
            if (OwnerAuthorization.Validate(ownerAuth, cliPlan, consume: false).AuthorizationId != ownerRecord.AuthorizationId) throw new Exception("Owner authorization validation failed.");
            _ = OwnerAuthorization.Validate(ownerAuth, cliPlan, consume: true); AssertFailsSync(() => OwnerAuthorization.Validate(ownerAuth, cliPlan, consume: false), "replayed owner authorization");
            foreach (var invalid in new[]
            {
                ownerRecord with { AuthorizationId = Guid.NewGuid().ToString(), ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1) },
                ownerRecord with { AuthorizationId = Guid.NewGuid().ToString(), OwnerSid = "S-1-5-21-invalid" },
                ownerRecord with { AuthorizationId = Guid.NewGuid().ToString(), MachineName = "UNEXPECTED-MACHINE" },
                ownerRecord with { AuthorizationId = Guid.NewGuid().ToString(), DataDirectory = Path.Combine(cliPlan.TestRoot, "different-datadir") },
                ownerRecord with { AuthorizationId = Guid.NewGuid().ToString(), CleanupOwner = "UNEXPECTED-CLEANUP-OWNER" },
                ownerRecord with { AuthorizationId = Guid.NewGuid().ToString(), Database = "hrms_web1" },
                ownerRecord with { AuthorizationId = Guid.NewGuid().ToString(), Port = 3306 }
            })
            {
                var invalidPath = Path.Combine(cliRoot, "invalid-" + invalid.AuthorizationId + ".json"); File.WriteAllText(invalidPath, JsonSerializer.Serialize(invalid)); WindowsAcl.ProvisionSyntheticRestrictedFile(invalidPath); AssertFailsSync(() => OwnerAuthorization.Validate(invalidPath, cliPlan, consume: false), "invalid owner authorization");
            }
            var aclPath = Path.Combine(cliRoot, "invalid-acl.json"); File.WriteAllText(aclPath, JsonSerializer.Serialize(ownerRecord with { AuthorizationId = Guid.NewGuid().ToString() })); WindowsAcl.ProvisionSyntheticBroadFile(aclPath); AssertFailsSync(() => OwnerAuthorization.Validate(aclPath, cliPlan, consume: false), "unrestricted owner authorization");
            var cleanupRoot = Path.Combine(root, "cleanup-mismatch"); var cleanupData = Path.Combine(cleanupRoot, "datadir"); Directory.CreateDirectory(cleanupData); var cleanupMarker = Path.Combine(cleanupRoot, ".hrms-isolated-owner-" + cliPlan.Provisioning.InstanceId + ".json"); File.WriteAllText(cleanupMarker, JsonSerializer.Serialize(new { InstanceId = "wrong", OwnerId = "synthetic-owner", Database = cliPlan.Provisioning.Database, Port = cliPlan.Provisioning.Port, CreatedUtc = DateTimeOffset.UtcNow })); await AssertFailsAsync(() => WindowsMySqlIsolatedInstanceProvisioner.CleanupOwnedDatadirAsync(cleanupData, cleanupMarker, null, cliPlan.Provisioning.InstanceId, cliPlan.Provisioning.OwnerId, cliPlan.Provisioning.Database, cliPlan.Provisioning.Port, cliPlan.Provisioning.MysqldPath), "cleanup ownership mismatch"); var unownedRoot = Path.Combine(root, "cleanup-unowned"); var unownedData = Path.Combine(unownedRoot, "datadir"); Directory.CreateDirectory(unownedData); File.WriteAllText(Path.Combine(unownedData, "unowned.txt"), "must remain"); var unownedMarker = Path.Combine(unownedRoot, ".hrms-isolated-owner-" + cliPlan.Provisioning.InstanceId + ".json"); await AssertFailsAsync(() => WindowsMySqlIsolatedInstanceProvisioner.CleanupOwnedDatadirAsync(unownedData, unownedMarker, null, cliPlan.Provisioning.InstanceId, cliPlan.Provisioning.OwnerId, cliPlan.Provisioning.Database, cliPlan.Provisioning.Port, cliPlan.Provisioning.MysqldPath), "unowned datadir cleanup"); if (!Directory.Exists(unownedData)) throw new Exception("Unowned datadir was deleted."); var lockedRoot = Path.Combine(root, "cleanup-locked"); var lockedData = Path.Combine(lockedRoot, "datadir"); Directory.CreateDirectory(lockedData); var lockedMarker = Path.Combine(lockedRoot, ".hrms-isolated-owner-" + cliPlan.Provisioning.InstanceId + ".json"); File.WriteAllText(lockedMarker, JsonSerializer.Serialize(new { InstanceId = cliPlan.Provisioning.InstanceId, OwnerId = cliPlan.Provisioning.OwnerId, Database = cliPlan.Provisioning.Database, Port = cliPlan.Provisioning.Port, CreatedUtc = DateTimeOffset.UtcNow })); var lockedFile = new FileStream(Path.Combine(lockedData, "#ib_redo5"), FileMode.Create, FileAccess.ReadWrite, FileShare.Read); try { await AssertFailsAsync(() => WindowsMySqlIsolatedInstanceProvisioner.CleanupOwnedDatadirAsync(lockedData, lockedMarker, null, cliPlan.Provisioning.InstanceId, cliPlan.Provisioning.OwnerId, cliPlan.Provisioning.Database, cliPlan.Provisioning.Port, cliPlan.Provisioning.MysqldPath, 2, TimeSpan.FromMilliseconds(10)), "locked datadir cleanup"); if (!Directory.Exists(lockedData)) throw new Exception("Locked datadir was deleted while its file handle was open."); } finally { lockedFile.Dispose(); } await WindowsMySqlIsolatedInstanceProvisioner.CleanupOwnedDatadirAsync(lockedData, lockedMarker, null, cliPlan.Provisioning.InstanceId, cliPlan.Provisioning.OwnerId, cliPlan.Provisioning.Database, cliPlan.Provisioning.Port, cliPlan.Provisioning.MysqldPath);
            var sourcePolicy = new MySqlSourceInvocationPolicy("127.0.0.1", 3306, "synthetic_source", "synthetic-readonly");
            MySqlSourceInvocation.Validate(Path.Combine(mysqlBin, "mysqldump.exe"), new[] { "--single-transaction", "--quick", "--skip-comments", "--skip-triggers", "--login-path=synthetic-readonly", "--host=127.0.0.1", "--port=3306", "--ssl-mode=VERIFY_IDENTITY", "synthetic_source" }, sourcePolicy);
            AssertFailsSync(() => MySqlSourceInvocation.Validate(Path.Combine(mysqlBin, "mysqldump.exe"), new[] { "--single-transaction", "--quick", "--skip-comments", "--skip-triggers", "--password=synthetic-secret", "--host=127.0.0.1", "--port=3306", "synthetic_source" }, sourcePolicy), "unprotected source credentials");
            AssertFailsSync(() => MySqlSourceInvocation.Validate(Path.Combine(mysqlBin, "mysqldump.exe"), new[] { "--single-transaction", "--quick", "--skip-comments", "--skip-triggers", "--login-path=synthetic-readonly", "--host=127.0.0.1", "--port=3306", "--ssl-mode=REQUIRED", "synthetic_source" }, sourcePolicy), "unverified source TLS");
            var adapterPolicy = new MySqlSourceAdapterPolicy(new MySqlSourceInvocationPolicy("127.0.0.1", 3306, "hrms_web1", "synthetic-readonly"), "synthetic-server", "synthetic-readonly", Path.Combine(root, "mysqldump.exe"));
            var producer = new SyntheticProducerLauncher(data, 0); var sourceAdapter = new MySqlSourceDumpAdapter(adapterPolicy, producer);
            var sourceArguments = new[] { "--single-transaction", "--quick", "--skip-comments", "--skip-triggers", "--login-path=synthetic-readonly", "--host=127.0.0.1", "--port=3306", "--ssl-mode=VERIFY_IDENTITY", "hrms_web1" };
            var sourceIdentity = new VerifiedMySqlSourceIdentity("127.0.0.1", 3306, "hrms_web1", "synthetic-server", "synthetic-readonly", true, true);
            var sourceArtifact = Path.Combine(root, "source.hrb"); await sourceAdapter.PublishAsync(adapterPolicy.ExpectedExecutablePath, sourceArguments, sourceIdentity, sourceArtifact, scope, wrap, 4096, default, false); if (!producer.Started || !producer.EnvironmentCleared || !File.Exists(sourceArtifact)) throw new Exception("Synthetic source adapter test failed.");
            var noLaunch = new SyntheticProducerLauncher(data, 0); var invalidAdapter = new MySqlSourceDumpAdapter(adapterPolicy, noLaunch); await AssertFailsAsync(() => invalidAdapter.PublishAsync(adapterPolicy.ExpectedExecutablePath, sourceArguments, sourceIdentity with { ReadOnly = false }, Path.Combine(root, "invalid-source.hrb"), scope, wrap, 4096), "read-write source identity"); if (noLaunch.Started) throw new Exception("Invalid source identity launched a producer.");
            var failedProducer = new SyntheticProducerLauncher(data, 9); var failedAdapter = new MySqlSourceDumpAdapter(adapterPolicy, failedProducer); var failedSourceArtifact = Path.Combine(root, "failed-source.hrb"); await AssertFailsAsync(() => failedAdapter.PublishAsync(adapterPolicy.ExpectedExecutablePath, sourceArguments, sourceIdentity, failedSourceArtifact, scope, wrap, 4096, default, false), "source producer failure"); if (File.Exists(failedSourceArtifact)) throw new Exception("Failed source producer left an artifact.");
            var probePolicy = new MySqlIdentityProbePolicy(adapterPolicy with { ExpectedServerHostname = "synthetic-host" }, Path.Combine(root, "mysql.exe"), TimeSpan.FromSeconds(2), new HashSet<string>(new[] { "USAGE", "SELECT", "SHOW VIEW", "TRIGGER" }, StringComparer.OrdinalIgnoreCase));
            var probeOutput = "__HRMS_IDENTITY__\thrms_web1\tsynthetic-host\t3306\tsynthetic-server\tsynthetic-readonly\tOFF\n__HRMS_ROLE__\tNONE\nGRANT USAGE ON *.* TO 'synthetic-readonly'@'127.0.0.1'\nGRANT SELECT ON `hrms_web1`.* TO 'synthetic-readonly'@'127.0.0.1'\n";
            var probe = new MySqlSourceIdentityProbe(probePolicy, new SyntheticProducerLauncher(Encoding.UTF8.GetBytes(probeOutput), 0)); var probed = await probe.ProbeAsync(); if (probed.ServerUuid != "synthetic-server" || !probed.ReadOnly || !probed.TlsIdentityVerified) throw new Exception("Synthetic identity probe test failed.");
            await AssertProbeRejectsAsync(probePolicy, probeOutput.Replace("synthetic-server", "wrong-server", StringComparison.Ordinal), "wrong UUID");
            await AssertProbeRejectsAsync(probePolicy, probeOutput.Replace("hrms_web1", "other_db", StringComparison.Ordinal), "wrong database");
            await AssertProbeRejectsAsync(probePolicy, probeOutput.Replace("synthetic-readonly", "wrong-user", StringComparison.Ordinal), "wrong user");
            await AssertProbeRejectsAsync(probePolicy, probeOutput.Replace("GRANT SELECT", "GRANT SELECT, UPDATE", StringComparison.Ordinal), "excessive privileges");
            await AssertProbeRejectsAsync(probePolicy, probeOutput.Replace("__HRMS_ROLE__\tNONE", "__HRMS_ROLE__\t'role'@'%'", StringComparison.Ordinal), "active role");
            await AssertProbeRejectsAsync(probePolicy, probeOutput.Replace("GRANT SELECT ON", "GRANT SELECT ON", StringComparison.Ordinal).Replace("'synthetic-readonly'@'127.0.0.1'\n", "'synthetic-readonly'@'127.0.0.1' WITH GRANT OPTION\n", StringComparison.Ordinal), "grant option");
            await AssertFailsAsync(() => new MySqlSourceIdentityProbe(probePolicy, new ThrowingProducerLauncher()).ProbeAsync(), "TLS or process launch failure");
            await AssertFailsAsync(() => new MySqlSourceIdentityProbe(probePolicy, new TimeoutProducerLauncher()).ProbeAsync(), "probe timeout");
            var original = await File.ReadAllBytesAsync(artifact); await File.WriteAllBytesAsync(artifact, original[..^1]); await AssertFailsAsync(() => BackupArchive.VerifyAndDecryptAsync(artifact, Stream.Null, wrap, scope.BackupId), "truncation"); await File.WriteAllBytesAsync(artifact, original);
            var tampered = (byte[])original.Clone(); tampered[^1] ^= 1; await File.WriteAllBytesAsync(artifact, tampered); await AssertFailsAsync(() => BackupArchive.VerifyAndDecryptAsync(artifact, Stream.Null, wrap, scope.BackupId), "tamper"); await File.WriteAllBytesAsync(artifact, original);
            var reordered = (byte[])original.Clone(); var headerLength = BinaryPrimitives.ReadUInt32BigEndian(reordered.AsSpan(8, 4)); var firstChunkSequence = checked((int)(12 + headerLength + 16)); BinaryPrimitives.WriteUInt64BigEndian(reordered.AsSpan(firstChunkSequence, 8), 2); await File.WriteAllBytesAsync(artifact, reordered); await AssertFailsAsync(() => BackupArchive.VerifyAndDecryptAsync(artifact, Stream.Null, wrap, scope.BackupId), "reordered chunk"); await File.WriteAllBytesAsync(artifact, original);
            var oversized = (byte[])original.Clone(); BinaryPrimitives.WriteUInt32BigEndian(oversized.AsSpan(firstChunkSequence + 8, 4), BackupArchive.MaxChunkSize + 1U); await File.WriteAllBytesAsync(artifact, oversized); await AssertFailsAsync(() => BackupArchive.VerifyAndDecryptAsync(artifact, Stream.Null, wrap, scope.BackupId), "oversized length"); await File.WriteAllBytesAsync(artifact, original);
            var duplicateNonce = (byte[])original.Clone(); var firstLength = BinaryPrimitives.ReadUInt32BigEndian(duplicateNonce.AsSpan(firstChunkSequence + 8, 4)); var secondChunk = checked(firstChunkSequence + 8 + 4 + (int)firstLength + 16); BinaryPrimitives.WriteUInt64BigEndian(duplicateNonce.AsSpan(secondChunk, 8), 1); await File.WriteAllBytesAsync(artifact, duplicateNonce); await AssertFailsAsync(() => BackupArchive.VerifyAndDecryptAsync(artifact, Stream.Null, wrap, scope.BackupId), "duplicate nonce sequence"); await File.WriteAllBytesAsync(artifact, original);
            var malformed = (byte[])original.Clone(); malformed[0] ^= 1; await File.WriteAllBytesAsync(artifact, malformed); await AssertFailsAsync(() => BackupArchive.VerifyAndDecryptAsync(artifact, Stream.Null, wrap, scope.BackupId), "malformed header"); await File.WriteAllBytesAsync(artifact, original);
            using var otherRsa = RSA.Create(2048); using var otherCert = new CertificateRequest("CN=wrong", otherRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1)); await AssertFailsAsync(() => BackupArchive.VerifyAndDecryptAsync(artifact, Stream.Null, new RsaCertificateKeyWrapper(otherCert, true), scope.BackupId), "wrong key");
            var canceled = new CancellationTokenSource(); canceled.Cancel(); await AssertFailsAsync(() => BackupArchive.PublishAsync(new MemoryStream(data), Path.Combine(root, "cancelled.hrb"), scope, wrap, 4096, canceled.Token, null, false), "interrupted producer");
            await AssertFailsAsync(() => BackupArchive.PublishAsync(new MemoryStream(data), Path.Combine(root, "producer-fail.hrb"), scope, wrap, 4096, default, () => Task.FromResult(7), false), "producer exit");
            await AssertFailsAsync(() => BackupArchive.PublishAsync(new ThrowingReadStream(), Path.Combine(root, "write-fail.hrb"), scope, wrap, 4096, default, null, false), "I/O failure");
            await AssertFailsAsync(() => BackupArchive.PublishProcessAsync("not-started.exe", new[] { "--password=synthetic-secret" }, Path.Combine(root, "secret-arg.hrb"), scope, wrap, 4096), "secret argument");
            if (File.Exists(Path.Combine(root, "cancelled.hrb")) || Directory.EnumerateDirectories(root, ".staging-*", SearchOption.TopDirectoryOnly).Any()) throw new Exception("Cleanup test failed.");
            foreach (var failedArtifact in new[] { "producer-fail.hrb", "write-fail.hrb", "secret-arg.hrb" })
                if (File.Exists(Path.Combine(root, failedArtifact))) throw new Exception($"Failed publication left an artifact: {failedArtifact}");
        }
        finally { if (ownerFixtureRoot is not null && Directory.Exists(ownerFixtureRoot)) Directory.Delete(ownerFixtureRoot, true); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    private static async Task AssertFailsAsync(Func<Task> action, string name)
    {
        try { await action(); throw new Exception($"Expected {name} failure did not occur."); }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or EndOfStreamException or IOException or OperationCanceledException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or ArgumentException) { }
    }
    private static void AssertFailsSync(Action action, string name) { try { action(); throw new Exception($"Expected {name} failure did not occur."); } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException) { } }
    private static async Task AssertProbeRejectsAsync(MySqlIdentityProbePolicy policy, string output, string name)
    {
        await AssertFailsAsync(() => new MySqlSourceIdentityProbe(policy, new SyntheticProducerLauncher(Encoding.UTF8.GetBytes(output), 0)).ProbeAsync(), name);
    }

    private sealed class ThrowingReadStream : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => 0; public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("synthetic disk/producer failure");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException<int>(new IOException("synthetic disk/producer failure"));
        public override void Flush() => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private sealed class ChunkedReadStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length > 1) buffer = buffer[..1];
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class SyntheticProducerLauncher(byte[] data, int exitCode) : IMySqlProducerLauncher
    {
        public bool Started { get; private set; }
        public bool EnvironmentCleared { get; private set; }
        public IMySqlProducerProcess Start(ProcessStartInfo startInfo)
        {
            Started = true;
            EnvironmentCleared = !startInfo.Environment.ContainsKey("MYSQL_PWD") && !startInfo.Environment.ContainsKey("MYSQL_PWD_FILE");
            return new SyntheticProducerProcess(data, exitCode);
        }
    }

    private sealed class SyntheticProducerProcess(byte[] data, int exitCode) : IMySqlProducerProcess
    {
        private readonly MemoryStream output = new(data, writable: false);
        public Stream StandardOutput => output;
        public int ExitCode => exitCode;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DrainDiagnosticsAsync() => Task.CompletedTask;
        public void Kill() { }
        public ValueTask DisposeAsync() { output.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class ThrowingProducerLauncher : IMySqlProducerLauncher
    {
        public IMySqlProducerProcess Start(ProcessStartInfo startInfo) => throw new InvalidOperationException("synthetic TLS/process launch failure");
    }

    private sealed class TimeoutProducerLauncher : IMySqlProducerLauncher
    {
        public IMySqlProducerProcess Start(ProcessStartInfo startInfo) => new TimeoutProducerProcess();
    }

    private sealed class TimeoutProducerProcess : IMySqlProducerProcess
    {
        public Stream StandardOutput { get; } = new MemoryStream();
        public int ExitCode => 0;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        public Task DrainDiagnosticsAsync() => Task.CompletedTask;
        public void Kill() { }
        public ValueTask DisposeAsync() { StandardOutput.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class SyntheticRestoreTarget(IsolatedTargetIdentity identity) : IIsolatedMySqlRestoreTarget
    {
        public IsolatedTargetIdentity Identity { get; } = identity; public bool Started { get; private set; } public bool Completed { get; private set; } public bool Cleaned { get; private set; } public bool FailCompletion { get; init; } public byte[] Bytes => import?.ToArray() ?? Array.Empty<byte>(); private MemoryStream? import;
        public Task<IsolatedTargetIdentity> InspectAsync(CancellationToken cancellationToken) => Task.FromResult(Identity);
        public Task<Stream> StartImportAsync(CancellationToken cancellationToken) { Started = true; import = new MemoryStream(); return Task.FromResult<Stream>(import); }
        public Task<int> CompleteImportAsync(CancellationToken cancellationToken) { if (FailCompletion) return Task.FromResult(1); if (import is null || !import.CanWrite) throw new ObjectDisposedException(nameof(import), "The restore target import stream was disposed before process completion."); Completed = true; return Task.FromResult(0); }
        public Task AbortAndCleanupAsync(CancellationToken cancellationToken) { import?.Dispose(); Cleaned = true; return Task.CompletedTask; }
    }
}

using System.Buffers.Binary;
using System.Diagnostics;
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
            if (args.Length == 1 && args[0].Equals("--self-test", StringComparison.OrdinalIgnoreCase))
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The publisher requires Windows ACL enforcement.");
                await SelfTests.RunAsync();
                Console.WriteLine("HRMS backup publisher synthetic tests: PASS");
                return 0;
            }
            if (args.Length > 0 && (args[0].Equals("encrypt", StringComparison.OrdinalIgnoreCase) || args[0].Equals("restore", StringComparison.OrdinalIgnoreCase)))
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The publisher requires Windows certificate and ACL support.");
                return args[0].Equals("encrypt", StringComparison.OrdinalIgnoreCase) ? await EncryptCommandAsync(args[1..]) : await RestoreCommandAsync(args[1..]);
            }
            Console.Error.WriteLine("This build is a security-reviewed component candidate only. Use --self-test for synthetic validation.");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Backup publisher failed: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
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

public sealed class RsaCertificateKeyWrapper : IKeyWrapper
{
    private readonly X509Certificate2 certificate;
    private readonly bool canUnwrap;

    public RsaCertificateKeyWrapper(X509Certificate2 certificate, bool requirePrivateKey)
    {
        this.certificate = certificate;
        canUnwrap = certificate.HasPrivateKey;
        if (certificate.GetRSAPublicKey() is null) throw new InvalidOperationException("Key-wrapping certificate is not RSA.");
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
                async () => { await child.WaitForExitAsync(cancellationToken); return child.ExitCode; });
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
        await using var second = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        var secondResult = await DecryptPassAsync(second, plaintextDestination, wrapper, expectedBackupId, cancellationToken);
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
        if (string.IsNullOrWhiteSpace(s.BackupId) || string.IsNullOrWhiteSpace(s.SourceServerUuid) || s.TenantCode != "WEB1" || s.Database != "hrms_web1" || s.Host != "127.0.0.1" || s.Port != 3306 || string.IsNullOrWhiteSpace(s.CertificateThumbprint)) throw new ArgumentException("Backup scope is not the approved WEB1 shape.");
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
    public static void ProtectDirectory(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Production publication requires Windows ACL enforcement.");
        var current = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Current Windows identity unavailable.");
        var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false); security.SetOwner(current);
        foreach (var sid in new[] { current, new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") }) security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security); VerifyDirectory(path);
    }

    public static void ProtectFile(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Production publication requires Windows ACL enforcement.");
        var current = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Current Windows identity unavailable.");
        var security = new FileSecurity(); security.SetAccessRuleProtection(true, false); security.SetOwner(current);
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
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class SelfTests
{
    public static async Task RunAsync()
    {
        using var rsa = RSA.Create(2048); var request = new CertificateRequest("CN=HRMS synthetic backup test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var wrap = new RsaCertificateKeyWrapper(cert, true); var scope = new BackupScope("synthetic-" + Guid.NewGuid().ToString("N"), "synthetic-server", "WEB1", "hrms_web1", "127.0.0.1", 3306, wrap.KeyReference);
        var root = Path.Combine(Path.GetTempPath(), "hrms-backup-tests-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); var artifact = Path.Combine(root, "backup.hrb");
        try
        {
            var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("synthetic backup data\n", 1000))); await using (var input = new MemoryStream(data)) await BackupArchive.PublishAsync(input, artifact, scope, wrap, 4096, default, null, false);
            await using var output = new MemoryStream(); var verification = await BackupArchive.VerifyAndDecryptAsync(artifact, output, wrap, scope.BackupId); if (!output.ToArray().AsSpan().SequenceEqual(data) || verification.PlaintextLength != data.Length) throw new Exception("Round-trip test failed.");
            var emptyArtifact = Path.Combine(root, "empty.hrb"); await BackupArchive.PublishAsync(new MemoryStream(), emptyArtifact, scope with { BackupId = scope.BackupId + "-empty" }, wrap, 4096, default, null, false); await BackupArchive.VerifyAndDecryptAsync(emptyArtifact, Stream.Null, wrap, scope.BackupId + "-empty");
            var partialArtifact = Path.Combine(root, "partial.hrb"); await BackupArchive.PublishAsync(new ChunkedReadStream(data), partialArtifact, scope with { BackupId = scope.BackupId + "-partial" }, wrap, 4096, default, null, false); await BackupArchive.VerifyAndDecryptAsync(partialArtifact, Stream.Null, wrap, scope.BackupId + "-partial");
            var restoreArtifact = Path.Combine(root, "restore.hrb"); var restoreScope = scope with { BackupId = scope.BackupId + "-restore" }; await BackupArchive.PublishAsync(new MemoryStream(data), restoreArtifact, restoreScope, wrap, 4096, default, null, false);
            var restoreTarget = new SyntheticRestoreTarget(new IsolatedTargetIdentity("synthetic-instance", "127.0.0.1", 34062, "synthetic_restore", "synthetic-restore-server", Path.Combine(root, "restore-datadir"), "synthetic-owner", true, true, true));
            var restoreAdapter = new IsolatedMySqlRestoreAdapter(new IsolatedRestorePolicy("synthetic-instance", "127.0.0.1", 34062, "synthetic_restore", "synthetic-owner", "live-server", Path.Combine(root, "live-datadir")));
            await restoreAdapter.RestoreAsync(restoreArtifact, wrap, restoreScope.BackupId, restoreTarget); if (!restoreTarget.Started || !restoreTarget.Completed || !restoreTarget.Bytes.SequenceEqual(data)) throw new Exception("Synthetic isolated restore test failed.");
            var wrongTarget = new SyntheticRestoreTarget(restoreTarget.Identity with { Database = "hrms_web1" }); await AssertFailsAsync(() => restoreAdapter.RestoreAsync(restoreArtifact, wrap, restoreScope.BackupId, wrongTarget), "wrong restore destination"); if (wrongTarget.Started) throw new Exception("Wrong restore target was started.");
            var restoreBytes = await File.ReadAllBytesAsync(restoreArtifact); await File.WriteAllBytesAsync(restoreArtifact, restoreBytes[..^1]); var interruptedTarget = new SyntheticRestoreTarget(restoreTarget.Identity); await AssertFailsAsync(() => restoreAdapter.RestoreAsync(restoreArtifact, wrap, restoreScope.BackupId, interruptedTarget), "partial restore artifact"); if (interruptedTarget.Started || interruptedTarget.Cleaned) throw new Exception("Partial artifact started or cleaned a target before authentication."); await File.WriteAllBytesAsync(restoreArtifact, restoreBytes);
            var failingTarget = new SyntheticRestoreTarget(restoreTarget.Identity) { FailCompletion = true }; await AssertFailsAsync(() => restoreAdapter.RestoreAsync(restoreArtifact, wrap, restoreScope.BackupId, failingTarget), "restore completion failure"); if (!failingTarget.Cleaned) throw new Exception("Restore cleanup test failed.");
            var mysqlBin = @"C:\Program Files\MySQL\MySQL Server 8.0\bin"; var provisioning = new WindowsMySqlProvisioningOptions("synthetic-isolated", "127.0.0.1", 34063, "hrms_restore_synthetic", "synthetic-owner", Path.Combine(root, "new-datadir"), @"C:\Program Files\MySQL\MySQL Server 8.0", Path.Combine(mysqlBin, "mysqld.exe"), Path.Combine(mysqlBin, "mysql.exe"), Path.Combine(mysqlBin, "mysqladmin.exe"), "live-server-uuid", Path.Combine(root, "live-datadir")); WindowsMySqlIsolatedInstanceProvisioner.ValidateOptions(provisioning, false); AssertFailsSync(() => WindowsMySqlIsolatedInstanceProvisioner.ValidateOptions(provisioning with { Port = 3306 }, false), "production port"); AssertFailsSync(() => WindowsMySqlIsolatedInstanceProvisioner.ValidateOptions(provisioning with { Database = "hrms_web1" }, false), "production database");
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
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    private static async Task AssertFailsAsync(Func<Task> action, string name)
    {
        try { await action(); throw new Exception($"Expected {name} failure did not occur."); }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or EndOfStreamException or IOException or OperationCanceledException or InvalidOperationException or ArgumentException) { }
    }
    private static void AssertFailsSync(Action action, string name) { try { action(); throw new Exception($"Expected {name} failure did not occur."); } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException) { } }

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

    private sealed class SyntheticRestoreTarget(IsolatedTargetIdentity identity) : IIsolatedMySqlRestoreTarget
    {
        public IsolatedTargetIdentity Identity { get; } = identity; public bool Started { get; private set; } public bool Completed { get; private set; } public bool Cleaned { get; private set; } public bool FailCompletion { get; init; } public byte[] Bytes => import?.ToArray() ?? Array.Empty<byte>(); private MemoryStream? import;
        public Task<IsolatedTargetIdentity> InspectAsync(CancellationToken cancellationToken) => Task.FromResult(Identity);
        public Task<Stream> StartImportAsync(CancellationToken cancellationToken) { Started = true; import = new MemoryStream(); return Task.FromResult<Stream>(import); }
        public Task<int> CompleteImportAsync(CancellationToken cancellationToken) { if (FailCompletion) return Task.FromResult(1); Completed = true; return Task.FromResult(0); }
        public Task AbortAndCleanupAsync(CancellationToken cancellationToken) { Cleaned = true; return Task.CompletedTask; }
    }
}

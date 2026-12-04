using System.Text;
using System.Text.RegularExpressions;

namespace HRMSBackupPublisher;

/// <summary>
/// Conservative, non-persisting SQL gate used before an isolated mysql import starts.
/// It intentionally rejects ambiguous or administrative SQL rather than attempting to
/// rewrite a dump. A production dump format review must keep this policy aligned with the
/// approved mysqldump option set.
/// </summary>
internal sealed class MySqlRestoreSafetyValidatorStream : Stream
{
    private static readonly string[] ForbiddenFragments =
    {
        "create database", "drop database", "alter database", "use ", "create user", "alter user", "drop user",
        "grant ", "revoke ", "set global", "set persist", "install plugin", "load data", "into outfile",
        "into dumpfile", "source ", "call ", "delimiter ", "create procedure", "create function",
        "create event", "create trigger", "prepare ", "execute ", "/*!", "/*+"
    };
    private static readonly Regex QualifiedIdentifier = new(@"`(?<schema>[^`]+)`\s*\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly string expectedDatabase;
    private readonly UTF8Encoding encoding = new(false, true);
    private string tail = string.Empty;

    public MySqlRestoreSafetyValidatorStream(string expectedDatabase)
    {
        if (string.IsNullOrWhiteSpace(expectedDatabase)) throw new ArgumentException("Expected restore database is required.", nameof(expectedDatabase));
        this.expectedDatabase = expectedDatabase;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => 0;
    public override long Position { get => 0; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => Validate(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) => Validate(buffer);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Validate(buffer.Span);
        return ValueTask.CompletedTask;
    }

    private void Validate(ReadOnlySpan<byte> bytes)
    {
        var text = encoding.GetString(bytes);
        var combined = tail + text;
        var lower = combined.ToLowerInvariant();
        if (ForbiddenFragments.Any(lower.Contains)) throw new InvalidDataException("Restore artifact contains SQL outside the approved isolated-database import policy.");
        foreach (Match match in QualifiedIdentifier.Matches(combined))
            if (!match.Groups["schema"].Value.Equals(expectedDatabase, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Restore artifact contains a qualified identifier outside the approved database.");
        tail = combined.Length <= 256 ? combined : combined[^256..];
    }
}

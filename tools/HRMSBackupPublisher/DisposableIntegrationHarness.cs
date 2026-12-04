using System.Net;
using System.Net.Sockets;

namespace HRMSBackupPublisher;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed record DisposableIntegrationPlan(
    WindowsMySqlProvisioningOptions Provisioning,
    string MarkerPath,
    string Mode,
    string TestRoot);

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public static class DisposableIntegrationHarness
{
    public static DisposableIntegrationPlan ValidateDryRun(IReadOnlyDictionary<string, string> values)
    {
        RequireTrue(values, "synthetic-only");
        RequireTrue(values, "dry-run");
        var root = FullPath(Required(values, "test-root"));
        var data = FullPath(Required(values, "datadir"));
        var liveData = FullPath(Required(values, "live-datadir"));
        if (!IsUnder(data, root) || data.Equals(liveData, StringComparison.OrdinalIgnoreCase) || IsUnder(data, liveData) || IsUnder(liveData, data)) throw new InvalidOperationException("Disposable datadir must be under the test root and distinct from the live datadir.");
        if (Directory.Exists(data) || File.Exists(data)) throw new IOException("Disposable datadir already exists; dry-run refuses reuse.");
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Test root must exist and cannot be a reparse point.");
        if (HasReparseAncestor(data, root)) throw new InvalidOperationException("Disposable datadir path contains a reparse-point ancestor.");
        var port = int.Parse(Required(values, "port"), System.Globalization.CultureInfo.InvariantCulture);
        if (port is < 34060 or > 34063) throw new ArgumentOutOfRangeException("port", "Disposable integration ports are restricted to 34060-34063.");
        try
        {
            var probe = new TcpListener(IPAddress.Loopback, port); probe.Start(); probe.Stop();
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException("The disposable port is unavailable or already in use.", ex);
        }
        var mysqlBin = Required(values, "mysql-bin");
        var provisioning = new WindowsMySqlProvisioningOptions(
            Required(values, "instance-id"), "127.0.0.1", port, Required(values, "database"), Required(values, "owner-id"), data,
            Required(values, "base-dir"), Path.Combine(mysqlBin, "mysqld.exe"), Path.Combine(mysqlBin, "mysql.exe"), Path.Combine(mysqlBin, "mysqladmin.exe"),
            Required(values, "live-server-uuid"), liveData, Path.Combine(data, "restore-client.cnf"));
        WindowsMySqlIsolatedInstanceProvisioner.ValidateOptions(provisioning, true);
        var marker = Path.Combine(data, ".hrms-isolated-owner.json");
        if (File.Exists(marker)) throw new IOException("Disposable ownership marker already exists.");
        return new(provisioning, marker, "synthetic-dry-run", root);
    }

    public static DisposableIntegrationPlan ValidateExecutionGate(IReadOnlyDictionary<string, string> values)
    {
        if (!values.TryGetValue("dry-run", out var dryRun) || !dryRun.Equals("false", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Execution requires --dry-run false.");
        RequireTrue(values, "synthetic-only");
        if (!values.TryGetValue("start-disposable", out var start) || !start.Equals("true", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Execution requires the explicit --start-disposable true switch.");
        var authorization = Required(values, "execution-authorization");
        if (!authorization.Equals("SYNTHETIC-DISPOSABLE-MYSQL-TEST", StringComparison.Ordinal)) throw new InvalidOperationException("The execution authorization is not the exact synthetic disposable-test authorization.");
        var validationValues = values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        validationValues["dry-run"] = "true";
        var plan = ValidateDryRun(validationValues);
        var authorizationPath = Required(values, "owner-authorization-file");
        _ = OwnerAuthorization.Validate(authorizationPath, plan, consume: false);
        return plan;
    }

    private static string Required(IReadOnlyDictionary<string, string> values, string name) => values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException($"Missing required integration option --{name}.");
    private static void RequireTrue(IReadOnlyDictionary<string, string> values, string name)
    {
        if (!bool.TryParse(Required(values, name), out var value) || !value) throw new ArgumentException($"Integration option --{name} must be true.");
    }
    private static string FullPath(string value) => Path.GetFullPath(value);
    private static bool IsUnder(string child, string parent) => child.StartsWith(parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static bool HasReparseAncestor(string path, string root)
    {
        var current = Directory.GetParent(path);
        while (current is not null && IsUnder(current.FullName, root))
        {
            if (Directory.Exists(current.FullName) && (File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0) return true;
            current = current.Parent;
        }
        return false;
    }
}

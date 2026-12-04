using System.Data.Common;
using MySql.Data.MySqlClient;

namespace HRMS.Infrastructure.Persistence;

internal static class MySqlConnectionStringNormalizer
{
    private static readonly string[] TlsMaterialKeys =
    [
        "CertificateFile", "CertificatePassword", "SslCa", "SslCert", "SslKey",
        "TlsVersion", "CertificateThumbprint"
    ];

    /// <summary>
    /// MySql.Data on Windows can fail local development TLS negotiation with
    /// "No credentials are available in the security package". Keep the no-TLS
    /// development fallback for unverified connections. Preserve explicitly
    /// verified TLS settings, including the CA, for protected databases.
    /// </summary>
    internal static string ForRuntime(string connectionString, bool isDevelopment)
    {
        if (!isDevelopment)
            return connectionString;

        var builder = new MySqlConnectionStringBuilder(connectionString);
        if (builder.SslMode is MySqlSslMode.VerifyCA or MySqlSslMode.VerifyFull)
            return connectionString;

        builder.SslMode = MySqlSslMode.Disabled;
        builder.AllowPublicKeyRetrieval = true;

        foreach (var key in TlsMaterialKeys)
            builder.Remove(key);

        // Keep the provider-specific spelling explicit in the serialized value.
        builder["SslMode"] = "Disabled";
        var explicitOptions = new DbConnectionStringBuilder
        {
            ConnectionString = builder.ConnectionString
        };
        explicitOptions["SslMode"] = "Disabled";
        return explicitOptions.ConnectionString;
    }
}

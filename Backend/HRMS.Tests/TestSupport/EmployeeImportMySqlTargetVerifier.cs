using MySql.Data.MySqlClient;

namespace HRMS.Tests.TestSupport;

internal sealed record EmployeeImportMySqlTargetInfo(string Hostname, int Port, string Version, string CurrentUser);

internal static class EmployeeImportMySqlTargetVerifier
{
    public static async Task<EmployeeImportMySqlTargetInfo> ReadAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT @@hostname, @@port, VERSION(), CURRENT_USER()";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("F1_TARGET_EMPTY_RESULT");
        return new(
            reader.GetString(0),
            reader.GetInt32(1),
            reader.GetString(2),
            reader.GetString(3));
    }

    public static void Verify(EmployeeImportMySqlTargetInfo observed, string expectedHostname, int expectedPort)
    {
        if (!string.Equals(observed.Hostname, expectedHostname, StringComparison.Ordinal) || observed.Port != expectedPort)
            throw new InvalidOperationException(
                $"F1_TARGET_MISMATCH_HOST_{observed.Hostname}_EXPECTED_{expectedHostname}_PORT_{observed.Port}_EXPECTED_{expectedPort}");
    }

    public static void VerifyCurrentUser(EmployeeImportMySqlTargetInfo observed, string expectedCurrentUser)
    {
        if (string.IsNullOrWhiteSpace(expectedCurrentUser))
            throw new ArgumentException("An explicit authenticated account is required.", nameof(expectedCurrentUser));

        if (!string.Equals(observed.CurrentUser, expectedCurrentUser, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"F1_TARGET_MISMATCH_CURRENT_USER_{observed.CurrentUser}_EXPECTED_{expectedCurrentUser}");
    }
}

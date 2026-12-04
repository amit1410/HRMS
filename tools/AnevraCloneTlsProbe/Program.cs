using MySqlConnector;

const uint ClonePort = 53774;
const string CloneUuid = "5380cc87-eb11-11f1-8519-a82bdd4e8222";
const string CloneFolder = @"C:\AnevraSecureRestore\anevra-restore-e37aa71df2cb4f27b0dee2084ebead71";
const string Database = "hrms_anevra01";
const string Login = "anevra_cutover_migrator";
const string Account = Login + "@127.0.0.1";

if (args.Length != 1 || !Console.IsInputRedirected)
{
    Console.Error.WriteLine("Provide the path to the existing, protected client key and pass the clone password through standard input.");
    return 2;
}

var dataDirectory = Path.Combine(CloneFolder, "data");
var instanceConfig = Path.Combine(dataDirectory, "auto.cnf");
var ca = Path.Combine(dataDirectory, "ca.pem");
var certificate = Path.Combine(CloneFolder, "migration.pem");
var stage = "retained clone and credential verification";
try
{
    var key = Path.GetFullPath(args[0]);
    if (!File.Exists(key) || !File.Exists(ca) || !File.Exists(certificate)
        || !File.ReadLines(instanceConfig).Contains("server-uuid=" + CloneUuid, StringComparer.OrdinalIgnoreCase))
        throw new InvalidOperationException();

    var password = await Console.In.ReadLineAsync();
    if (string.IsNullOrEmpty(password))
        throw new InvalidOperationException();

    var settings = new MySqlConnectionStringBuilder
    {
        Server = "127.0.0.1",
        Port = ClonePort,
        Database = Database,
        UserID = Login,
        Password = password,
        Pooling = false,
        SslMode = MySqlSslMode.VerifyCA,
        SslCa = ca,
        SslCert = certificate,
        SslKey = key,
        ConnectionTimeout = 5,
        DefaultCommandTimeout = 5
    };

    stage = "authentication with the certificate";
    await using (var connection = new MySqlConnection(settings.ConnectionString))
    {
        await connection.OpenAsync();
        await using var command = new MySqlCommand("SELECT @@server_uuid, @@port, @@datadir, DATABASE(), CURRENT_USER()", connection);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()
            || !string.Equals(reader.GetString(0), CloneUuid, StringComparison.OrdinalIgnoreCase)
            || Convert.ToUInt32(reader.GetValue(1)) != ClonePort
            || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(reader.GetString(2))), dataDirectory, StringComparison.OrdinalIgnoreCase)
            || reader.GetString(3) != Database
            || reader.GetString(4) != Account)
            throw new InvalidOperationException();
    }

    stage = "rejection without the certificate";
    // Keep the same password, CA, and endpoint for the negative control.
    settings.Remove("SslCert");
    settings.Remove("SslKey");
    try
    {
        await using var connection = new MySqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
    }
    catch (MySqlException ex) when (ex.Number == 1045)
    {
        Console.WriteLine("PASS: MySqlConnector verified the retained clone, authenticated the exact certificate-bound account, and rejected the same login without the certificate.");
        return 0;
    }

    throw new InvalidOperationException();
}
catch (Exception ex)
{
    var detail = ex is MySqlException mysql ? $"MySQL error {mysql.Number}" : ex.GetType().Name;
    Console.Error.WriteLine($"FAIL: {stage} ({detail}).");
    return 1;
}

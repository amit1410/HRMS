using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using HRMS.API.Controllers;
using HRMS.API.Security;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Auth;
using HRMS.Application.DTOs.Communication;
using HRMS.Application.Security;
using HRMS.Application.Services;
using HRMS.Domain.Authorization;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Communication;
using HRMS.Infrastructure.Persistence;
using HRMS.Infrastructure.Persistence.Seed;
using HRMS.Infrastructure.Security;
using HRMS.Infrastructure.Sharding;
using HRMS.Tests.TestSupport;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySql.Data.MySqlClient;
using MySql.EntityFrameworkCore.Extensions;

namespace HRMS.Tests;

public sealed class AnevraInvitationCloneQaTests
{
    private const string Database = "hrms_anevra01";
    private const string LiveUuid = "b67ecfdc-ea69-11f1-883e-a82bdd4e8222";
    private const string RehearsedUuid = "5380cc87-eb11-11f1-8519-a82bdd4e8222";
    private const string SourceTenant = "f92b6b9a-512a-42b2-b653-907cc2c1f70e";
    private const string Url = "/api/communication/welcome-invitations";
    private const string Scheme = "CloneQa";

    public static bool OperatorEnabled => Environment.GetEnvironmentVariable("HRMS_ANEVRA_CLONE_QA") == "1";

    [Fact(SkipUnless = nameof(OperatorEnabled), Skip = "Requires the operator's verified disposable MySQL copy.")]
    public async Task Authorized_api_submission_flows_through_mysql_outbox_mock_delivery_and_token_activation()
    {
        var ct = TestContext.Current.CancellationToken;
        if (!Console.IsInputRedirected)
            throw new InvalidOperationException("A disposable-clone handoff on standard input is required.");
        var input = JsonSerializer.Deserialize<CloneInput>(await Console.In.ReadLineAsync(ct) ?? "") ??
            throw new InvalidOperationException("A disposable-clone handoff is required.");
        var path = Path.GetFullPath(input.DataDirectory);
        var work = Directory.GetParent(path) ?? throw new InvalidOperationException("Clone work directory is missing.");
        if (!Guid.TryParse(input.ServerUuid, out var uuid) || uuid == Guid.Parse(LiveUuid) || uuid == Guid.Parse(RehearsedUuid) ||
            input.Port is < 49152 or > 65535 or 54198 or 53774 or 62530 ||
            work.Parent?.FullName != @"C:\AnevraSecureRestore" ||
            !work.Name.StartsWith("anevra-invitation-qa-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(work.Name["anevra-invitation-qa-".Length..], "N", out _) ||
            path != Path.Combine(work.FullName, "data") || !File.Exists(Path.Combine(path, "ca.pem")) ||
            string.IsNullOrEmpty(input.Password) || input.ExpectedEmployees.Length != 5 || input.ExpectedHistory.Length != 92 ||
            input.ExpectedHistory[^1] != "20261013133934_AddWelcomeInvitationOutboxProcessing")
            throw new InvalidOperationException("The handoff must identify a new disposable clone and the exact approved history.");
        var expectedEmployeeIds = input.ExpectedEmployees.Select(id => Guid.ParseExact(id, "D")).Order().ToArray();

        var connectionString = new MySqlConnectionStringBuilder
        {
            Server = "127.0.0.1", Port = input.Port, Database = Database, UserID = "root",
            Password = input.Password, Pooling = false, SslMode = MySqlSslMode.VerifyCA, SslCa = Path.Combine(path, "ca.pem"),
        }.ConnectionString;
        var employeesBefore = await CheckCloneAndSnapshotAsync();
        var tenant = Guid.NewGuid();
        var otherTenant = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var good = Employee(tenant, "recover", "recover@example.test");
        var bad = Employee(tenant, "fail", "fail@example.test");
        var foreign = Employee(otherTenant, "foreign", "foreign@example.test");
        var clock = new QaClock();
        var sink = new RecordingSink();
        var options = new DbContextOptionsBuilder<HrmsDbContext>().UseMySQL(connectionString).Options;
        await SeedAsync(tenant, [good, bad], actor);
        await SeedAsync(otherTenant, [foreign], null);

        var shardDescriptor = new ShardDescriptor(tenant, "QA" + tenant.ToString("N")[..8], "welcome.qa.test", "qa",
            TenantStatus.Active, DatabaseProviderType.MySql);
        var userClaims = new QaIdentities(tenant, otherTenant);
        using var server = new TestServer(new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging(builder => builder.ClearProviders());
                services.AddControllers().AddApplicationPart(typeof(WelcomeInvitationsController).Assembly);
                services.AddSingleton(userClaims);
                services.AddAuthentication(Scheme).AddScheme<AuthenticationSchemeOptions, QaAuthentication>(Scheme, _ => { });
                services.AddAuthorization(auth =>
                {
                    foreach (var permission in Permissions.All.Where(x => x.StartsWith("WelcomeInvitation.", StringComparison.Ordinal)))
                        auth.AddPolicy(permission, policy => policy.RequireAuthenticatedUser()
                            .RequireClaim(HrmsClaimTypes.TenantId).RequireClaim(HrmsClaimTypes.Permission, permission)
                            .AddRequirements(new TenantMatchesShardRequirement()));
                });
                services.AddScoped<IAuthorizationHandler, TenantMatchesShardHandler>();
                services.AddScoped<IShardContext>(_ =>
                {
                    var shard = new ShardContext();
                    shard.Use(shardDescriptor);
                    return shard;
                });
                services.AddScoped<ITenantContext>(_ => new TestTenantContext(tenant, actor));
                services.AddScoped<IHrmsDbContext>(provider => new HrmsDbContext(options, provider.GetRequiredService<ITenantContext>()));
                services.AddSingleton<IPasswordHasher, IdentityPasswordHasher>();
                services.AddSingleton<IEmailSender>(sink);
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["Frontend:TenantWebUrlTemplate"] = "https://{host}" }).Build());
                services.AddSingleton(new WelcomeInvitationOptions { MaxAttempts = 3, RetryBaseSeconds = 2 });
                services.AddScoped<IEmployeePortalAccountService, EmployeePortalAccountService>();
                services.AddScoped<IWelcomeInvitationService, WelcomeInvitationService>();
                services.AddScoped<IWelcomeInvitationProcessor, WelcomeInvitationProcessor>();
            })
            .Configure(app => app.UseRouting().UseAuthentication().UseAuthorization().UseEndpoints(routes => routes.MapControllers())));

        using var client = server.CreateClient();
        var request = new WelcomeInvitationSelectionRequest
        {
            EmployeeIds = [good.Id, bad.Id, foreign.Id, good.Id], Confirmed = true, IdempotencyKey = Guid.NewGuid().ToString("N"),
        };
        client.DefaultRequestHeaders.Add("Qa-Identity", "view-only");
        using (var response = await client.PostAsJsonAsync(Url + "/send", request, ct))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        client.DefaultRequestHeaders.Remove("Qa-Identity");
        client.DefaultRequestHeaders.Add("Qa-Identity", "other-tenant");
        using (var response = await client.PostAsJsonAsync(Url + "/send", request, ct))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        client.DefaultRequestHeaders.Remove("Qa-Identity");
        client.DefaultRequestHeaders.Add("Qa-Identity", "hr-admin");

        var preview = await PostAsync<WelcomeInvitationPreview>("preview");
        Assert.Equal(2, preview.EligibleCount);
        var batch = await PostAsync<WelcomeInvitationSendResult>("send");
        Assert.Equal(2, batch.Accepted);
        Assert.Equal(1, batch.Rejected);
        Assert.Equal(batch.BatchId, (await PostAsync<WelcomeInvitationSendResult>("send")).BatchId);
        await using (var db = new HrmsDbContext(options, new TestTenantContext(tenant, actor)))
        {
            var queued = await db.WelcomeInvitationAttempts.Where(x => x.BatchId == batch.BatchId).AsNoTracking().ToArrayAsync(ct);
            Assert.Equal(2, queued.Length);
            Assert.All(queued, item =>
            {
                Assert.Equal(actor, item.RequestedByUserId);
                Assert.Equal(WelcomeInvitationStatus.Queued, item.DeliveryStatus);
                Assert.NotNull(item.NextAttemptAtUtc);
            });
        }
        Assert.Empty(sink.Delivered);

        Assert.Equal(2, await ProcessDueAsync());
        Assert.Equal(0, await ProcessDueAsync());
        for (var attempt = 0; attempt < 2; attempt++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(1, await ProcessDueAsync());
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, await ProcessDueAsync());
        Assert.Equal(3, sink.TransientFailures);
        var message = Assert.Single(sink.Delivered);
        Assert.True(message.RecipientEmail == good.Email);

        using (var response = await client.GetAsync($"{Url}/batches/{batch.BatchId}", ct))
        {
            response.EnsureSuccessStatusCode();
            var status = (await response.Content.ReadFromJsonAsync<ApiResponse<WelcomeInvitationBatchStatusDto>>(ct))!.Data!;
            Assert.Equal(1, status.Sent);
            Assert.Equal(1, status.Failed);
            Assert.Equal("CompletedWithFailures", status.Status);
        }

        await using (var scope = server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IHrmsDbContext>();
            var audit = await db.WelcomeInvitationAttempts.AsNoTracking().Where(x => x.BatchId == batch.BatchId).ToArrayAsync(ct);
            Assert.Equal(3, audit.Single(x => x.EmployeeId == bad.Id).RetryCount);
            Assert.All(audit, item => { Assert.Null(item.LeaseId); Assert.NotNull(item.CompletedAtUtc); });
            var token = QueryHelpers.ParseQuery(new Uri(message.InviteUrl).Query)["token"].ToString();
            var invitation = await db.UserInvitations.AsNoTracking().SingleAsync(ct);
            Assert.True(token.Length >= 43 && invitation.TokenHash != token);
            var accounts = scope.ServiceProvider.GetRequiredService<IEmployeePortalAccountService>();
            var activation = new SetPasswordRequest { Token = token, Password = "Isolated-qa-only-348!", ConfirmPassword = "Isolated-qa-only-348!" };
            Assert.True((await accounts.SetPasswordAsync(activation, ct)).Succeeded);
            Assert.Equal(ResultStatus.Unauthorized, (await accounts.SetPasswordAsync(activation, ct)).Status);
        }
        Assert.Equal(employeesBefore, await CheckCloneAndSnapshotAsync());

        async Task<T> PostAsync<T>(string operation)
        {
            using var response = await client.PostAsJsonAsync(Url + "/" + operation, request, ct);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<ApiResponse<T>>(ct);
            Assert.True(result?.Success);
            return result!.Data!;
        }

        async Task<int> ProcessDueAsync()
        {
            await using var scope = server.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IWelcomeInvitationProcessor>().ProcessBatchAsync(tenant, batch.BatchId, true, ct);
        }

        async Task SeedAsync(Guid id, Employee[] employees, Guid? user)
        {
            await using var db = new HrmsDbContext(options, new TestTenantContext(id, user));
            db.Tenants.Add(new Tenant
            {
                Id = id, TenantCode = "QA" + id.ToString("N")[..8], TenantName = "Isolated QA",
                Host = id.ToString("N") + ".qa.test", ShardKey = "qa" + id.ToString("N")[..8],
                Status = TenantStatus.Active, DatabaseProvider = DatabaseProviderType.MySql,
            });
            if (user is Guid actorId)
                db.Users.Add(new User { Id = actorId, TenantId = id, Email = "actor@example.test", FirstName = "QA", LastName = "Actor", IsActive = true,
                    PasswordHash = new IdentityPasswordHasher().Hash(Guid.NewGuid().ToString("N")) });
            db.Employees.AddRange(employees);
            await db.SaveChangesAsync(ct);
        }

        async Task<string> CheckCloneAndSnapshotAsync()
        {
            await using var db = new MySqlConnection(connectionString);
            await db.OpenAsync(ct);
            await using (var check = new MySqlCommand("SELECT @@server_uuid,@@port,@@datadir,DATABASE(),@@event_scheduler,CURRENT_USER()", db))
            await using (var reader = await check.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct) || !Guid.TryParse(reader.GetString(0), out var connected) || connected != uuid ||
                    Convert.ToUInt32(reader.GetValue(1)) != input.Port || Path.TrimEndingDirectorySeparator(Path.GetFullPath(reader.GetString(2))) != path ||
                    reader.GetString(3) != Database || reader.GetString(4) != "OFF" || reader.GetString(5) != "root@localhost")
                    throw new InvalidOperationException("Disposable clone identity could not be verified.");
            }
            var history = new List<string>();
            await using (var rows = new MySqlCommand("SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId", db))
            await using (var reader = await rows.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) history.Add(reader.GetString(0));
            if (!history.SequenceEqual(input.ExpectedHistory, StringComparer.Ordinal))
                throw new InvalidOperationException("Disposable clone history differs from the verified 92-record recovery history.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var originals = new MySqlCommand("SELECT * FROM Employees WHERE LOWER(TenantId)=@tenant ORDER BY Id", db);
            originals.Parameters.AddWithValue("@tenant", SourceTenant);
            await using var employees = await originals.ExecuteReaderAsync(ct);
            var ids = new List<Guid>();
            var employeeId = employees.GetOrdinal("Id");
            while (await employees.ReadAsync(ct))
            {
                var values = new object[employees.FieldCount];
                employees.GetValues(values);
                hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(values));
                ids.Add(employees.GetGuid(employeeId));
            }
            if (!ids.Order().SequenceEqual(expectedEmployeeIds))
                throw new InvalidOperationException("Disposable clone employee IDs do not match the verified original five.");
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    private static Employee Employee(Guid tenant, string code, string email) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenant, EmployeeCode = "QA-" + code, FirstName = "Synthetic", LastName = "QA",
        Email = email, DateOfJoining = new DateOnly(2026, 1, 1), Status = EmployeeStatus.Active,
    };

    private sealed record CloneInput(uint Port, string ServerUuid, string DataDirectory, string Password, string[] ExpectedHistory, string[] ExpectedEmployees);
    private sealed record QaIdentities(Guid Tenant, Guid OtherTenant);

    private sealed class QaAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, QaIdentities ids)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = Request.Headers["Qa-Identity"].ToString();
            if (identity is not ("hr-admin" or "other-tenant" or "view-only"))
                return Task.FromResult(AuthenticateResult.NoResult());
            var tenant = identity == "other-tenant" ? ids.OtherTenant : ids.Tenant;
            IEnumerable<string> permissions = identity == "view-only"
                ? [Permissions.WelcomeInvitation.View] : SeedData.RolePermissionMap[RoleNames.HRAdmin];
            var claims = new[] { new Claim(HrmsClaimTypes.TenantId, tenant.ToString()), new Claim(HrmsClaimTypes.Role, RoleNames.HRAdmin) }
                .Concat(permissions.Select(x => new Claim(HrmsClaimTypes.Permission, x)));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }

    private sealed class QaClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan duration) => now += duration;
    }

    private sealed class RecordingSink : IEmailSender
    {
        internal List<WelcomeEmailMessage> Delivered { get; } = [];
        internal int TransientFailures { get; private set; }

        public Task SendWelcomeInviteAsync(WelcomeEmailMessage message, CancellationToken cancellationToken = default)
        {
            if (message.RecipientEmail == "fail@example.test")
            {
                TransientFailures++;
                throw new EmailDeliveryException(EmailDeliveryFailureKind.Server, "Synthetic QA delivery failure.",
                    "sink.example.test", 0, new InvalidOperationException("In-memory delivery failure."));
            }
            if (message.RecipientEmail != "recover@example.test")
                throw new InvalidOperationException("A message was addressed outside the synthetic QA recipients.");
            Delivered.Add(message);
            return Task.CompletedTask;
        }

        public Task SendLeaveNotificationAsync(LeaveNotificationEmailMessage m, CancellationToken c = default) => throw new NotSupportedException();
        public Task<string?> SendPasswordResetOtpAsync(OtpDeliveryMessage m, CancellationToken c = default) => throw new NotSupportedException();
        public Task SendPlatformUsernameReminderAsync(PlatformUsernameReminderMessage m, CancellationToken c = default) => throw new NotSupportedException();
        public Task SendPlatformPasswordResetAsync(PlatformPasswordResetEmailMessage m, CancellationToken c = default) => throw new NotSupportedException();
        public Task SendPlatformPasswordChangedAsync(PlatformPasswordChangedEmailMessage m, CancellationToken c = default) => throw new NotSupportedException();
    }
}

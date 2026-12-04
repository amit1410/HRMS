using HRMS.Application.Abstractions;
using HRMS.Application.Services;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence;
using HRMS.Infrastructure.Persistence.Catalog;
using HRMS.Infrastructure.Security;
using HRMS.Infrastructure.Email;
using HRMS.Infrastructure.Sharding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MySql.EntityFrameworkCore.Extensions;
using HRMS.Infrastructure.Reminders;
using HRMS.Infrastructure.Accrual;
using HRMS.Infrastructure.Attendance;
using HRMS.Infrastructure.Communication;
using HRMS.Infrastructure.Storage;
using HRMS.Infrastructure.BulkImport;
using Amazon.Runtime;
using Amazon.S3;

namespace HRMS.Infrastructure;

/// <summary>
/// DI registration for the Infrastructure layer: the two EF Core contexts (provider selected by
/// configuration), host-to-shard resolution, the Application-facing persistence abstractions, the password
/// hasher and the JWT token service.
/// </summary>
public static class DependencyInjection
{
    /// <summary>
    /// Registers only the catalog and password hashing services required by the one-time platform
    /// administrator bootstrap tool. This deliberately does not validate or register password-recovery,
    /// email, SMS, tenant, or hosted-worker infrastructure.
    /// </summary>
    public static IServiceCollection AddPlatformAdminBootstrapInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddDbContext<HrmsCatalogDbContext>(options =>
        {
            var catalogProvider = ConfiguredProvider.ResolveCatalogProvider(configuration);
            UseCatalogProvider(
                options,
                CatalogConnectionString(configuration, catalogProvider),
                catalogProvider,
                isDevelopment: false);
        });
        services.AddSingleton<IPasswordHasher, IdentityPasswordHasher>();

        return services;
    }

    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment? hostEnvironment = null,
        bool includeDeliveryInfrastructure = true)
    {
        // A host supplies the real environment. The Development fallback keeps the infrastructure
        // registration usable by lightweight tests that call this extension without a Generic Host.
        PasswordRecoveryProviderOptions? providerOptions = null;
        if (includeDeliveryInfrastructure)
        {
            providerOptions = PasswordRecoveryProviderOptions.Load(configuration, hostEnvironment?.IsDevelopment() ?? true);
            providerOptions.Validate(configuration);
            services.AddSingleton(providerOptions);
        }

        // Bound and validated here rather than through ValidateOnStart, which would pull the hosting
        // abstractions into the persistence layer. Eager is also strictly earlier: a template missing its
        // placeholder fails while services are being registered, before a host exists to serve anything.
        var sharding = configuration.GetSection(ShardingOptions.SectionName).Get<ShardingOptions>()
            ?? new ShardingOptions();

        if (sharding.Validate() is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        services.AddSingleton(Options.Create(sharding));

        var employeeBulkImportWorkerOptions = configuration.GetSection(EmployeeBulkImportWorkerOptions.SectionName)
            .Get<EmployeeBulkImportWorkerOptions>() ?? new EmployeeBulkImportWorkerOptions();
        if (employeeBulkImportWorkerOptions.Validate() is { } importWorkerProblem)
            throw new InvalidOperationException(importWorkerProblem);
        services.AddSingleton(Options.Create(employeeBulkImportWorkerOptions));
        services.AddHostedService<EmployeeBulkImportWorker>();

        var reminderOptions = configuration.GetSection(LeaveReminderOptions.SectionName).Get<LeaveReminderOptions>()
            ?? new LeaveReminderOptions();
        if (reminderOptions.Validate() is { } reminderProblem)
            throw new InvalidOperationException(reminderProblem);
        services.AddSingleton(reminderOptions);
        services.AddSingleton(Options.Create(reminderOptions));
        services.AddHostedService<LeaveApprovalReminderWorker>();

        var confirmationReminderOptions = configuration.GetSection(ConfirmationReminderOptions.SectionName).Get<ConfirmationReminderOptions>()
            ?? new ConfirmationReminderOptions();
        if (confirmationReminderOptions.Validate() is { } confirmationReminderProblem)
            throw new InvalidOperationException(confirmationReminderProblem);
        services.AddSingleton(confirmationReminderOptions);
        services.AddSingleton(Options.Create(confirmationReminderOptions));
        services.AddHostedService<ConfirmationReminderWorker>();

        var accrualOptions = configuration.GetSection(LeaveAccrualOptions.SectionName).Get<LeaveAccrualOptions>()
            ?? new LeaveAccrualOptions();
        services.AddSingleton(accrualOptions);
        services.AddSingleton(Options.Create(accrualOptions));
        services.AddHostedService<LeaveAccrualWorker>();

        var attendanceDeviceWorkerOptions = configuration.GetSection(AttendanceDeviceWorkerOptions.SectionName).Get<AttendanceDeviceWorkerOptions>()
            ?? new AttendanceDeviceWorkerOptions();
        if (attendanceDeviceWorkerOptions.Validate() is { } attendanceDeviceProblem)
            throw new InvalidOperationException(attendanceDeviceProblem);
        services.AddSingleton(attendanceDeviceWorkerOptions);
        services.AddSingleton(Options.Create(attendanceDeviceWorkerOptions));
        services.AddHostedService<AttendanceDevicePullWorker>();

        var welcomeOptions = configuration.GetSection(WelcomeInvitationOptions.SectionName).Get<WelcomeInvitationOptions>() ?? new WelcomeInvitationOptions();
        if (welcomeOptions.Validate() is { } welcomeProblem)
            throw new InvalidOperationException(welcomeProblem);
        services.AddSingleton(welcomeOptions);
        services.AddHostedService<WelcomeInvitationWorker>();
        services.AddScoped<IWelcomeInvitationProcessor, WelcomeInvitationProcessor>();

        services.AddMemoryCache();
        services.AddScoped<IShardContext, ShardContext>();
        services.AddScoped<ITenantShardResolver, TenantShardResolver>();
        services.AddSingleton<IShardConnectionStringFactory>(serviceProvider =>
            new ShardConnectionStringFactory(
                configuration,
                serviceProvider.GetRequiredService<IOptions<ShardingOptions>>(),
                serviceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ShardConnectionStringFactory>>(),
                hostEnvironment?.IsDevelopment() ?? false));

        // The catalog: one shared database, one connection string, no per-request variation. It is resolved
        // before any tenant is known, so it must never depend on anything request-scoped — which is why it
        // keeps the single-argument overload while the tenant context below does not.
        services.AddDbContext<HrmsCatalogDbContext>(options =>
        {
            // Resolve inside the options factory. WebApplicationFactory and other hosts can layer their
            // test/runtime configuration after service registration but before the context is requested.
            var catalogProvider = ConfiguredProvider.ResolveCatalogProvider(configuration);
            UseCatalogProvider(options, CatalogConnectionString(configuration, catalogProvider), catalogProvider, hostEnvironment?.IsDevelopment() ?? false);
        });

        // The tenant database, chosen per scope.
        //
        // The two-argument overload is what makes this possible: it hands the options lambda the *scoped*
        // service provider, so the shard selected for this scope can be read while the context's options are
        // being built. The context's own constructor is untouched.
        //
        // Three things silently break it, and none are caught by ValidateOnBuild or ValidateScopes, because
        // the container cannot see inside an options factory. Each fails at runtime with "Cannot resolve
        // scoped service 'IShardContext' from root provider":
        //
        //   * a singleton context lifetime  — AddDbContext(..., ServiceLifetime.Singleton) drags the options
        //     lifetime to singleton with it;
        //   * AddDbContextPool             — passes ServiceLifetime.Singleton unconditionally, so pooling is
        //     simply incompatible with a per-scope connection string;
        //   * AddDbContextFactory          — its lifetime parameter defaults to singleton.
        //
        // So scoped options is load-bearing and those three are forbidden here. ShardConnectionStringTests
        // pins it by asserting two scopes get two different connection strings, because nothing in DI will.
        //
        // The lambda runs once per scope, so it stays cheap and does no I/O: the catalog lookup already
        // happened in middleware, and this only reads its result.
        services.AddDbContext<HrmsDbContext>((serviceProvider, options) =>
        {
            var shard = serviceProvider.GetRequiredService<IShardContext>().Current;
            var connectionString = serviceProvider.GetRequiredService<IShardConnectionStringFactory>().For(shard);

            UseProvider(options, configuration, connectionString, tenantProvider: shard?.DatabaseProvider, isDevelopment: hostEnvironment?.IsDevelopment() ?? false);
            if (shard?.DatabaseProvider == DatabaseProviderType.MySql)
                options.AddInterceptors(serviceProvider.GetRequiredService<MySqlConcurrencyTokenInterceptor>());
        });

        // Application services depend on the abstractions; each resolves to the same scoped instance as its
        // context, so a request's changes are tracked and saved together.
        services.AddScoped<Func<IHrmsDbContext>>(sp => () => sp.GetRequiredService<IHrmsDbContext>());
        services.AddScoped<IHrmsDbContext>(sp => sp.GetRequiredService<HrmsDbContext>());
        services.AddScoped<IEmployeeImportPreflightReadStore, EmployeeImportPreflightReadStore>();
        services.AddScoped<IPermissionCatalogProvisioner, PermissionCatalogProvisioner>();
        services.AddScoped<IHrmsCatalogDbContext>(sp => sp.GetRequiredService<HrmsCatalogDbContext>());
        services.AddSingleton<IEmployeeImportWorkbookCipher, EmployeeImportWorkbookCipher>();
        var importStorageProvider = configuration["EmployeeImportStorage:Provider"];
        if (!string.IsNullOrWhiteSpace(importStorageProvider))
        {
            var storageOptions = EmployeeImportStorageOptions.LoadAndValidate(configuration, hostEnvironment);
            if (storageOptions.Provider == EmployeeImportStorageProvider.S3)
            {
                services.AddSingleton<IAmazonS3>(_ =>
                {
                    var s3Config = new AmazonS3Config
                    {
                        ServiceURL = storageOptions.Endpoint!.ToString().TrimEnd('/'),
                        AuthenticationRegion = storageOptions.Region,
                        ForcePathStyle = true,
                        Timeout = TimeSpan.FromSeconds(30),
                        MaxErrorRetry = 2
                    };
                    if (storageOptions.CredentialMode == EmployeeImportStorageCredentialMode.Static)
                    {
                        AWSCredentials credentials = string.IsNullOrWhiteSpace(storageOptions.SessionToken)
                            ? new BasicAWSCredentials(storageOptions.AccessKey, storageOptions.SecretKey)
                            : new SessionAWSCredentials(storageOptions.AccessKey, storageOptions.SecretKey, storageOptions.SessionToken);
                        return new AmazonS3Client(credentials, s3Config);
                    }
                    return new AmazonS3Client(s3Config);
                });
                services.AddScoped<IEmployeeImportObjectClient, S3EmployeeImportObjectClient>();
                services.AddScoped<IEmployeeImportWorkbookStore, S3EmployeeImportWorkbookStore>();
            }
            else
            {
                services.AddScoped<IEmployeeImportWorkbookStore, EncryptedFileEmployeeImportWorkbookStore>();
            }
        }
        else
        {
            // Compatibility for existing hosts: storage fails closed on first use until configured.
            services.AddScoped<IEmployeeImportWorkbookStore, EncryptedFileEmployeeImportWorkbookStore>();
        }
        services.AddScoped<IEmployeeImportWorkbookReader>(sp => sp.GetRequiredService<IEmployeeImportWorkbookStore>());
        services.AddScoped<IEmployeeSerializationLock>(sp =>
        {
            var shard = sp.GetRequiredService<IShardContext>().Current;
            return shard?.DatabaseProvider == DatabaseProviderType.MySql
                ? sp.GetRequiredService<MySqlLeaveRequestSubmissionLock>()
                : sp.GetRequiredService<SqlServerLeaveRequestSubmissionLock>();
        });
        services.AddScoped<SqlServerLeaveRequestSubmissionLock>();
        services.AddScoped<MySqlLeaveRequestSubmissionLock>();
        services.AddScoped<MySqlConcurrencyTokenGenerator>();
        services.AddScoped<MySqlConcurrencyTokenInterceptor>();
        services.AddScoped<SqlServerEmployeeCodeSequenceUpdater>();
        services.AddScoped<MySqlEmployeeCodeSequenceUpdater>();
        services.AddScoped<IEmployeeCodeSequenceUpdater>(sp =>
            sp.GetRequiredService<IShardContext>().Current?.DatabaseProvider == DatabaseProviderType.MySql
                ? sp.GetRequiredService<MySqlEmployeeCodeSequenceUpdater>()
                : sp.GetRequiredService<SqlServerEmployeeCodeSequenceUpdater>());
        services.AddScoped<ILeaveRequestSubmissionLock>(sp =>
            (ILeaveRequestSubmissionLock)sp.GetRequiredService<IEmployeeSerializationLock>());
        services.AddScoped<IDatabaseTransientErrorClassifier>(sp =>
            sp.GetRequiredService<IShardContext>().Current?.DatabaseProvider == DatabaseProviderType.MySql
                ? sp.GetRequiredService<MySqlTransientErrorClassifier>()
                : sp.GetRequiredService<SqlServerLeaveRequestSubmissionDeadlockClassifier>());

        services.AddScoped<SqlServerLeaveRequestSubmissionDeadlockClassifier>();
        services.AddScoped<MySqlTransientErrorClassifier>();
        services.AddScoped<ILeaveRequestSubmissionDeadlockClassifier>(sp =>
            (ILeaveRequestSubmissionDeadlockClassifier)sp.GetRequiredService<IDatabaseTransientErrorClassifier>());

        services.AddSingleton<IPasswordHasher, IdentityPasswordHasher>();
        services.AddSingleton<IJwtTokenService, JwtTokenService>();
        services.TryAddScoped<IPlatformContext, NullPlatformContext>();
        if (includeDeliveryInfrastructure)
        {
            IEmailSender CreateEmailSender(IServiceProvider serviceProvider, string provider, string emailSection = "Email") =>
                string.Equals(provider, "Fake", StringComparison.OrdinalIgnoreCase)
                    ? new DevelopmentEmailSender(
                        serviceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DevelopmentEmailSender>>(),
                        hostEnvironment?.IsDevelopment() ?? true)
                    : new SmtpEmailSender(
                        configuration,
                        serviceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SmtpEmailSender>>(),
                        emailSection);
            services.AddSingleton<IEmailSender>(serviceProvider => CreateEmailSender(serviceProvider, providerOptions!.EmailProvider));
            const string welcomeEmailSection = WelcomeInvitationOptions.SectionName + ":Email";
            if (configuration[$"{welcomeEmailSection}:Provider"] is { Length: > 0 } welcomeProvider)
            {
                if (!string.Equals(welcomeProvider, "Smtp", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(welcomeProvider, "Fake", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Welcome invitation email provider must be Smtp or Fake.");
                services.AddScoped<IWelcomeInvitationEmailSender>(serviceProvider =>
                    string.IsNullOrWhiteSpace(welcomeOptions.TargetTenantCode) || string.Equals(
                        serviceProvider.GetRequiredService<IShardContext>().Current?.TenantCode,
                        welcomeOptions.TargetTenantCode, StringComparison.OrdinalIgnoreCase)
                        ? CreateEmailSender(serviceProvider, welcomeProvider, welcomeEmailSection)
                        : serviceProvider.GetRequiredService<IEmailSender>());
            }
            services.AddSingleton<ITenantPasswordRecoveryEmailSender>(serviceProvider =>
                string.Equals(providerOptions!.EffectiveTenantEmailProvider, providerOptions.EmailProvider, StringComparison.OrdinalIgnoreCase)
                    ? serviceProvider.GetRequiredService<IEmailSender>()
                    : CreateEmailSender(serviceProvider, providerOptions.EffectiveTenantEmailProvider));
            services.AddHttpClient<Msg91SmsOtpSender>(client =>
            {
                client.BaseAddress = new Uri(configuration["Msg91:BaseUrl"] ?? "https://control.msg91.com/api/v5/");
                client.Timeout = TimeSpan.FromSeconds(10);
            });
            services.AddSingleton<ISmsOtpSender>(serviceProvider =>
                string.Equals(providerOptions!.SmsProvider, "Fake", StringComparison.OrdinalIgnoreCase)
                    ? new DevelopmentSmsOtpSender(hostEnvironment?.IsDevelopment() ?? true)
                    : serviceProvider.GetRequiredService<Msg91SmsOtpSender>());
        }

        // Singleton: it creates the scope each organization is provisioned in rather than living in one.
        services.AddSingleton<TenantProvisioningService>();
        services.AddSingleton<ITenantProvisioningService>(sp => sp.GetRequiredService<TenantProvisioningService>());
        services.AddScoped<MySqlTenantOnboarding>();
        services.AddScoped<IPlatformTenantService, PlatformTenantService>();
        services.AddScoped<IPlatformPasswordRecoveryService, PlatformPasswordRecoveryService>();

        return services;
    }

    /// <summary>
    /// The catalog's migrations-history table, named rather than left to default.
    /// <para>
    /// Both contexts would otherwise use <c>__EFMigrationsHistory</c>. That is correct while they are in
    /// separate databases, and quietly destructive if anyone ever points them at the same one: two unrelated
    /// migration chains would interleave in one table, and EF would read another chain's applied migrations
    /// as its own — skipping migrations that were never applied, or trying to apply ones that were. Naming
    /// this one makes that configuration merely unusual instead of silently wrong.
    /// </para>
    /// </summary>
    internal const string CatalogHistoryTable = "__EFMigrationsHistoryCatalog";

    /// <summary>
    /// Applies the provider selected by <c>Database:Provider</c> to one connection string. Every context
    /// goes through this, so they can never end up on different providers — a state in which the catalog
    /// would resolve a tenant whose own database could not then be opened.
    /// <para>
    /// The migrations assembly is the same for every context because they all live in this assembly; their
    /// migration <em>chains</em> are still separate, since each context has its own history table.
    /// </para>
    /// </summary>
    private static void UseProvider(
        DbContextOptionsBuilder options,
        IConfiguration configuration,
        string connectionString,
        string? historyTable = null,
        DatabaseProviderType? tenantProvider = null,
        bool isDevelopment = true)
    {
        if (ConfiguredProvider.IsSqlite(configuration))
        {
            // No history table to name: the SQLite development path builds the schema from the model with
            // EnsureCreated and never touches migrations.
            options.UseSqlite(connectionString);
            return;
        }

        if (tenantProvider is not null
            && tenantProvider is not DatabaseProviderType.SqlServer
            && tenantProvider is not DatabaseProviderType.MySql)
        {
            throw new InvalidOperationException(
                $"DatabaseProviderNotSupported: tenant provider '{tenantProvider}' is not supported.");
        }

        if (tenantProvider is DatabaseProviderType.MySql)
        {
            options.UseMySQL(
                MySqlConnectionStringNormalizer.ForRuntime(connectionString, isDevelopment),
                mysql => mysql.MigrationsAssembly(DatabaseProviderNames.MySqlMigrationsAssembly));
            return;
        }

        options.UseSqlServer(connectionString, sql =>
        {
            sql.MigrationsAssembly(typeof(HrmsDbContext).Assembly.FullName);

            if (historyTable is not null)
            {
                sql.MigrationsHistoryTable(historyTable);
            }
        });
    }

    private static void UseCatalogProvider(
        DbContextOptionsBuilder options,
        string connectionString,
        ConfiguredProvider.CatalogProviderKind provider,
        bool isDevelopment = true)
    {
        switch (provider)
        {
            case ConfiguredProvider.CatalogProviderKind.Sqlite:
                options.UseSqlite(connectionString);
                return;

            case ConfiguredProvider.CatalogProviderKind.MySql:
                options.UseMySQL(
                    MySqlConnectionStringNormalizer.ForRuntime(connectionString, isDevelopment),
                    mysql => mysql.MigrationsAssembly(DatabaseProviderNames.MySqlCatalogMigrationsAssembly));
                return;

            case ConfiguredProvider.CatalogProviderKind.SqlServer:
                options.UseSqlServer(connectionString, sql =>
                {
                    sql.MigrationsAssembly(typeof(HrmsCatalogDbContext).Assembly.FullName);
                    sql.MigrationsHistoryTable(CatalogHistoryTable);
                });
                return;

            default:
                throw new InvalidOperationException(
                    $"DatabaseProviderNotSupported: catalog provider '{provider}' is not supported.");
        }
    }

    private static string CatalogConnectionString(
        IConfiguration configuration,
        ConfiguredProvider.CatalogProviderKind provider) =>
        ConfiguredProvider.ResolveCatalogConnectionString(configuration, provider);
}

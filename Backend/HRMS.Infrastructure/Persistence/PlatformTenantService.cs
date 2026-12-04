using System.Security.Cryptography;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.PlatformTenants;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence.Catalog;
using HRMS.Infrastructure.Sharding;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using HRMS.Infrastructure.Persistence.Seed;
using HRMS.Domain.Authorization;
using MySql.Data.MySqlClient;

namespace HRMS.Infrastructure.Persistence;

/// <summary>
/// Orchestrates platform onboarding. The catalog row is deliberately inserted as Inactive and is only
/// activated after the existing idempotent shard provisioning and initial-admin creation both succeed.
/// </summary>
public sealed class PlatformTenantService : IPlatformTenantService
{
    private readonly IHrmsCatalogDbContext _catalog;
    private readonly ITenantProvisioningService _provisioning;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly IPlatformContext _actor;
    private readonly ILogger<PlatformTenantService> _logger;

    public PlatformTenantService(
        IHrmsCatalogDbContext catalog,
        ITenantProvisioningService provisioning,
        IServiceScopeFactory scopeFactory,
        IPasswordHasher passwordHasher,
        IHostEnvironment environment,
        IConfiguration configuration,
        IPlatformContext actor,
        ILogger<PlatformTenantService> logger)
    {
        _catalog = catalog;
        _provisioning = provisioning;
        _scopeFactory = scopeFactory;
        _passwordHasher = passwordHasher;
        _environment = environment;
        _configuration = configuration;
        _actor = actor;
        _logger = logger;
    }

    public async Task<Result<IReadOnlyList<PlatformTenantListItemDto>>> ListAsync(CancellationToken cancellationToken = default)
    {
        var tenants = await _catalog.Tenants.AsNoTracking().OrderBy(x => x.TenantCode)
            .Select(x => new { x.Id, x.TenantCode, x.TenantName, x.Host, x.DatabaseProvider, x.ShardKey, x.Status })
            .ToListAsync(cancellationToken);
        return Result<IReadOnlyList<PlatformTenantListItemDto>>.Success(
            tenants.Select(x => new PlatformTenantListItemDto(
                x.Id, x.TenantCode, x.TenantName, x.Host, x.DatabaseProvider, x.ShardKey, x.Status, WebUrl(x.Host))).ToList());
    }

    public async Task<Result<PlatformTenantDetailDto>> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var tenant = await _catalog.Tenants.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        return tenant is null
            ? Result<PlatformTenantDetailDto>.NotFound("Tenant was not found.")
            : Result<PlatformTenantDetailDto>.Success(ToDetail(tenant));
    }

    public async Task<Result<PlatformTenantDetailDto>> CreateAsync(
        CreatePlatformTenantRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!InitialAdministratorInvitationsConfigured())
        {
            return Result<PlatformTenantDetailDto>.Invalid(
                "Initial administrator invitations are not configured. Onboarding is unavailable until the SMTP invitation provider is configured.");
        }

        var tenantCode = request.TenantCode.Trim().ToUpperInvariant();
        var host = request.Host.Trim().ToLowerInvariant();
        var shardKey = request.ShardKey.Trim().ToLowerInvariant();
        var adminEmail = request.InitialAdminEmail.Trim().ToLowerInvariant();

        var shapeError = ValidateNormalizedValues(tenantCode, host, shardKey, _environment.IsDevelopment());
        if (shapeError is not null)
            return Result<PlatformTenantDetailDto>.Invalid(shapeError.Value.Field, shapeError.Value.Message);
        if (IsReservedPlatformHost(host))
            return Result<PlatformTenantDetailDto>.Invalid(nameof(request.Host), "The platform host is reserved for platform administration.");
        if (request.DatabaseProvider is not (DatabaseProviderType.SqlServer or DatabaseProviderType.MySql))
            return Result<PlatformTenantDetailDto>.Invalid(nameof(request.DatabaseProvider), "DatabaseProvider is not supported.");

        var existingStatus = await _catalog.Tenants.Where(x => x.TenantCode.ToUpper() == tenantCode)
            .Select(x => (TenantStatus?)x.Status).SingleOrDefaultAsync(cancellationToken);
        if (existingStatus == TenantStatus.Inactive)
            return Result<PlatformTenantDetailDto>.Conflict("TenantCode is already in use by an Inactive tenant. Open its details and select Retry Provisioning.");
        if (existingStatus is not null)
            return Result<PlatformTenantDetailDto>.Conflict("TenantCode is already in use.");
        if (await _catalog.Tenants.AnyAsync(x => x.Host.ToLower() == host, cancellationToken))
            return Result<PlatformTenantDetailDto>.Conflict("Host is already in use.");
        if (await _catalog.Tenants.AnyAsync(x => x.ShardKey.ToLower() == shardKey, cancellationToken))
            return Result<PlatformTenantDetailDto>.Conflict("ShardKey is already in use.");

        var tenant = new Tenant
        {
            Id = Guid.NewGuid(),
            TenantCode = tenantCode,
            TenantName = request.TenantName.Trim(),
            Host = host,
            ShardKey = shardKey,
            DatabaseProvider = request.DatabaseProvider,
            Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim(),
            Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim(),
            Address = string.IsNullOrWhiteSpace(request.Address) ? null : request.Address.Trim(),
            Status = TenantStatus.Inactive
        };

        return await OnboardAsync(tenant, request.FirstName, request.LastName, adminEmail, retry: false, cancellationToken);
    }

    public async Task<Result<PlatformTenantDetailDto>> UpdateInactiveAsync(
        Guid id,
        UpdateInactivePlatformTenantRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenant = await _catalog.Tenants.Include(x => x.Branding).SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (tenant is null)
            return Result<PlatformTenantDetailDto>.NotFound("Tenant was not found.");

        var host = request.Host.Trim().ToLowerInvariant();
        var shapeError = ValidateNormalizedValues(tenant.TenantCode, host, tenant.ShardKey, _environment.IsDevelopment());
        if (shapeError is not null)
            return Result<PlatformTenantDetailDto>.Invalid(shapeError.Value.Field, shapeError.Value.Message);
        if (IsReservedPlatformHost(host))
            return Result<PlatformTenantDetailDto>.Invalid(nameof(request.Host), "The platform host is reserved for platform administration.");
        if (string.IsNullOrWhiteSpace(request.TenantName))
            return Result<PlatformTenantDetailDto>.Invalid(nameof(request.TenantName), "TenantName is required.");
        if (await _catalog.Tenants.AnyAsync(x => x.Id != id && x.Host.ToLower() == host, cancellationToken))
            return Result<PlatformTenantDetailDto>.Conflict("Host is already in use.");

        tenant.Host = host;
        tenant.TenantName = request.TenantName.Trim();
        tenant.Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim();
        tenant.Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim();
        tenant.Address = string.IsNullOrWhiteSpace(request.Address) ? null : request.Address.Trim();
        if (tenant.Branding is not null)
        {
            tenant.Branding.DisplayName = tenant.TenantName;
            tenant.Branding.SupportEmail = tenant.Email;
        }

        try
        {
            await _catalog.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return Result<PlatformTenantDetailDto>.Conflict("Tenant details could not be saved because the host is already in use.");
        }

        _logger.LogInformation("Platform tenant {Action} by {ActorUserId}: {TenantId} {TenantCode}.",
            "edited", _actor.UserId, tenant.Id, tenant.TenantCode);
        return Result<PlatformTenantDetailDto>.Success(ToDetail(tenant), "Tenant details updated.");
    }

    public Task<Result<PlatformTenantDetailDto>> ActivateAsync(Guid id, CancellationToken cancellationToken = default) =>
        SetStatusAsync(id, TenantStatus.Active, cancellationToken);

    public Task<Result<PlatformTenantDetailDto>> DeactivateAsync(Guid id, CancellationToken cancellationToken = default) =>
        SetStatusAsync(id, TenantStatus.Inactive, cancellationToken);

    private async Task<Result<PlatformTenantDetailDto>> SetStatusAsync(
        Guid id,
        TenantStatus status,
        CancellationToken cancellationToken)
    {
        var tenant = await _catalog.Tenants.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (tenant is null)
            return Result<PlatformTenantDetailDto>.NotFound("Tenant was not found.");
        if (tenant.Status == status)
            return Result<PlatformTenantDetailDto>.Success(ToDetail(tenant), $"Tenant is already {status}.");
        if (tenant.Status == TenantStatus.Suspended)
            return Result<PlatformTenantDetailDto>.Conflict("Suspended tenants must be handled by the existing suspension workflow.");

        tenant.Status = status;
        try
        {
            await _catalog.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return Result<PlatformTenantDetailDto>.Conflict("Tenant status could not be updated.");
        }

        _logger.LogInformation("Platform tenant {Action} by {ActorUserId}: {TenantId} {TenantCode} at {UtcNow}.",
            status == TenantStatus.Active ? "activated" : "deactivated", _actor.UserId, tenant.Id, tenant.TenantCode, DateTime.UtcNow);
        return Result<PlatformTenantDetailDto>.Success(ToDetail(tenant), $"Tenant {status.ToString().ToLowerInvariant()} successfully.");
    }

    public async Task<Result<PlatformTenantDetailDto>> RetryProvisioningAsync(
        Guid id,
        RetryPlatformTenantRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!InitialAdministratorInvitationsConfigured())
            return Result<PlatformTenantDetailDto>.Invalid(
                "Initial administrator invitations are not configured. Retry is unavailable until the SMTP invitation provider is configured.");

        var tenant = await _catalog.Tenants.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (tenant is null)
            return Result<PlatformTenantDetailDto>.NotFound("Tenant was not found.");
        if (tenant.Status != TenantStatus.Inactive)
            return Result<PlatformTenantDetailDto>.Conflict("Only an Inactive tenant can be retried. Active and Suspended tenants are not eligible.");

        var adminEmail = request.InitialAdminEmail.Trim().ToLowerInvariant();
        var shapeError = ValidateNormalizedValues(tenant.TenantCode, tenant.Host, tenant.ShardKey, true);
        if (shapeError is not null)
            return Result<PlatformTenantDetailDto>.Invalid(shapeError.Value.Field, shapeError.Value.Message);
        if (tenant.DatabaseProvider is not (DatabaseProviderType.SqlServer or DatabaseProviderType.MySql))
            return Result<PlatformTenantDetailDto>.Invalid(nameof(tenant.DatabaseProvider), "DatabaseProvider is not supported.");
        if (string.IsNullOrWhiteSpace(request.FirstName) || string.IsNullOrWhiteSpace(request.LastName) || string.IsNullOrWhiteSpace(adminEmail))
            return Result<PlatformTenantDetailDto>.Invalid("InitialAdmin", "Initial administrator name and email are required for retry.");
        try
        {
            if (!new System.Net.Mail.MailAddress(adminEmail).Address.Equals(adminEmail, StringComparison.OrdinalIgnoreCase))
                return Result<PlatformTenantDetailDto>.Invalid(nameof(request.InitialAdminEmail), "InitialAdminEmail is invalid.");
        }
        catch (FormatException)
        {
            return Result<PlatformTenantDetailDto>.Invalid(nameof(request.InitialAdminEmail), "InitialAdminEmail is invalid.");
        }

        if (await _catalog.Tenants.AnyAsync(x => x.Id != id && x.TenantCode.ToUpper() == tenant.TenantCode, cancellationToken)
            || await _catalog.Tenants.AnyAsync(x => x.Id != id && x.Host.ToLower() == tenant.Host, cancellationToken)
            || await _catalog.Tenants.AnyAsync(x => x.Id != id && x.ShardKey.ToLower() == tenant.ShardKey, cancellationToken))
            return Result<PlatformTenantDetailDto>.Conflict("Tenant routing identity is no longer unique; operator diagnosis is required.");

        return await OnboardAsync(tenant, request.FirstName, request.LastName, adminEmail, retry: true, cancellationToken);
    }

    private async Task<Result<PlatformTenantDetailDto>> OnboardAsync(
        Tenant tenant, string firstName, string lastName, string adminEmail, bool retry,
        CancellationToken cancellationToken)
    {
        var shard = new ShardDescriptor(
            tenant.Id, tenant.TenantCode, tenant.Host, tenant.ShardKey, tenant.Status, tenant.DatabaseProvider);
        var phase = "CatalogRegistration";
        var registered = retry;
        try
        {
            using var scope = tenant.DatabaseProvider == DatabaseProviderType.MySql &&
                !ConfiguredProvider.IsSqlite(_configuration) ? _scopeFactory?.CreateScope() : null;
            var managed = scope?.ServiceProvider.GetRequiredService<MySqlTenantOnboarding>();
            await using var managedCatalog = managed?.OpenCatalog();
            IHrmsCatalogDbContext catalog = managedCatalog is null ? _catalog : managedCatalog;
            await using var shardLock = managed is null ? null : await managed.LockShardAsync(shard, cancellationToken);

            if (!retry)
            {
                if (managed is not null)
                    await managed.AssertFreshShardAsync(shardLock!, shard, cancellationToken);
                catalog.Tenants.Add(tenant);
                await catalog.SaveChangesAsync(cancellationToken);
                registered = true;
            }
            else if (managed is not null)
            {
                tenant = await catalog.Tenants.SingleAsync(row => row.Id == shard.TenantId, cancellationToken);
                if (tenant.Status != TenantStatus.Inactive)
                    return Result<PlatformTenantDetailDto>.Conflict("Only an Inactive tenant can be retried.");
                if (tenant.Host != shard.Host || tenant.ShardKey != shard.ShardKey || tenant.TenantCode != shard.TenantCode)
                    return Result<PlatformTenantDetailDto>.Conflict("The tenant routing identity changed. Reload it before retrying.");
            }

            phase = "CatalogBranding";
            await EnsureDefaultBrandingAsync(catalog, tenant, cancellationToken);
            phase = "DatabaseProvisioning";
            await using var managedDb = managed?.OpenShard(shard, scope!.ServiceProvider);
            if (managed is not null)
            {
                await managed.PrepareShardAsync(shardLock!, managedDb!, shard, retry, cancellationToken);
                var detached = await catalog.Tenants.AsNoTracking().SingleAsync(row => row.Id == shard.TenantId, cancellationToken);
                await scope!.ServiceProvider.GetRequiredService<TenantProvisioningService>()
                    .PrepareAndSeedAsync(managedDb!, detached, shard, scope.ServiceProvider, cancellationToken);
            }
            else
            {
                await _provisioning.ProvisionAsync(shard, cancellationToken);
                if (retry)
                    await _provisioning.SynchronizeTenantIdentityAsync(shard, cancellationToken);
            }

            phase = "InitialAdminCreation";
            using var tenantScope = managedDb is null ? _scopeFactory!.CreateScope() : null;
            if (tenantScope is not null)
                tenantScope.ServiceProvider.GetRequiredService<IShardContext>().Use(shard);
            var db = managedDb ?? tenantScope!.ServiceProvider.GetRequiredService<HrmsDbContext>();
            var temporaryPassword = await CreateInitialAdminAsync(
                db, tenant, firstName, lastName, adminEmail, cancellationToken);

            phase = "TenantActivation";
            await ActivateTenantCopyAsync(db, tenant, synchronizeIdentity: managed is not null && retry, cancellationToken);
            tenant.Status = TenantStatus.Active;
            await catalog.SaveChangesAsync(cancellationToken);
            if (scope?.ServiceProvider.GetService<IMemoryCache>() is { } cache)
                TenantShardResolver.Invalidate(cache, tenant.Host);
            _logger.LogInformation(
                "Platform tenant onboarding completed by {ActorUserId}: {TenantId} {TenantCode} {Host} {Provider}.",
                _actor.UserId, tenant.Id, tenant.TenantCode, tenant.Host, tenant.DatabaseProvider);
            return Result<PlatformTenantDetailDto>.Success(
                ToDetail(tenant, adminEmail, temporaryPassword),
                retry ? "Tenant provisioning retry completed successfully." : "Tenant created successfully.");
        }
        catch (DbUpdateException ex) when (!registered && IsTenantIdentityConflict(ex))
        {
            return Result<PlatformTenantDetailDto>.Conflict("Tenant identity already exists.");
        }
        catch (TenantProvisioningException ex) when (ex.Code is "MySqlShardAlreadyExists" or "MySqlOnboardingInProgress")
        {
            return Result<PlatformTenantDetailDto>.Conflict(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                "Platform tenant onboarding failed for {TenantId} {TenantCode} {Provider}. "
                + "ProvisioningPhase={ProvisioningPhase} ErrorCode={ErrorCode}.",
                tenant.Id, tenant.TenantCode, tenant.DatabaseProvider, phase, SafeErrorCode(ex));
            var detail = ex is TenantProvisioningException classified ? classified.Message : $"The {phase} step failed.";
            var recovery = registered
                ? "The tenant remains Inactive. Review the failure, then use Retry Provisioning from its details."
                : "Tenant registration did not complete.";
            return Result<PlatformTenantDetailDto>.Unavailable($"Tenant provisioning failed. {detail} {recovery}");
        }
    }

    public async Task<Result<ResetTenantAdminPasswordResponse>> ResetTenantAdminPasswordAsync(
        Guid id,
        ResetTenantAdminPasswordRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!_environment.IsDevelopment())
            return Result<ResetTenantAdminPasswordResponse>.Forbidden(
                "Tenant administrator password reset is available only in Development.");

        var tenant = await _catalog.Tenants.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (tenant is null)
            return Result<ResetTenantAdminPasswordResponse>.NotFound("Tenant was not found.");
        if (tenant.Status != TenantStatus.Active)
            return Result<ResetTenantAdminPasswordResponse>.Conflict(
                "Tenant administrator password reset requires an Active tenant.");

        var requestedEmail = string.IsNullOrWhiteSpace(request.AdminEmail)
            ? null
            : request.AdminEmail.Trim().ToLowerInvariant();

        using var scope = _scopeFactory.CreateScope();
        var provider = scope.ServiceProvider;
        var shard = new ShardDescriptor(
            tenant.Id, tenant.TenantCode, tenant.Host, tenant.ShardKey, tenant.Status, tenant.DatabaseProvider);
        provider.GetRequiredService<IShardContext>().Use(shard);
        var db = provider.GetRequiredService<HrmsDbContext>();

        var admins = await db.Users.IgnoreQueryFilters()
            .Where(user => user.TenantId == tenant.Id && user.IsActive
                && db.UserRoles.IgnoreQueryFilters().Any(role => role.UserId == user.Id
                    && role.TenantId == tenant.Id
                    && role.RoleId == SeedData.RoleId(RoleNames.TenantAdmin)))
            .OrderBy(user => user.Email)
            .ToListAsync(cancellationToken);

        if (admins.Count == 0)
            return Result<ResetTenantAdminPasswordResponse>.Conflict(
                "No active TenantAdmin account exists for this tenant.");

        User? target;
        if (requestedEmail is null)
        {
            if (admins.Count != 1)
                return Result<ResetTenantAdminPasswordResponse>.Conflict(
                    "Multiple active TenantAdmin accounts exist. Specify AdminEmail to select one.");
            target = admins[0];
        }
        else
        {
            target = admins.SingleOrDefault(user =>
                string.Equals(user.Email, requestedEmail, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                return Result<ResetTenantAdminPasswordResponse>.NotFound(
                    "The selected active TenantAdmin account was not found.");
        }

        var temporaryPassword = GenerateTemporaryPassword();
        target.PasswordHash = _passwordHasher.Hash(temporaryPassword);
        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Development TenantAdmin password reset completed by {ActorUserId}: {TenantId} {TenantCode} {UserId}.",
            _actor.UserId, tenant.Id, tenant.TenantCode, target.Id);

        return Result<ResetTenantAdminPasswordResponse>.Success(
            new ResetTenantAdminPasswordResponse(
                tenant.Id,
                tenant.TenantCode,
                tenant.TenantName,
                target.Email,
                temporaryPassword,
                "Temporary password generated. Copy it now; it will not be shown again."));
    }

    private static async Task ActivateTenantCopyAsync(
        HrmsDbContext db, Tenant tenant, bool synchronizeIdentity, CancellationToken cancellationToken)
    {
        var tenantCopy = await db.Tenants.SingleAsync(x => x.Id == tenant.Id, cancellationToken);
        if (synchronizeIdentity)
        {
            tenantCopy.TenantCode = tenant.TenantCode;
            tenantCopy.Host = tenant.Host;
            tenantCopy.ShardKey = tenant.ShardKey;
        }
        tenantCopy.Status = TenantStatus.Active;
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task EnsureDefaultBrandingAsync(
        IHrmsCatalogDbContext catalog, Tenant tenant, CancellationToken cancellationToken)
    {
        if (await catalog.TenantBranding.AnyAsync(x => x.TenantId == tenant.Id, cancellationToken))
            return;

        catalog.TenantBranding.Add(new TenantBranding
        {
            TenantId = tenant.Id,
            IsPublic = true,
            DisplayName = tenant.TenantName,
            PrimaryColor = "#1D4ED8",
            WelcomeMessage = null,
            SupportEmail = tenant.Email,
            SsoEnabled = false,
            SsoProviderName = null
        });
        await catalog.SaveChangesAsync(cancellationToken);
    }

    private async Task<string> CreateInitialAdminAsync(
        HrmsDbContext db,
        Tenant tenant,
        string firstName,
        string lastName,
        string adminEmail,
        CancellationToken cancellationToken)
    {
        var existing = await db.Users.IgnoreQueryFilters()
            .SingleOrDefaultAsync(x => x.TenantId == tenant.Id && x.Email.ToLower() == adminEmail, cancellationToken);
        if (existing is not null)
        {
            var hasTenantAdminRole = existing.IsActive && await db.UserRoles.IgnoreQueryFilters().AnyAsync(
                x => x.UserId == existing.Id && x.TenantId == tenant.Id && x.RoleId == SeedData.RoleId(RoleNames.TenantAdmin),
                cancellationToken);
            if (!hasTenantAdminRole)
                throw new InvalidOperationException("An existing initial administrator is inactive or lacks the tenant administrator role.");
            return string.Empty;
        }

        var password = GenerateTemporaryPassword();
        var user = new User
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            Email = adminEmail,
            FirstName = firstName.Trim(),
            LastName = lastName.Trim(),
            PasswordHash = _passwordHasher.Hash(password),
            IsActive = true
        };
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole
        {
            UserId = user.Id,
            TenantId = tenant.Id,
            RoleId = SeedData.RoleId(RoleNames.TenantAdmin)
        });
        await db.SaveChangesAsync(cancellationToken);
        return password;
    }

    private PlatformTenantDetailDto ToDetail(Tenant tenant, string? adminEmail = null, string? temporaryPassword = null) => new(
        tenant.Id, tenant.TenantCode, tenant.TenantName, tenant.Host, tenant.DatabaseProvider,
        tenant.ShardKey, tenant.Status, tenant.Email, tenant.Phone, tenant.Address, WebUrl(tenant.Host),
        adminEmail, temporaryPassword);

    private string WebUrl(string host) => (_configuration["Frontend:TenantWebUrlTemplate"] ?? "http://{host}")
        .Replace("{host}", host, StringComparison.Ordinal);

    private bool IsReservedPlatformHost(string host)
    {
        var configuredHosts = _configuration.GetSection("Platform:AllowedHosts").Get<string[]>()
            ?? ["platform.localhost"];
        return configuredHosts.Any(configured => string.Equals(configured, host, StringComparison.OrdinalIgnoreCase));
    }

    private static string SafeErrorCode(Exception exception)
    {
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is TenantProvisioningException classified)
                return classified.Code;
            if (cause is MySqlException mysql)
                return $"MySqlError_{mysql.Number}";
        }
        return "TenantProvisioningFailed";
    }

    private static bool IsTenantIdentityConflict(DbUpdateException exception)
    {
        for (var cause = exception.InnerException; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case MySqlException { Number: 1062 } mysql:
                    // MySQL ends the duplicate-entry diagnostic with the quoted index, after the duplicate value.
                    var message = mysql.Message.TrimEnd();
                    var end = message.EndsWith('\'') ? message.Length - 1 : -1;
                    var start = end > 0 ? message.LastIndexOf('\'', end - 1) : -1;
                    if (start < 0) return false;
                    var key = message[(start + 1)..end].Split('.');
                    return (key.Length == 1 || key[^2].Equals("Tenants", StringComparison.OrdinalIgnoreCase))
                        && IsTenantIdentityIndex(key[^1]);
                case SqlException sql:
                    return sql.Errors.Cast<SqlError>().Any(IsSqlServerTenantIdentityConflict);
                case SqliteException { SqliteExtendedErrorCode: 2067 } sqlite:
                    // SQLite reports the indexed column rather than the index name.
                    return sqlite.Message.EndsWith("UNIQUE constraint failed: Tenants.TenantCode'.", StringComparison.Ordinal)
                        || sqlite.Message.EndsWith("UNIQUE constraint failed: Tenants.Host'.", StringComparison.Ordinal)
                        || sqlite.Message.EndsWith("UNIQUE constraint failed: Tenants.ShardKey'.", StringComparison.Ordinal);
            }
        }

        return false;
    }

    private static bool IsSqlServerTenantIdentityConflict(SqlError error)
    {
        if (error.Number is not (2601 or 2627)) return false;

        // The two quoted identifiers precede any diagnostic values. 2601 reports table/index;
        // 2627 reports constraint/table. Do not match an index name in the supplied value.
        var parts = error.Message.Split('\'', 5);
        if (parts.Length != 5) return false;
        var (table, index) = error.Number == 2601 ? (parts[1], parts[3]) : (parts[3], parts[1]);
        return table.Split('.')[^1].Equals("Tenants", StringComparison.OrdinalIgnoreCase)
            && IsTenantIdentityIndex(index);
    }

    private static bool IsTenantIdentityIndex(string name) =>
        name.Equals("IX_Tenants_TenantCode", StringComparison.OrdinalIgnoreCase)
        || name.Equals("IX_Tenants_Host", StringComparison.OrdinalIgnoreCase)
        || name.Equals("IX_Tenants_ShardKey", StringComparison.OrdinalIgnoreCase);

    private static (string Field, string Message)? ValidateNormalizedValues(
        string code, string host, string shardKey, bool developmentHostRequired)
    {
        if (Uri.CheckHostName(host) is not UriHostNameType.Dns)
            return ("Host", "Host must be a valid DNS host name.");
        if (host.Contains("..", StringComparison.Ordinal) || host.StartsWith('.') || host.EndsWith('.'))
            return ("Host", "Host must be a valid DNS host name.");
        if (developmentHostRequired &&
            (!host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
             || host[..^".localhost".Length].Length == 0
             || host[..^".localhost".Length].Contains('.', StringComparison.Ordinal)))
            return ("Host", "Development tenant hosts must use the supported <workspace>.localhost format.");
        if (code.Length is < 2 or > 20)
            return ("TenantCode", "TenantCode must be between 2 and 20 characters.");
        if (code.Any(character => !char.IsAsciiLetterOrDigit(character)))
            return ("TenantCode", "TenantCode must contain only letters and digits.");
        if (shardKey.Length is < 1 or > 64)
            return ("ShardKey", "ShardKey must be between 1 and 64 characters.");
        if (!char.IsAsciiLetterLower(shardKey[0]) && !char.IsAsciiDigit(shardKey[0]) ||
            shardKey.Any(character => !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character is not ('-' or '_')))
            return ("ShardKey", "ShardKey must start with a lowercase letter or digit and contain only lowercase letters, digits, '-' or '_'.");
        return null;
    }

    private static string GenerateTemporaryPassword()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes).Replace('+', 'x').Replace('/', 'y').TrimEnd('=');
    }

    private bool InitialAdministratorInvitationsConfigured() =>
        _environment.IsDevelopment()
        || string.Equals(
            _configuration["Email:Provider"] ?? _configuration["PasswordRecoveryProviders:EmailProvider"],
            "Smtp",
            StringComparison.OrdinalIgnoreCase);

}

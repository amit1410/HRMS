using HRMS.API.Controllers;
using HRMS.API.Middleware;
using HRMS.Application.Common;
using HRMS.Application.DTOs.PlatformTenants;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Persistence;
using HRMS.Infrastructure.Persistence.Catalog;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace HRMS.Tests;

public sealed class PlatformTenantCreateFailureTests
{
    [Theory]
    [InlineData(nameof(Tenant.TenantCode))]
    [InlineData(nameof(Tenant.Host))]
    [InlineData(nameof(Tenant.ShardKey))]
    public async Task Identity_key_collision_at_save_returns_conflict(string column)
    {
        var (status, message) = await CreateWithSaveFailureAsync(column);

        Assert.Equal(StatusCodes.Status409Conflict, status);
        Assert.Equal("Tenant identity already exists.", message);
    }

    [Theory]
    [InlineData("ReadOnly")]
    [InlineData(nameof(Tenant.Id))]
    public async Task Catalog_write_denial_or_unrelated_key_failure_reports_provisioning_unavailable(string failure)
    {
        var (status, message) = await CreateWithSaveFailureAsync(failure);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status);
        Assert.Contains("Tenant registration did not complete.", message);
        Assert.DoesNotContain("SQLite", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tenant identity already exists", message);
    }

    private static async Task<(int Status, string Message)> CreateWithSaveFailureAsync(string failure)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<HrmsCatalogDbContext>().UseSqlite(connection).Options;
        await using var catalog = new CatalogWithSaveFailure(options, failure);
        await catalog.Database.EnsureCreatedAsync();

        var service = new PlatformTenantService(catalog, null!, null!, null!,
            new HostingEnvironment { EnvironmentName = Environments.Development },
            new ConfigurationManager(), null!, NullLogger<PlatformTenantService>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/api/platform/tenants";
        using var body = new MemoryStream();
        context.Response.Body = body;
        var controller = new PlatformTenantsController(service) { ControllerContext = { HttpContext = context } };
        string? message = null;
        var middleware = new ExceptionHandlingMiddleware(async http =>
        {
            var response = await controller.Create(new CreatePlatformTenantRequest
            {
                TenantCode = "web1", TenantName = "Test Workspace", Host = "web1.localhost", ShardKey = "web1",
                DatabaseProvider = DatabaseProviderType.MySql, InitialAdminEmail = "qa@example.invalid",
                FirstName = "Test", LastName = "Admin"
            }, http.RequestAborted);
            var result = Assert.IsAssignableFrom<ObjectResult>(response.Result);
            http.Response.StatusCode = result.StatusCode!.Value;
            message = Assert.IsType<ApiResponse<PlatformTenantDetailDto>>(result.Value).Message;
        }, NullLogger<ExceptionHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        return (context.Response.StatusCode, message ?? System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    private sealed class CatalogWithSaveFailure(DbContextOptions<HrmsCatalogDbContext> options, string failure)
        : HrmsCatalogDbContext(options)
    {
        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (failure == "ReadOnly")
            {
                await Database.ExecuteSqlRawAsync("PRAGMA query_only = ON", cancellationToken);
                return await base.SaveChangesAsync(cancellationToken);
            }

            // Introduce the competing row after the service's prechecks, then let SQLite enforce the key.
            var candidate = Tenants.Local.Single();
            await using (var competing = new HrmsCatalogDbContext(options))
            {
                competing.Tenants.Add(new Tenant
                {
                    Id = failure == nameof(Tenant.Id) ? candidate.Id : Guid.NewGuid(),
                    TenantCode = failure == nameof(Tenant.TenantCode) ? candidate.TenantCode : "OTHER",
                    TenantName = "Competing workspace",
                    Host = failure == nameof(Tenant.Host) ? candidate.Host : "other.localhost",
                    ShardKey = failure == nameof(Tenant.ShardKey) ? candidate.ShardKey : "other",
                    DatabaseProvider = candidate.DatabaseProvider, Status = TenantStatus.Inactive
                });
                await competing.SaveChangesAsync(cancellationToken);
            }

            return await base.SaveChangesAsync(cancellationToken);
        }
    }
}

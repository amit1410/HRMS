using HRMS.API;
using HRMS.API.Common;
using HRMS.API.Filters;
using HRMS.API.Middleware;
using HRMS.API.Security;
using HRMS.Application;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Infrastructure;
using HRMS.Infrastructure.Persistence;
using HRMS.Infrastructure.Persistence.Catalog;
using HRMS.Infrastructure.Security;
using HRMS.Infrastructure.Email;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;
using Serilog;
using System.Text.Json.Serialization;

var runLocalQaPreflight = args is ["--local-qa-connection-preflight", ..];

// Bootstrap logger: captures failures that occur before the host (and full Serilog config) is built.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(runLocalQaPreflight ? args[1..] : args);

    var employeeBulkUploadOptions = builder.Configuration.GetSection(EmployeeBulkUploadOptions.SectionName).Get<EmployeeBulkUploadOptions>() ?? new EmployeeBulkUploadOptions();
    if (employeeBulkUploadOptions.Validate() is { } employeeBulkUploadOptionsProblem)
        throw new InvalidOperationException(employeeBulkUploadOptionsProblem);
    builder.Services.AddSingleton(employeeBulkUploadOptions);

    // Optional deployment-mounted secret file (for example a Docker secret). It is loaded only when
    // explicitly configured; secret contents are never logged. Ordinary environment/config providers
    // remain suitable for managed secret stores and workload identity.
    var importStorageSecretFile = builder.Configuration["EmployeeImportStorage:ConfigurationFile"];
    if (!string.IsNullOrWhiteSpace(importStorageSecretFile))
    {
        if (!Path.IsPathFullyQualified(importStorageSecretFile))
            throw new InvalidOperationException("EmployeeImportStorage:ConfigurationFile must be an absolute mounted-secret path.");
        builder.Configuration.AddJsonFile(importStorageSecretFile, optional: false, reloadOnChange: false);
    }
    if (!builder.Environment.IsDevelopment() &&
        string.IsNullOrWhiteSpace(builder.Configuration["EmployeeImportStorage:Provider"]))
        throw new InvalidOperationException("EmployeeImportStorage:Provider must be explicitly configured outside Development.");

    // Structured logging via Serilog, configured from appsettings ("Serilog" section).
    builder.Host.UseSerilog((context, services, configuration) =>
    {
        if (!runLocalQaPreflight)
        {
            configuration.ReadFrom.Configuration(context.Configuration)
                .ReadFrom.Services(services)
                .Enrich.FromLogContext();
        }
    });

    // Application + Infrastructure services (DbContext with configurable provider, password hasher,
    // token service, auth service, validators).
builder.Services.AddApplication();
builder.Services.Configure<HRMS.Application.Services.LeaveWorkflowOptions>(
    builder.Configuration.GetSection("LeaveApprovalWorkflow"));
builder.Services.AddScoped<HRMS.API.Controllers.LeaveWorkflowTenantFilter>();
builder.Services.AddScoped<EmployeeScopeAuthorizationFilter>();
    builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
    if (builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("LocalQa:RestrictPasswordRecovery"))
    {
        var recoveryProvider = PasswordRecoveryProviderOptions.Load(builder.Configuration, isDevelopment: true);
        builder.Services.AddSingleton(new PasswordRecoveryQaScope(
            builder.Configuration.GetValue<Guid?>("LocalQa:PasswordRecoveryQaUserId"),
            builder.Configuration["LocalQa:PasswordRecoveryQaRegisteredEmail"],
            string.Equals(recoveryProvider.EffectiveTenantEmailProvider, "Smtp", StringComparison.OrdinalIgnoreCase)
                ? builder.Configuration["LocalQa:RealEmailRecoveryTenantCode"]
                : null));
    }
    builder.Services.AddSingleton<IPlatformTokenService, PlatformJwtTokenService>();
    builder.Services.AddScoped<IPlatformAuthService, PlatformAuthService>();

    // Tenant identity is resolved per-request from JWT claims (server-side, never from client input).
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<HttpTenantContext>();
    builder.Services.AddScoped<ICurrentAuthorizationContext, HttpCurrentAuthorizationContext>();
    builder.Services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<HttpTenantContext>());
    builder.Services.AddScoped<ITenantExecutionContext>(sp => sp.GetRequiredService<HttpTenantContext>());
    builder.Services.AddScoped<IPlatformContext, HttpPlatformContext>();

    // JWT bearer authentication plus one authorization policy per permission.
    builder.Services.AddJwtAuthentication(builder.Configuration);
    builder.Services.AddHrmsRateLimiting(builder.Configuration, builder.Environment);

    builder.Services.AddControllers(options =>
        {
            // Validates every action argument that has a FluentValidation validator.
            options.Filters.Add<ValidationFilter>();
        })
        .AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

    // Model-binding failures (malformed JSON, wrong types) use the same envelope as validation failures,
    // including the same camelCase field names — a client should not have to know which of the two layers
    // rejected its request in order to find the field that was wrong.
    builder.Services.Configure<ApiBehaviorOptions>(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
        {
            var errors = context.ModelState
                .Where(entry => entry.Value?.Errors.Count > 0)
                .SelectMany(entry => entry.Value!.Errors.Select(error =>
                    new ValidationError(
                        FieldNames.ToCamelCase(entry.Key),
                        "The value supplied for this field is not valid.")))
                .ToList();

            return new BadRequestObjectResult(
                ApiResponse.Fail("The request could not be read.", errors));
        };
    });

    // CORS for the client: configured exact origins plus every workspace address under a configured
    // whitelabel template, so onboarding an organization is not a CORS edit.
    builder.Services.AddHrmsCors(builder.Configuration);

    // Which proxy this API believes about the client address, the scheme and — now that the host chooses the
    // database — the host.
    builder.Services.AddHrmsForwardedHeaders(builder.Configuration);

    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(options =>
    {
        options.SwaggerDoc("v1", new()
        {
            Title = "HRMS API",
            Version = "v1",
            Description =
                "Multi-tenant HRMS API. JWT authentication with permission-based authorization, and the " +
                "employee, department and designation modules. Consumed by the React client in Frontend/HRMS.Web."
        });

        // "Authorize" button in Swagger UI: paste the accessToken returned by /api/auth/login.
        const string securitySchemeId = "Bearer";
        options.AddSecurityDefinition(securitySchemeId, new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "Enter the access token from /api/auth/login. Swagger adds the 'Bearer ' prefix."
        });

        // Swashbuckle 10 / Microsoft.OpenApi 2.x builds the requirement from the host document, which is
        // what resolves the reference back to the scheme defined above.
        options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference(securitySchemeId, document)] = []
        });
    });

    var app = builder.Build();

    if (runLocalQaPreflight)
    {
        await using (app)
        {
            return await LocalQaConnectionPreflight.RunAsync(app);
        }
    }

    // Log effective runtime configuration and the resolved DI implementation. This is startup-only and
    // intentionally excludes all SMTP settings and credentials.
    StartupEmailDiagnostics.LogEmailConfiguration(
        app.Environment,
        app.Configuration,
        app.Services.GetRequiredService<PasswordRecoveryProviderOptions>(),
        app.Services.GetRequiredService<IEmailSender>(),
        app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("StartupEmailDiagnostics"));

    // API startup never owns schema mutation. Catalog and tenant migrations are an explicitly approved
    // MigrationHost responsibility. Test hosts may still opt into the legacy disposable SQLite initializer
    // explicitly; ordinary Development/Production startup is validation-only or disabled.
    var startupMode = app.Configuration["Database:StartupMode"]
        ?? (app.Environment.IsProduction() ? "Validate" : "Disabled");
    if (string.Equals(startupMode, "Validate", StringComparison.OrdinalIgnoreCase))
    {
        await DatabaseInitializer.ValidateAsync(app.Services);
    }
    else if (string.Equals(startupMode, "Disabled", StringComparison.OrdinalIgnoreCase))
    {
        Log.Warning("Database startup work is disabled; no schema validation, migration, or seeding was performed.");
    }
    else if (string.Equals(startupMode, "Initialize", StringComparison.OrdinalIgnoreCase))
    {
        await DatabaseInitializer.InitializeIfEnabledAsync(
            app.Services,
            app.Environment.IsDevelopment() || app.Environment.EnvironmentName.Equals("Testing", StringComparison.OrdinalIgnoreCase),
            app.Configuration.GetValue<bool>("Database:SkipInitialization"),
            app.Configuration.GetValue<bool>("Database:SeedDemoTenants"),
            app.Configuration.GetValue<bool>("Database:AllowSqliteDestructiveRebuild"));
    }
    else
    {
        throw new InvalidOperationException("Database:StartupMode must be 'Disabled', 'Validate', or explicitly configured as 'Initialize'.");
    }

    // Centralized exception handling must sit at the top of the pipeline.
    app.UseMiddleware<ExceptionHandlingMiddleware>();

    if (app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("LocalQa:ReadOnly"))
    {
        var healthChecksOnly = app.Configuration.GetValue<bool>("LocalQa:HealthChecksOnly");
        app.Use(async (context, next) =>
        {
            var method = context.Request.Method;
            if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method))
            {
                await FailureResponse.WriteAsync(context, StatusCodes.Status405MethodNotAllowed, "Local QA permits read-only requests.");
                return;
            }

            if (healthChecksOnly && context.Request.Path != "/health" && context.Request.Path != "/ready")
            {
                await FailureResponse.WriteAsync(context, StatusCodes.Status404NotFound, "Local QA exposes only health checks.");
                return;
            }

            await next();
        });
    }

    // The temporary catalog diagnostic is never cacheable, including authorization failures.
    app.Use(async (context, next) =>
    {
        var isCatalogDiagnostic = string.Equals(
            context.Request.Path.Value,
            PlatformRequestRoutingMiddleware.CatalogDiagnosticPath,
            StringComparison.OrdinalIgnoreCase);
        if (isCatalogDiagnostic)
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.Pragma = "no-cache";
                return Task.CompletedTask;
            });
        }

        await next();
    });

    // Forwarded headers before anything that reads the scheme, the host or the client address — which now
    // means before request logging, before HTTPS redirection, and above all before host resolution picks a
    // database. Only the exception handler sits above it, because that has to wrap everything.
    app.UseForwardedHeaders();

    app.UseSerilogRequestLogging();

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }

    app.UseCors(CorsPolicies.Client);

    if (!app.Environment.IsDevelopment())
    {
        // HSTS tells the browser to only use HTTPS for this host for a year, preventing
        // network-level downgrade attacks. UseHsts must come before UseHttpsRedirection.
        app.UseHsts();

        // Enforce HTTPS outside development (dev may run plain HTTP for tooling/tests).
        //
        // After UseCors, not before: a cross-origin request that arrives over http gets redirected, and a 307
        // carrying no Access-Control-Allow-Origin header is a CORS failure in the browser rather than a
        // redirect it will follow. The client sees "blocked by CORS policy" and the real cause — a scheme the
        // proxy did not forward — never appears anywhere.
        app.UseHttpsRedirection();
    }

    // Resolves the host to an organization before the rate limiter partitions, before authentication reads
    // claims, and before any controller can open a tenant database.
    app.UsePlatformRequestRouting();
    app.UseTenantShardResolution();

    app.UseRateLimiter();

    // Authentication must run before authorization so the tenant context has verified claims to read.
    app.UseAuthentication();
    app.UseAuthorization();

    // Standard security response headers — applied to every response that reaches this point.
    // X-Content-Type-Options blocks MIME-type sniffing; X-Frame-Options prevents clickjacking;
    // Referrer-Policy limits how much of the URL is sent downstream.
    // X-Powered-By is removed to avoid advertising the stack.
    app.Use(async (context, next) =>
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.XFrameOptions = "DENY";
            context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            context.Response.Headers.Remove("X-Powered-By");
            return Task.CompletedTask;
        });
        await next();
    });

    app.MapControllers();

    // Liveness probe: deliberately anonymous, and explicitly so because the fallback authorization
    // policy would otherwise close it along with every other endpoint that declares nothing.
    app.MapGet("/health", () => Results.Ok(new { status = "Healthy", utc = DateTime.UtcNow }))
        .AllowAnonymous();

    // Readiness probe: unlike liveness, this verifies that the catalog dependency is reachable. It stays
    // anonymous and returns only a safe status so load balancers can distinguish a started process from one
    // that cannot route tenant traffic. Tenant databases are intentionally not scanned here.
    app.MapGet("/ready", async (
        HrmsCatalogDbContext catalog,
        ILogger<Program> logger,
        CancellationToken cancellationToken) =>
    {
        try
        {
            if (await catalog.Database.CanConnectAsync(cancellationToken))
                return Results.Ok(new { status = "Ready" });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Readiness check could not connect to the catalog database.");
        }

        return Results.Json(new { status = "NotReady" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    })
        .AllowAnonymous();

    Log.Information("HRMS API starting up.");
    app.Run();
    return 0;
}
// A deliberate host abort is not a crash: tooling that only wants the built host (EF Core design-time
// commands, WebApplicationFactory in tests) stops the app this way, so it must not be logged as fatal
// or swallowed — rethrowing lets the caller capture the host it asked for.
catch (Exception ex) when (ex is not HostAbortedException)
{
    if (runLocalQaPreflight)
    {
        Console.Error.WriteLine("LOCAL_QA_PREFLIGHT_FAILED STARTUP");
        return 1;
    }

    Log.Fatal(ex, "HRMS API terminated unexpectedly during startup.");
    return 1; // non-zero so supervisors/CI see the failed start rather than a clean exit
}
finally
{
    Log.CloseAndFlush();
}

// Exposed for WebApplicationFactory-based integration tests.
public partial class Program { }

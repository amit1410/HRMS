using System.Net;
using System.Net.Http.Json;
using HRMS.API.Middleware;
using HRMS.Application.Abstractions;
using HRMS.Application.Common;
using HRMS.Application.DTOs.Auth;
using HRMS.Domain.Entities;
using HRMS.Domain.Enums;
using HRMS.Infrastructure.Email;
using HRMS.Infrastructure.Persistence.Seed;
using HRMS.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HRMS.Tests;

public sealed class PasswordRecoveryEndpointTests
{
    [Fact]
    public async Task Local_recovery_with_fake_delivery_resets_only_the_selected_disposable_account()
    {
        await using var factory = new RecoveryApiFactory();
        using var client = factory.CreateClientFor(HrmsApiFactory.Demo01Host);
        const string qaEmail = "recovery-qa@example.invalid";
        var newPassword = "Test-Aa1!" + Guid.NewGuid().ToString("N");

        await factory.ExecuteInTenantScopeAsync(HrmsApiFactory.Demo01Host, async services =>
        {
            var db = services.GetRequiredService<IHrmsDbContext>();
            var hasher = services.GetRequiredService<IPasswordHasher>();
            db.Users.Add(new User
            {
                Id = factory.QaUserId,
                TenantId = SeedData.TenantIds.Demo01,
                Email = qaEmail,
                FirstName = "Recovery",
                LastName = "QA",
                PasswordHash = hasher.Hash("Test-Aa1!" + Guid.NewGuid().ToString("N"))
            });
            await db.SaveChangesAsync();
        });

        await PostAsync<RecoveryChallengeDto>(client, "", new ForgotPasswordRequest("admin@demo01.com"));
        var challenge = await PostAsync<RecoveryChallengeDto>(client, "", new ForgotPasswordRequest(qaEmail));
        await factory.ExecuteInTenantScopeAsync(HrmsApiFactory.Demo01Host, async services =>
        {
            var db = services.GetRequiredService<IHrmsDbContext>();
            Assert.True(await db.PasswordResetOtps.AllAsync(otp => otp.UserId == factory.QaUserId));
            Assert.True(await db.PasswordResetOtps.AnyAsync(otp => otp.Channel == PasswordRecoveryChannel.Email));
        });

        var sent = await PostAsync<RecoverySendOtpDto>(client, "/send-otp", new { challenge.ChallengeId, Channel = "Email" });
        Assert.False(string.IsNullOrEmpty(sent.DevelopmentOtp));
        var verified = await PostAsync<RecoveryVerificationDto>(client, "/verify-otp",
            new VerifyRecoveryOtpRequest(challenge.ChallengeId, sent.DevelopmentOtp!));
        Assert.True(await PostAsync<bool>(client, "/reset",
            new ResetPasswordRequest(verified.ResetToken, newPassword, newPassword)));

        using var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest { Email = qaEmail, Password = newPassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var existingLogin = await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest { Email = "admin@demo01.com", Password = SeedData.DefaultUserPassword });
        Assert.Equal(HttpStatusCode.OK, existingLogin.StatusCode);
    }

    [Fact]
    public async Task Real_email_scope_admits_active_registered_users_for_email_in_the_selected_tenant_only()
    {
        await using var factory = new RecoveryApiFactory("DEMO01");
        using var target = factory.CreateClientFor(HrmsApiFactory.Demo01Host);
        using var other = factory.CreateClientFor(HrmsApiFactory.Demo02Host);
        const string registeredEmail = "recovery-registered@example.test";
        const string inactiveEmail = "recovery-inactive@example.test";
        var targetUserId = Guid.NewGuid();
        var inactiveId = Guid.NewGuid();
        await factory.ExecuteInTenantScopeAsync(HrmsApiFactory.Demo01Host, async services =>
        {
            var db = services.GetRequiredService<IHrmsDbContext>();
            var hasher = services.GetRequiredService<IPasswordHasher>();
            db.Users.AddRange(new User
            {
                Id = targetUserId,
                TenantId = SeedData.TenantIds.Demo01,
                Email = registeredEmail,
                FirstName = "Registered",
                LastName = "Recovery",
                PasswordHash = hasher.Hash(Guid.NewGuid().ToString())
            }, new User
            {
                Id = inactiveId,
                TenantId = SeedData.TenantIds.Demo01,
                Email = inactiveEmail,
                FirstName = "Inactive",
                LastName = "Recovery",
                PasswordHash = hasher.Hash(Guid.NewGuid().ToString()),
                IsActive = false
            });
            await db.SaveChangesAsync();
        });
        await factory.ExecuteInTenantScopeAsync(HrmsApiFactory.Demo02Host, async services =>
        {
            var db = services.GetRequiredService<IHrmsDbContext>();
            var hasher = services.GetRequiredService<IPasswordHasher>();
            db.Users.Add(new User
            {
                TenantId = SeedData.TenantIds.Demo02,
                Email = registeredEmail,
                FirstName = "Other",
                LastName = "Tenant",
                PasswordHash = hasher.Hash(Guid.NewGuid().ToString())
            });
            await db.SaveChangesAsync();
        });

        var active = await PostAsync<RecoveryChallengeDto>(target, "", new ForgotPasswordRequest(registeredEmail));
        var inactive = await PostAsync<RecoveryChallengeDto>(target, "", new ForgotPasswordRequest(inactiveEmail));
        var otherTenant = await PostAsync<RecoveryChallengeDto>(other, "", new ForgotPasswordRequest(registeredEmail));
        var suppressed = await PostAsync<RecoverySendOtpDto>(target, "/send-otp", new { inactive.ChallengeId, Channel = "Email" });
        var scopedOut = await PostAsync<RecoverySendOtpDto>(other, "/send-otp", new { otherTenant.ChallengeId, Channel = "Email" });
        var sms = await PostAsync<RecoverySendOtpDto>(target, "/send-otp", new { active.ChallengeId, Channel = "Sms" });
        var sent = await PostAsync<RecoverySendOtpDto>(target, "/send-otp", new { active.ChallengeId, Channel = "Email" });
        Assert.Equal(active.Message, inactive.Message);
        Assert.Equal(sent.Message, suppressed.Message);
        Assert.Null(suppressed.DevelopmentOtp);
        Assert.Null(scopedOut.DevelopmentOtp);
        Assert.Null(sms.DevelopmentOtp);
        Assert.NotNull(sent.DevelopmentOtp);
        var verified = await PostAsync<RecoveryVerificationDto>(target, "/verify-otp",
            new VerifyRecoveryOtpRequest(active.ChallengeId, sent.DevelopmentOtp!));
        Assert.NotEmpty(verified.ResetToken);
        await factory.ExecuteInTenantScopeAsync(HrmsApiFactory.Demo01Host, async services =>
        {
            var db = services.GetRequiredService<IHrmsDbContext>();
            var row = Assert.Single(await db.PasswordResetOtps.ToListAsync());
            Assert.Equal(targetUserId, row.UserId);
            Assert.Equal(PasswordRecoveryChannel.Email, row.Channel);
        });
    }

    [Fact]
    public async Task Unexpected_recovery_errors_return_a_generic_response()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/auth/forgot-password";
        using var responseBody = new MemoryStream();
        context.Response.Body = responseBody;
        var handler = new ExceptionHandlingMiddleware(
            _ => throw new InvalidOperationException("Internal database diagnostic"),
            NullLogger<ExceptionHandlingMiddleware>.Instance);

        await handler.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        var response = System.Text.Encoding.UTF8.GetString(responseBody.ToArray());
        Assert.Contains("An unexpected error occurred. Please try again later.", response);
        Assert.DoesNotContain("Internal database diagnostic", response);
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string route, object request)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/forgot-password" + route, request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<T>>(
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            });
        Assert.True(body?.Success);
        return body!.Data!;
    }

    private sealed class RecoveryApiFactory(string? realEmailTenantCode = null) : HrmsApiFactory
    {
        public Guid QaUserId { get; } = Guid.NewGuid();

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.AddSingleton(new PasswordRecoveryQaScope(QaUserId, RealEmailTenantCode: realEmailTenantCode));
            services.AddSingleton<IEmailSender>(new DevelopmentEmailSender(NullLogger<DevelopmentEmailSender>.Instance));
            services.AddSingleton<ISmsOtpSender>(new DevelopmentSmsOtpSender());
        }
    }
}

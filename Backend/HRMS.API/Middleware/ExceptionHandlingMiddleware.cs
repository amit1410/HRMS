using HRMS.API.Common;
using HRMS.Application.Common;

namespace HRMS.API.Middleware;

/// <summary>
/// Centralized exception handling. Any unhandled exception is logged with full technical detail and
/// translated into the standard <see cref="ApiResponse"/> envelope with a safe, generic message.
/// </summary>
public class ExceptionHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;

    public ExceptionHandlingMiddleware(
        RequestDelegate next,
        ILogger<ExceptionHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception processing {Method} {Path}",
                context.Request.Method, context.Request.Path);

            if (context.Response.HasStarted)
            {
                // Response already partly written; nothing safe we can do but re-throw.
                throw;
            }

            context.Response.Clear();

            await FailureResponse.WriteAsync(context, StatusCodes.Status500InternalServerError,
                "An unexpected error occurred. Please try again later.");
        }
    }
}

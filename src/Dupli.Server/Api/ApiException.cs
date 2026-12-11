namespace Dupli.Server.Api;

/// <summary>Expected failure mapped to a ProblemDetails response with <see cref="StatusCode"/>.</summary>
public sealed class ApiException(int statusCode, string message, string? code = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    /// <summary>Stable snake_case identifier emitted as the ProblemDetails <c>code</c> extension (translated by the web UI).</summary>
    public string? Code { get; } = code;

    public static ApiException NotFound(string what) => new(StatusCodes.Status404NotFound, $"{what} not found");
    public static ApiException BadRequest(string message, string? code = null) => new(StatusCodes.Status400BadRequest, message, code);
    public static ApiException Conflict(string message, string? code = null) => new(StatusCodes.Status409Conflict, message, code);
    public static ApiException Unauthorized(string message, string? code = null) => new(StatusCodes.Status401Unauthorized, message, code);
    public static ApiException Forbidden(string message) => new(StatusCodes.Status403Forbidden, message);
    public static ApiException Unavailable(string message) => new(StatusCodes.Status503ServiceUnavailable, message);
    public static ApiException BadGateway(string message) => new(StatusCodes.Status502BadGateway, message);
    public static ApiException UnprocessableEntity(string message) => new(StatusCodes.Status422UnprocessableEntity, message);
}

public static class ApiExceptionMiddleware
{
    public static IApplicationBuilder UseApiExceptions(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (ApiException ex) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = ex.StatusCode;
                await Results.Problem(statusCode: ex.StatusCode, detail: ex.Message,
                    extensions: ex.Code is null ? null : new Dictionary<string, object?> { ["code"] = ex.Code }).ExecuteAsync(context);
            }
        });
}

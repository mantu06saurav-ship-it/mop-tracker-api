using System.Text.Json;

namespace MopTracker.Api.Infrastructure;

/// <summary>An error returned to the client as <c>{"detail": "..."}</c> with the given status —
/// the same shape FastAPI's HTTPException produced, which the frontend reads.</summary>
public sealed class ApiException(int statusCode, string detail) : Exception(detail)
{
    public int StatusCode { get; } = statusCode;
    public string Detail { get; } = detail;
}

/// <summary>A request validation error: 422 with <c>{"detail": [{"loc": [...], "msg": "..."}]}</c>,
/// matching FastAPI's validation responses (the frontend joins the msg values).</summary>
public sealed class ValidationException(IReadOnlyList<(string Field, string Message)> errors) : Exception("Validation failed")
{
    public IReadOnlyList<(string Field, string Message)> Errors { get; } = errors;
}

public sealed class ApiErrorMiddleware(RequestDelegate next, ILogger<ApiErrorMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (ApiException ex) when (!context.Response.HasStarted)
        {
            await Write(context, ex.StatusCode, new { detail = ex.Detail });
        }
        catch (ValidationException ex) when (!context.Response.HasStarted)
        {
            var detail = ex.Errors.Select(e => new { loc = new[] { "body", e.Field }, msg = e.Message, type = "value_error" });
            await Write(context, 422, new { detail });
        }
        catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
        {
            // Malformed JSON / form bodies.
            await Write(context, 422, new { detail = new[] { new { loc = new[] { "body" }, msg = ex.Message, type = "value_error" } } });
        }
        catch (JsonException ex) when (!context.Response.HasStarted)
        {
            await Write(context, 422, new { detail = new[] { new { loc = new[] { "body" }, msg = ex.Message, type = "value_error" } } });
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            // Written inside the CORS middleware, so even a crash reaches the browser as a real
            // 500 with a message instead of an opaque "Network Error".
            logger.LogError(ex, "Unhandled error on {Method} {Path}", context.Request.Method, context.Request.Path);
            await Write(context, 500, new { detail = "Internal Server Error" });
        }
    }

    private static Task Write(HttpContext context, int status, object body)
    {
        context.Response.Clear();
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(body, Json.Options);
    }
}

/// <summary>Small helpers for checking request bodies the way the FastAPI/pydantic models did.</summary>
public sealed class Validator
{
    private readonly List<(string, string)> _errors = [];

    public Validator Required(string field, string? value)
    {
        if (value is null) _errors.Add((field, "Field required"));
        return this;
    }

    public Validator MinLength(string field, string? value, int min)
    {
        if (value is null) _errors.Add((field, "Field required"));
        else if (value.Length < min) _errors.Add((field, $"String should have at least {min} characters"));
        return this;
    }

    public Validator Email(string field, string? value)
    {
        if (value is null) _errors.Add((field, "Field required"));
        else if (!EmailAddress.IsValid(value)) _errors.Add((field, "value is not a valid email address"));
        return this;
    }

    public Validator Check(bool ok, string field, string message)
    {
        if (!ok) _errors.Add((field, message));
        return this;
    }

    public void ThrowIfInvalid()
    {
        if (_errors.Count > 0) throw new ValidationException(_errors);
    }
}

public static class EmailAddress
{
    private static readonly System.Text.RegularExpressions.Regex Pattern = new(
        @"^[^@\s]+@[^@\s]+\.[^@\s]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static bool IsValid(string value) => Pattern.IsMatch(value.Trim());

    /// <summary>Lower-cases the domain part, as pydantic's EmailStr did, so stored emails match.</summary>
    public static string Normalize(string value)
    {
        var v = value.Trim();
        var at = v.LastIndexOf('@');
        return at < 0 ? v : v[..at] + "@" + v[(at + 1)..].ToLowerInvariant();
    }
}

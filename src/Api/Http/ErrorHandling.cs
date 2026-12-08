using System.Text.RegularExpressions;
using InvoiceOS.Application.Common;
using InvoiceOS.Domain.Common;
using InvoiceOS.Infrastructure.Gateways;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace InvoiceOS.Api.Http;

/// <summary>
/// Maps exceptions to RFC 9457 problem details with a stable machine code. Never echoes exception messages from the database or
/// external systems (they can contain values); logs only type, code and trace id.
/// </summary>
public sealed partial class ErrorHandler(ILogger<ErrorHandler> log, IProblemDetailsService problems, IHostEnvironment env) : IExceptionHandler
{
    [GeneratedRegex("^[A-Z][A-Z0-9_]{2,60}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var ctx = httpContext;
        var ex = exception;
        var (status, code, title, issues) = Map(ex);
        // Full exception details only outside production (synthetic data); production logs carry type/code/trace only.
        if (status >= 500 && (env.IsDevelopment() || env.IsEnvironment("Testing"))) log.LogError(ex, "Unhandled {Type} code={Code} trace={Trace}", ex.GetType().Name, code, ctx.TraceIdentifier);
        else if (status >= 500) log.LogError("Unhandled {Type} code={Code} trace={Trace}", ex.GetType().Name, code, ctx.TraceIdentifier);
        else log.LogInformation("Request failed {Status} code={Code} trace={Trace}", status, code, ctx.TraceIdentifier);
        ctx.Response.StatusCode = status;
        var pd = new ProblemDetails { Status = status, Title = title, Type = "https://invoiceos.example/errors/" + code.ToLowerInvariant() };
        pd.Extensions["code"] = code;
        pd.Extensions["traceId"] = ctx.TraceIdentifier;
        if (issues.Count > 0) pd.Extensions["issues"] = issues;
        return await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = ctx, ProblemDetails = pd, Exception = ex });
    }

    internal static (int Status, string Code, string Title, IReadOnlyList<ValidationIssue> Issues) Map(Exception ex) => ex switch
    {
        AppException a => (a.Kind switch
        {
            AppErrorKind.Validation => 400,
            AppErrorKind.NotFoundOrForbidden => 404,
            AppErrorKind.Forbidden => 403,
            AppErrorKind.Conflict => 409,
            AppErrorKind.Unavailable => 503,
            AppErrorKind.PreconditionFailed => 412,
            AppErrorKind.PaymentRequired => 402,
            AppErrorKind.Unauthenticated => 401,
            _ => 400,
        }, a.Code, a.Message, a.Issues),
        DomainException d => (400, d.Code, d.Message, []),
        GatewayException g => (g.Code == "GATEWAY_NOT_CONFIGURED" ? 503 : 502, g.Code, "Bramka KSeF zwróciła błąd lub jest niedostępna.", []),
        AntiforgeryValidationException => (400, "CSRF_INVALID", "Nieprawidłowy token CSRF — odśwież stronę.", []),
        BadHttpRequestException b => (b.StatusCode, b.StatusCode == 413 ? "PAYLOAD_TOO_LARGE" : "BAD_REQUEST", "Nieprawidłowe żądanie.", []),
        System.Text.Json.JsonException => (400, "JSON_INVALID", "Nieprawidłowy format danych.", []),
        PostgresException p => p.SqlState switch
        {
            "P0001" => (409, CodePattern().IsMatch(p.MessageText) ? p.MessageText : "BUSINESS_RULE_VIOLATION", "Operacja niedozwolona w bieżącym stanie.", []),
            "42501" => (404, "NOT_FOUND", "Obiekt nie istnieje lub brak dostępu.", []),
            "23505" => (409, "DUPLICATE", "Taki obiekt już istnieje.", []),
            "23503" => (404, "REFERENCE_NOT_FOUND", "Powiązany obiekt nie istnieje lub brak dostępu.", []),
            "23514" or "22P02" or "22001" or "22003" => (400, "VALUE_INVALID", "Nieprawidłowa wartość.", []),
            "40001" or "40P01" or "55P03" => (409, "RETRY", "Konflikt równoczesnych zmian — spróbuj ponownie.", []),
            _ => (500, "INTERNAL", "Błąd wewnętrzny.", []),
        },
        OperationCanceledException => (499, "CANCELLED", "Żądanie przerwane.", []),
        _ => (500, "INTERNAL", "Błąd wewnętrzny.", []),
    };
}

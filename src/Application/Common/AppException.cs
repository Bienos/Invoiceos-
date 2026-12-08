namespace InvoiceOS.Application.Common;

public enum AppErrorKind
{
    Validation = 1,
    NotFoundOrForbidden = 2,
    Forbidden = 3,
    Conflict = 4,
    Unavailable = 5,
    PreconditionFailed = 6,
    PaymentRequired = 7,
    Unauthenticated = 8,
}

/// <summary>Application error with a stable machine code and a Polish user-facing message. Never carries payload data.</summary>
public sealed class AppException : Exception
{
    public AppErrorKind Kind { get; }
    public string Code { get; }
    public IReadOnlyList<Domain.Common.ValidationIssue> Issues { get; }

    public AppException(AppErrorKind kind, string code, string message, IReadOnlyList<Domain.Common.ValidationIssue>? issues = null) : base(message)
    {
        Kind = kind;
        Code = code;
        Issues = issues ?? [];
    }

    public AppException() : this(AppErrorKind.Validation, "ERROR", "Błąd.") { }
    public AppException(string message) : this(AppErrorKind.Validation, "ERROR", message) { }
    public AppException(string message, Exception inner) : base(message, inner) { Kind = AppErrorKind.Validation; Code = "ERROR"; Issues = []; }

    public static AppException NotFound(string what = "Obiekt") => new(AppErrorKind.NotFoundOrForbidden, "NOT_FOUND", $"{what} nie istnieje lub brak dostępu.");
    public static AppException Conflict(string code, string message) => new(AppErrorKind.Conflict, code, message);
    public static AppException Invalid(string code, string message) => new(AppErrorKind.Validation, code, message);
}

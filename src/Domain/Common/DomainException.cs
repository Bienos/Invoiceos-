namespace InvoiceOS.Domain.Common;

/// <summary>Business rule violation with a stable, non-sensitive code. Messages must never contain document payloads,
/// tax identifiers or bank data.</summary>
public class DomainException : Exception
{
    public string Code { get; }

    public DomainException(string code, string message) : base(message) => Code = code;

    public DomainException() : this("DOMAIN_ERROR", "Domain error") { }

    public DomainException(string message) : this("DOMAIN_ERROR", message) { }

    public DomainException(string message, Exception innerException) : base(message, innerException) => Code = "DOMAIN_ERROR";
}

/// <summary>Validation issue with a machine code and an optional field path (never a value).</summary>
public sealed record ValidationIssue(string Code, string? Path, string Message);

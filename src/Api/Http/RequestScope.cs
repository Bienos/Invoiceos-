using System.Security.Claims;
using InvoiceOS.Application.Common;
using InvoiceOS.Infrastructure.Database;
using InvoiceOS.Infrastructure.Features.Organization;
using InvoiceOS.Infrastructure.Storage;

namespace InvoiceOS.Api.Http;

public sealed record IdResponse(Guid Id);
public sealed record Ack(bool Ok = true);

public static class ClaimNames
{
    public const string UserId = "ios:uid";
    public const string Issuer = "ios:iss";
    public const string Subject = "ios:sub";
    public const string Mfa = "ios:mfa";
    public const string SessionId = "ios:sid";
}

/// <summary>
/// Per-request unit of work. The office context (role, company grants, kill switches) is rebuilt from the database for every
/// request, so membership/grant revocation takes effect on the next request. Never derived from client input.
/// </summary>
public sealed class RequestScope(Db db, IdentityService identity, IHttpContextAccessor http)
{
    private readonly Dictionary<Guid, AccessContext> _contexts = [];

    public Db Db => db;

    public Guid UserId
    {
        get
        {
            var v = http.HttpContext?.User.FindFirstValue(ClaimNames.UserId);
            return Guid.TryParse(v, out var id) ? id : throw new AppException(AppErrorKind.Unauthenticated, "UNAUTHENTICATED", "Zaloguj się ponownie.");
        }
    }

    public async Task<AccessContext> ContextAsync(Guid officeId, CancellationToken ct)
    {
        if (_contexts.TryGetValue(officeId, out var c)) return c;
        c = await identity.ContextAsync(UserId, officeId, ct) ?? throw AppException.NotFound("Biuro");
        _contexts[officeId] = c;
        return c;
    }

    public async Task<T> Run<T>(Guid officeId, Func<DbSession, Task<T>> work, CancellationToken ct)
    {
        var ctx = await ContextAsync(officeId, ct);
        return await db.RunAsync(ctx, work, ct);
    }

    public async Task<Ack> Do(Guid officeId, Func<DbSession, Task> work, CancellationToken ct)
    {
        var ctx = await ContextAsync(officeId, ct);
        await db.RunAsync(ctx, work, ct);
        return new Ack();
    }

    public async Task<IdResponse> Create(Guid officeId, Func<DbSession, Task<Guid>> work, CancellationToken ct) =>
        new(await Run(officeId, work, ct));

    /// <summary>Decrypts an object into a temporary file inside the authorized transaction, then streams it to the client.
    /// The temporary file is deleted on close; nothing is cached.</summary>
    public async Task<IResult> Download(Guid officeId, Func<DbSession, Stream, Task<(string ContentType, string FileName)>> work, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), "ios-dl-" + Guid.NewGuid().ToString("N"));
        var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try
        {
            var (contentType, fileName) = await Run(officeId, s => work(s, fs), ct);
            fs.Position = 0;
            return Results.File(fs, contentType, fileName);
        }
        catch
        {
            await fs.DisposeAsync();
            throw;
        }
    }

    public static string SafeContentType(StoredObject o) => o.ContentType is "application/xml" or "text/xml" or "text/csv" or "application/zip" or "application/json" or "application/pdf"
        ? o.ContentType : "application/octet-stream";
}

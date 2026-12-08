using System.Text.Json;
using InvoiceOS.IntegrationTests.Support;
using Xunit;

namespace InvoiceOS.IntegrationTests.Api;

/// <summary>The committed OpenAPI contract (contracts/openapi.v1.json, source for the generated frontend types) must match the running API.
/// Regenerate with INVOICEOS_UPDATE_CONTRACT=1.</summary>
public sealed class OpenApiContractTests(PostgresFixture pg)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static string ContractPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "InvoiceOS.slnx")) && !File.Exists(Path.Combine(dir.FullName, "InvoiceOS.sln"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Repository root not found."), "contracts", "openapi.v1.json");
    }

    [Fact]
    public async Task Committed_contract_matches_the_api()
    {
        using var host = new ApiHost(pg);
        using var c = host.NewClient();
        var json = await c.Http.GetStringAsync("/api/openapi/v1.json");
        using var doc = JsonDocument.Parse(json);
        var pretty = JsonSerializer.Serialize(doc.RootElement, Indented) + "\n";
        Assert.True(doc.RootElement.GetProperty("paths").EnumerateObject().Count() > 100);
        var path = ContractPath();
        if (Environment.GetEnvironmentVariable("INVOICEOS_UPDATE_CONTRACT") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, pretty);
        }
        Assert.True(File.Exists(path), "Contract missing: run with INVOICEOS_UPDATE_CONTRACT=1");
        var committed = await File.ReadAllTextAsync(path);
        Assert.True(committed == pretty, "OpenAPI contract drift: regenerate with INVOICEOS_UPDATE_CONTRACT=1 and regenerate frontend types.");
    }
}

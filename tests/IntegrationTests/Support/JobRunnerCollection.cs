using Xunit;

namespace InvoiceOS.IntegrationTests.Support;

/// <summary>
/// Test classes that drain the job queue. All hosts in a test run share one database, and a job runner claims any tenant's due jobs
/// (as production workers do, where every worker shares storage and keys). Test hosts have their own storage roots, master keys and
/// gateway routing, so a host must never execute another host's jobs: these classes run one at a time, after the parallel tests.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class JobRunnerCollection
{
    public const string Name = "Job runner (shared queue)";
}

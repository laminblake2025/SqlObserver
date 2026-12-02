using SqlObserver.Application.Ports;
using SqlObserver.Domain.Repository;
using SqlObserver.Infrastructure.PostgreSql;

namespace SqlObserver.Cli;

internal static class ContainerMigrationHost
{
    internal static async Task<int> RunAsync()
    {
        try
        {
            string source = Environment.GetEnvironmentVariable("SQLOBSERVER_MIGRATION_SECRET_FILE")
                ?? "/run/secrets/migrator_connection";
            using var timeout = new CancellationTokenSource(RepositoryCallTimeout.Maximum);
            string configuration = (await File.ReadAllTextAsync(source, timeout.Token).ConfigureAwait(false)).TrimEnd('\r', '\n');
            PostgreSqlStartupSchema.RequireVerifiedTransport(configuration);
            var request = new MigrationApplyRequest(MigrationBatchResult.MaximumResults,
                new RepositoryCallTimeout(RepositoryCallTimeout.Maximum));
            PostgreSqlMigrationExecution execution = await PostgreSqlMigrationExecutor.ApplyPendingAsync(
                configuration, request, timeout.Token).ConfigureAwait(false);
            if (execution.Batch is not { } batch || batch.HasFailures)
            {
                Console.Error.WriteLine("Repository migration failed at migration " +
                    (execution.Batch is { Results.Count: > 0 } failed ? failed.Results[^1].Migration.Number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown"));
                return CliHostScaffold.MigrationFailureExitCode;
            }
            Console.WriteLine(FormattableString.Invariant($"Verified repository migration history. Applied {batch.Results.Count} migrations."));
            return CliHostScaffold.SuccessExitCode;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            Console.Error.WriteLine("Repository migration failed. Verify the mounted secret, TLS, database availability and ledger.");
            return CliHostScaffold.RuntimeFailureExitCode;
        }
    }
}

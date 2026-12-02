using Npgsql;
using SqlObserver.Application.Ports;

namespace SqlObserver.Infrastructure.PostgreSql;

public static class PostgreSqlStartupSchema
{
    public static void RequireVerifiedTransport(string configuration)
    {
        var settings = new NpgsqlConnectionStringBuilder(configuration);
        if (settings.SslMode != SslMode.VerifyFull)
            throw new InvalidOperationException("The container repository connection requires SSL Mode=VerifyFull.");
    }

    public static async Task RequireCurrentAsync(string? configuration, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        RequireVerifiedTransport(configuration);
        await using var dataSource = PostgreSqlDataSourceFactory.Create(configuration, "SqlObserver.Startup");
        var assessment = new PostgreSqlMigrationAssessmentPort(dataSource);
        var request = new MigrationAssessmentRequest(MigrationAssessmentRequest.MaximumHistory,
            new RepositoryCallTimeout(TimeSpan.FromSeconds(15)));
        // A second replica can be performing the same read-only assessment.
        for (int attempt = 0; ; attempt++)
        {
            MigrationAssessmentResult result = await assessment.AssessAsync(request, cancellationToken).ConfigureAwait(false);
            if (result.IsCurrent) return;
            if (result.Status != MigrationAssessmentStatus.LockUnavailable || attempt >= 4)
                throw new InvalidOperationException("Repository schema readiness failed: " + result.Code);
            await Task.Delay(TimeSpan.FromMilliseconds(100 << attempt), cancellationToken).ConfigureAwait(false);
        }
    }
}

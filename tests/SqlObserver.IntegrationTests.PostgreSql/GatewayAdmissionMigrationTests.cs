using Npgsql;
using SqlObserver.Application.Ports;
using SqlObserver.Domain.Auditing;
using SqlObserver.Infrastructure.PostgreSql;

namespace SqlObserver.IntegrationTests.PostgreSql;

[Collection(PostgreSql18CollectionDefinition.Name)]
[Trait("Category", "RequiresPostgreSql")]
public sealed class GatewayAdmissionMigrationTests(PostgreSql18Fixture fixture)
{
    [Fact]
    public async Task DecisionsPersistAcrossConnectionsWithAtomicAuditAndRestrictedPrivileges()
    {
        await using RepositoryTestDatabase database = await fixture.CreateDatabaseAsync();
        var migrations = new PostgreSqlMigrationPort(database.DataSource);
        var migrated = await migrations.ApplyPendingAsync(new(383, new RepositoryCallTimeout(TimeSpan.FromMinutes(2))), default);
        Assert.False(migrated.HasFailures);
        Assert.Equal(383, migrated.Results[^1].Migration.Number.Value);
        var sid = new ActorSecurityIdentifier("S-1-5-21-5980");
        var correlation = new AuditCorrelationId(Guid.NewGuid());
        await using (var server = database.CreateServerDataSource())
        {
            var port = new PostgreSqlGatewayAdmissionPort(server);
            Assert.Equal(new GatewayAdmission(false, 0), await port.ReadAsync(default));
            Assert.Equal(GatewayAdmissionResult.Denied, await port.SetAsync(true, 0, false, sid, correlation, default));
            Assert.Equal(GatewayAdmissionResult.Applied, await port.SetAsync(true, 0, true, sid, correlation, default));
            Assert.Equal(GatewayAdmissionResult.Unchanged, await port.SetAsync(true, 0, true, sid, correlation, default));
            Assert.Equal(GatewayAdmissionResult.Conflict, await port.SetAsync(false, 0, true, sid, correlation, default));
            await using var direct = server.CreateCommand("UPDATE control.gateway_admission SET enabled=false");
            var error = await Assert.ThrowsAsync<PostgresException>(() => direct.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }
        await using var restarted = database.CreateServerDataSource();
        var persisted = new PostgreSqlGatewayAdmissionPort(restarted);
        Assert.Equal(new GatewayAdmission(true, 1), await persisted.ReadAsync(default));
        Assert.Equal(GatewayAdmissionResult.Applied, await persisted.SetAsync(false, 1, true, sid, correlation, default));
        Assert.Equal(new GatewayAdmission(false, 2), await persisted.ReadAsync(default));
        await using var audit = database.DataSource.CreateCommand("""
            SELECT array_agg(safe_details->>'result' ORDER BY occurred_at), bool_and(actor_identifier=$1)
            FROM audit.activity WHERE action_name='control.gateway_admission' AND correlation_id=$2
            """);
        audit.Parameters.AddWithValue(sid.Value);
        audit.Parameters.AddWithValue(correlation.Value);
        await using var reader = await audit.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(["denied", "applied", "unchanged", "conflict", "applied"], reader.GetFieldValue<string[]>(0));
        Assert.True(reader.GetBoolean(1));
        await reader.DisposeAsync();
        await using var rejectAudit = database.DataSource.CreateCommand("""
            ALTER TABLE audit.activity ADD CONSTRAINT admission_test_reject
            CHECK(action_name <> 'control.gateway_admission') NOT VALID
            """);
        await rejectAudit.ExecuteNonQueryAsync();
        var failure = await Assert.ThrowsAsync<PostgresException>(() => persisted.SetAsync(true, 2, true, sid, correlation, default));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal(new GatewayAdmission(false, 2), await persisted.ReadAsync(default));
        await using var collector = database.CreateCollectorDataSource();
        await using var prohibited = collector.CreateCommand("SELECT * FROM control.read_gateway_admission()");
        var denied = await Assert.ThrowsAsync<PostgresException>(() => prohibited.ExecuteReaderAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }
}

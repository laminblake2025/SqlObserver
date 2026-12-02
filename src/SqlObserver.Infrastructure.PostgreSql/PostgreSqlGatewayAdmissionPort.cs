using Npgsql;
using SqlObserver.Application.Ports;
using SqlObserver.Domain.Auditing;

namespace SqlObserver.Infrastructure.PostgreSql;

internal sealed class PostgreSqlGatewayAdmissionPort(NpgsqlDataSource dataSource) : IGatewayAdmissionPort
{
    public async Task<GatewayAdmission> ReadAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT enabled,revision FROM control.read_gateway_admission()");
        command.CommandTimeout = 3;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) throw new InvalidDataException("Missing gateway admission state.");
        return new GatewayAdmission(reader.GetBoolean(0), reader.GetInt64(1));
    }

    public async Task<GatewayAdmissionResult> SetAsync(bool enabled, long expectedRevision, bool allowed,
        ActorSecurityIdentifier actor, AuditCorrelationId correlation, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT control.set_gateway_admission($1,$2,$3,$4,$5)");
        command.CommandTimeout = 5;
        command.Parameters.AddWithValue(enabled);
        command.Parameters.AddWithValue(expectedRevision);
        command.Parameters.AddWithValue(allowed);
        command.Parameters.AddWithValue(actor.Value);
        command.Parameters.AddWithValue(correlation.Value);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
        {
            "applied" => GatewayAdmissionResult.Applied,
            "unchanged" => GatewayAdmissionResult.Unchanged,
            "denied" => GatewayAdmissionResult.Denied,
            "conflict" => GatewayAdmissionResult.Conflict,
            _ => throw new InvalidDataException("Unexpected admission command result.")
        };
    }
}

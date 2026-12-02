using SqlObserver.Domain.Auditing;

namespace SqlObserver.Application.Ports;

public sealed record GatewayAdmission(bool Enabled, long Revision);

public enum GatewayAdmissionResult { Applied, Unchanged, Denied, Conflict }

public interface IGatewayAdmissionPort
{
    Task<GatewayAdmission> ReadAsync(CancellationToken cancellationToken);
    Task<GatewayAdmissionResult> SetAsync(bool enabled, long expectedRevision, bool allowed, ActorSecurityIdentifier actor,
        AuditCorrelationId correlation, CancellationToken cancellationToken);
}

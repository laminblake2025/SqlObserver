using SqlObserver.Application.Ports;
using SqlObserver.Domain.Auditing;
using SqlObserver.Domain.Authorization;

namespace SqlObserver.Application.Services;

public sealed class GatewayAdmissionService(IGatewayAdmissionPort repository)
{
    public Task<GatewayAdmissionResult> SetAsync(AuthorizationContext actor, bool deploymentAllows, bool enabled,
        long expectedRevision, AuditCorrelationId correlation, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(correlation);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(expectedRevision, 9_007_199_254_740_991L);
        bool allowed = actor.HasRoleForAllTargets(ApplicationRole.SecurityAdministrator) && (!enabled || deploymentAllows);
        return repository.SetAsync(enabled, expectedRevision, allowed, actor.ActorSid, correlation, token);
    }
}

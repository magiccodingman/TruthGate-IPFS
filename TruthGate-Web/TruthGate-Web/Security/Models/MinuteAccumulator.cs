namespace TruthGate_Web.Security.Models;

// All access is protected by RateLimiterService's state lock. Total is the live
// enforcement window; Persisted is an acknowledgement, not a destructive drain.
internal sealed class MinuteAccumulator
{
    public CounterValues Total;
    public CounterValues Persisted;
    public CounterValues Pending => Total - Persisted;
}

internal readonly record struct CounterValues(
    int PublicCalls = 0, int AdminBadKeyCalls = 0, int AdminGoodKeyCalls = 0,
    int GatewayCalls = 0, int GatewayOverageUsed = 0)
{
    public static CounterValues operator +(CounterValues left, CounterValues right) => new(
        left.PublicCalls + right.PublicCalls,
        left.AdminBadKeyCalls + right.AdminBadKeyCalls,
        left.AdminGoodKeyCalls + right.AdminGoodKeyCalls,
        left.GatewayCalls + right.GatewayCalls,
        left.GatewayOverageUsed + right.GatewayOverageUsed);

    public static CounterValues operator -(CounterValues left, CounterValues right) => new(
        left.PublicCalls - right.PublicCalls,
        left.AdminBadKeyCalls - right.AdminBadKeyCalls,
        left.AdminGoodKeyCalls - right.AdminGoodKeyCalls,
        left.GatewayCalls - right.GatewayCalls,
        left.GatewayOverageUsed - right.GatewayOverageUsed);
}

internal sealed class GlobalAccumulator
{
    public int TotalCalls;
    public int PersistedCalls;
    public int Pending => TotalCalls - PersistedCalls;
}

namespace SemiStep.Core.Plc.Configuration;

public sealed record PlcProtocolSettings(
	int MaxRetryAttempts,
	int PollingIntervalMs,
	int CommitTimeoutMs,
	int KeepAliveIntervalMs)
{
	public static PlcProtocolSettings Default => new(
		MaxRetryAttempts: 3,
		PollingIntervalMs: 100,
		CommitTimeoutMs: 5000,
		KeepAliveIntervalMs: 5000);
}

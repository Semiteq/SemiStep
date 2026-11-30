using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.State;

namespace SemiStep.Core.Plc;

public interface IS7Connection : IAsyncDisposable
{
	bool IsConnected { get; }
	DateTimeOffset? LastExchangeTime { get; }
	event Action<PlcConnectionState>? StateChanged;
	Task ConnectAsync(PlcConnectionSettings settings);
	Task DisconnectAsync();

	/// <summary>Closes the client and runs the link-loss path, as a failed keep-alive probe does.</summary>
	void DeclareLinkLost();
}

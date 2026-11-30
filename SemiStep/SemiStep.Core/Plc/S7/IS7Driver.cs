using SemiStep.Core.Plc.Configuration;

namespace SemiStep.Core.Plc.S7;

internal interface IS7Driver : IS7Transport, IAsyncDisposable
{
	/// <summary>A read or write passed the transport deadline and the driver closed the client.</summary>
	event Action? RequestDeadlinePassed;

	Task ConnectAsync(PlcConnectionSettings settings);

	Task DisconnectAsync();
}

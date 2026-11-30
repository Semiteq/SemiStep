using SemiStep.Core.Plc.S7;
using SemiStep.Tests.Helpers;

namespace SemiStep.Tests.S7.Helpers;

/// <summary>An in-memory transport that keeps written bytes per DB at any offset and serves reads from them.</summary>
internal sealed class StoringS7Transport : IS7Transport
{
	private readonly Dictionary<int, byte[]> _dataBlocks = [];

	// Set by the test thread, taken by the sync pool task; Interlocked.
	private ReadGate? _writeGate;
	private Exception? _writeFailure;

	public bool IsConnected => true;

	/// <summary>Holds the next write block until released, ignoring cancellation, then clears itself.</summary>
	public ReadGate? WriteGate
	{
		set => Volatile.Write(ref _writeGate, value);
	}

	/// <summary>The next write block throws it, then clears itself.</summary>
	public Exception? WriteFailure
	{
		set => Volatile.Write(ref _writeFailure, value);
	}

	public Task<byte[]> ReadBytesAsync(int dbNumber, int startByte, int count, CancellationToken ct = default)
	{
		ct.ThrowIfCancellationRequested();

		var result = new byte[count];
		if (_dataBlocks.TryGetValue(dbNumber, out var stored) && startByte < stored.Length)
		{
			Array.Copy(stored, startByte, result, 0, Math.Min(count, stored.Length - startByte));
		}

		return Task.FromResult(result);
	}

	public async Task WriteBytesAsync(int dbNumber, int startByte, byte[] data, CancellationToken ct = default)
	{
		if (Interlocked.Exchange(ref _writeGate, null) is { } gate)
		{
			await gate.WaitAsync(CancellationToken.None);
		}

		if (Interlocked.Exchange(ref _writeFailure, null) is { } failure)
		{
			throw failure;
		}

		ct.ThrowIfCancellationRequested();

		var required = startByte + data.Length;
		var stored = _dataBlocks.GetValueOrDefault(dbNumber) ?? [];
		if (stored.Length < required)
		{
			Array.Resize(ref stored, required);
		}

		Array.Copy(data, 0, stored, startByte, data.Length);
		_dataBlocks[dbNumber] = stored;
	}
}

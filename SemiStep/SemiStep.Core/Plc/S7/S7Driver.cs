using SemiStep.Core.Plc.Configuration;

using S7NetCpuType = S7.Net.CpuType;
using S7NetDataType = S7.Net.DataType;
using S7NetPlc = S7.Net.Plc;

namespace SemiStep.Core.Plc.S7;

internal sealed class S7Driver(TimeSpan transportDeadline) : IS7Driver
{
	/// <summary>The longest one PLC request may take: one connect attempt, or one PDU of a block read or write.</summary>
	public static readonly TimeSpan TransportDeadline = TimeSpan.FromSeconds(5);

	// S7netplus 0.20 splits an async read at MaxPDUSize - 18 bytes and an async write at MaxPDUSize - 35 bytes.
	// A chunk of that size reaches the PLC as one request, so each request gets its own deadline.
	private const int ReadRequestOverhead = 18;
	private const int WriteRequestOverhead = 35;

	private readonly TimeSpan _transportDeadline = transportDeadline;
	private readonly TransportSerializer _serializer = new();

	// Written by connect/disconnect (UI or reconnect thread), read by the poll, keep-alive and sync threads;
	// every access goes through Volatile or Interlocked.
	private S7NetPlc? _plc;

	public bool IsConnected => Volatile.Read(ref _plc)?.IsConnected ?? false;

	public event Action? RequestDeadlinePassed;

	public async ValueTask DisposeAsync()
	{
		await DisconnectAsync();
		_serializer.Dispose();
	}

	public async Task ConnectAsync(PlcConnectionSettings settings)
	{
		Interlocked.Exchange(ref _plc, null)?.Close();

		var plc = new S7NetPlc(
			S7NetCpuType.S71500,
			settings.IpAddress,
			settings.Port,
			(short)settings.Rack,
			(short)settings.Slot);
		Volatile.Write(ref _plc, plc);

		using var deadline = new CancellationTokenSource(_transportDeadline);
		try
		{
			await plc.OpenAsync(deadline.Token);
		}
		catch (Exception ex) when (deadline.IsCancellationRequested)
		{
			throw CloseOnDeadline(plc, ex);
		}
	}

	public Task DisconnectAsync()
	{
		Interlocked.Exchange(ref _plc, null)?.Close();

		return Task.CompletedTask;
	}

	public async Task<byte[]> ReadBytesAsync(int dbNumber, int startByte, int count, CancellationToken ct = default)
	{
		var bytes = new byte[count];
		await RunBlockTransferAsync(
			async plc =>
			{
				var chunkSize = ChunkSize(plc, ReadRequestOverhead);
				for (var offset = 0; offset < count; offset += chunkSize)
				{
					var chunk = bytes.AsMemory(offset, Math.Min(chunkSize, count - offset));
					var chunkStart = startByte + offset;
					await RunWithDeadlineAsync(
						plc,
						token => plc.ReadBytesAsync(chunk, S7NetDataType.DataBlock, dbNumber, chunkStart, token),
						ct);
				}
			},
			ct);

		return bytes;
	}

	public Task WriteBytesAsync(int dbNumber, int startByte, byte[] data, CancellationToken ct = default)
	{
		return RunBlockTransferAsync(
			async plc =>
			{
				var chunkSize = ChunkSize(plc, WriteRequestOverhead);
				for (var offset = 0; offset < data.Length; offset += chunkSize)
				{
					var chunk = data.AsMemory(offset, Math.Min(chunkSize, data.Length - offset));
					var chunkStart = startByte + offset;
					await RunWithDeadlineAsync(
						plc,
						token => plc.WriteBytesAsync(S7NetDataType.DataBlock, dbNumber, chunkStart, chunk, token),
						ct);
				}
			},
			ct);
	}

	private async Task RunBlockTransferAsync(Func<S7NetPlc, Task> transfer, CancellationToken ct)
	{
		try
		{
			await _serializer.RunAsync(() => transfer(RequirePlc()), ct);
		}
		catch (TimeoutException)
		{
			RequestDeadlinePassed?.Invoke();
			throw;
		}
	}

	private async Task RunWithDeadlineAsync(S7NetPlc plc, Func<CancellationToken, Task> request, CancellationToken ct)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
		deadline.CancelAfter(_transportDeadline);
		try
		{
			await request(deadline.Token);
		}
		catch (Exception ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
		{
			throw CloseOnDeadline(plc, ex);
		}
		catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
		{
			// S7netplus closes the socket on cancellation, so a request between two socket calls fails with a
			// socket error instead of a cancellation.
			throw new OperationCanceledException("The PLC request was cancelled", ex, ct);
		}
	}

	private static int ChunkSize(S7NetPlc plc, int requestOverhead)
	{
		var chunkSize = plc.MaxPDUSize - requestOverhead;

		return chunkSize > 0
			? chunkSize
			: throw new InvalidOperationException(
				$"The negotiated PDU of {plc.MaxPDUSize} bytes has no room after a {requestOverhead}-byte request header");
	}

	private S7NetPlc RequirePlc()
	{
		return Volatile.Read(ref _plc) ?? throw new DriverNotConnectedException();
	}

	private TimeoutException CloseOnDeadline(S7NetPlc plc, Exception cause)
	{
		Interlocked.CompareExchange(ref _plc, null, plc);
		plc.Close();

		return new TimeoutException($"The PLC request passed the {_transportDeadline.TotalSeconds} s deadline", cause);
	}
}

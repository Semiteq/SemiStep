using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

using SemiStep.Core.Plc.Configuration;

namespace SemiStep.Tests.S7.Helpers;

internal enum LoopbackS7Behavior
{
	/// <summary>Accepts the TCP connection and never answers.</summary>
	NeverAnswer,

	/// <summary>Confirms the ISO connection and the S7 setup, then never answers.</summary>
	ConnectThenNeverAnswer,

	/// <summary>Answers block reads and writes from its own memory after a delay per request.</summary>
	Answer,
}

/// <summary>A loopback S7 server that speaks just enough of the protocol for S7netplus 0.20.</summary>
internal sealed class LoopbackS7Server : IAsyncDisposable
{
	private const int TpktHeaderLength = 4;
	private const int FrameHeaderLength = 7;
	private const byte ReadFunction = 0x04;
	private const byte WriteFunction = 0x05;
	private const int ItemLengthOffset = 23;
	private const int ItemDbOffset = 25;
	private const int ItemAddressOffset = 28;
	private const int WriteDataOffset = 35;
	private const int DbSize = 4096;

	private static readonly byte[] _connectionConfirm =
	[
		0x03, 0x00, 0x00, 0x16,
		0x11, 0xD0, 0x00, 0x01, 0x00, 0x01, 0x00, 0xC0, 0x01, 0x0A, 0xC1, 0x02, 0x01, 0x00, 0xC2, 0x02, 0x01, 0x02,
	];

	private readonly LoopbackS7Behavior _behavior;
	private readonly TimeSpan _responseDelay;
	private readonly int _pduSize;
	private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
	private readonly CancellationTokenSource _stop = new();
	private readonly ConcurrentDictionary<int, byte[]> _dataBlocks = new();
	private readonly Task _acceptLoop;

	// Changed by the accept loop and the per-connection tasks (thread pool), read by the test thread.
	private int _acceptedCount;
	private int _openCount;
	private int _requestCount;

	public LoopbackS7Server(LoopbackS7Behavior behavior, TimeSpan responseDelay = default, int pduSize = 480)
	{
		_behavior = behavior;
		_responseDelay = responseDelay;
		_pduSize = pduSize;
		_listener.Start();
		_acceptLoop = Task.Run(AcceptLoopAsync);
	}

	public PlcConnectionSettings Settings =>
		new("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, Rack: 0, Slot: 1);

	public int AcceptedCount => Volatile.Read(ref _acceptedCount);

	/// <summary>Accepted connections the client has not closed yet.</summary>
	public int OpenCount => Volatile.Read(ref _openCount);

	/// <summary>Block read and write requests answered.</summary>
	public int RequestCount => Volatile.Read(ref _requestCount);

	public async ValueTask DisposeAsync()
	{
		await _stop.CancelAsync();
		_listener.Stop();
		try
		{
			await _acceptLoop;
		}
		catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
		{
		}

		_stop.Dispose();
	}

	private async Task AcceptLoopAsync()
	{
		while (!_stop.IsCancellationRequested)
		{
			var client = await _listener.AcceptTcpClientAsync(_stop.Token);
			Interlocked.Increment(ref _acceptedCount);
			Interlocked.Increment(ref _openCount);
			_ = Task.Run(() => ServeAsync(client));
		}
	}

	private async Task ServeAsync(TcpClient client)
	{
		using (client)
		{
			try
			{
				var stream = client.GetStream();
				if (_behavior != LoopbackS7Behavior.NeverAnswer)
				{
					await ReadFrameAsync(stream);
					await stream.WriteAsync(_connectionConfirm, _stop.Token);
					await ReadFrameAsync(stream);
					await stream.WriteAsync(BuildSetupAck(), _stop.Token);
				}

				if (_behavior == LoopbackS7Behavior.Answer)
				{
					await AnswerRequestsAsync(stream);
				}

				var buffer = new byte[1024];
				while (await stream.ReadAsync(buffer, _stop.Token) > 0)
				{
				}
			}
			catch (Exception ex) when (ex is IOException or OperationCanceledException or EndOfStreamException)
			{
			}
			finally
			{
				Interlocked.Decrement(ref _openCount);
			}
		}
	}

	private async Task AnswerRequestsAsync(NetworkStream stream)
	{
		while (true)
		{
			var frame = await ReadFrameAsync(stream);
			await Task.Delay(_responseDelay, _stop.Token);
			var length = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(ItemLengthOffset));
			var dataBlock = _dataBlocks.GetOrAdd(
				BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(ItemDbOffset)),
				_ => new byte[DbSize]);
			var address = ((frame[ItemAddressOffset] << 16) | BinaryPrimitives.ReadUInt16BigEndian(
				frame.AsSpan(ItemAddressOffset + 1))) >> 3;

			byte[] response;
			if (frame[FrameHeaderLength + 10] == WriteFunction)
			{
				frame.AsSpan(WriteDataOffset, length).CopyTo(dataBlock.AsSpan(address));
				response = BuildFrame([.. AckHeader(parameterLength: 2, dataLength: 1), WriteFunction, 0x01, 0xFF]);
			}
			else
			{
				var payload = new byte[18 + length];
				byte[] header = [.. AckHeader(parameterLength: 2, dataLength: 0), ReadFunction, 0x01, 0xFF, 0x04];
				header.CopyTo(payload, 0);
				BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(16), (ushort)(length * 8));
				dataBlock.AsSpan(address, length).CopyTo(payload.AsSpan(18));
				response = BuildFrame(payload);
			}

			Interlocked.Increment(ref _requestCount);
			await stream.WriteAsync(response, _stop.Token);
		}
	}

	private byte[] BuildSetupAck()
	{
		byte[] payload = [.. AckHeader(parameterLength: 8, dataLength: 0), 0xF0, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00];
		BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(18), (ushort)_pduSize);

		return BuildFrame(payload);
	}

	private static byte[] AckHeader(byte parameterLength, byte dataLength)
	{
		return [0x32, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, parameterLength, 0x00, dataLength, 0x00, 0x00];
	}

	private static byte[] BuildFrame(byte[] s7Payload)
	{
		var frame = new byte[FrameHeaderLength + s7Payload.Length];
		frame[0] = 0x03;
		BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)frame.Length);
		frame[4] = 0x02;
		frame[5] = 0xF0;
		frame[6] = 0x80;
		s7Payload.CopyTo(frame, FrameHeaderLength);

		return frame;
	}

	private async Task<byte[]> ReadFrameAsync(NetworkStream stream)
	{
		var header = new byte[TpktHeaderLength];
		await stream.ReadExactlyAsync(header, _stop.Token);
		var frame = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2))];
		header.CopyTo(frame, 0);
		await stream.ReadExactlyAsync(frame.AsMemory(TpktHeaderLength), _stop.Token);

		return frame;
	}
}

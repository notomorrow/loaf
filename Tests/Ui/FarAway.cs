using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Loaf.Ui.Tests;

/// <summary>Stands between a client and a server on this machine and holds every byte back for a while, each way, as the
/// distance to a real server does. How much gets through at once isn't held back.</summary>
public sealed class FarAway : IDisposable
{
	private readonly TcpListener mListener;
	private readonly CancellationTokenSource mStop = new();

	public FarAway(int port, int server_port, TimeSpan delay)
	{
		mListener = new TcpListener(IPAddress.Loopback, port);
		mListener.Start();
		_ = AcceptAsync(server_port, delay);
	}

	private async Task AcceptAsync(int server_port, TimeSpan delay)
	{
		try
		{
			while (true)
			{
				var client = await mListener.AcceptTcpClientAsync(mStop.Token);
				var server = new TcpClient { NoDelay = true };
				client.NoDelay = true;
				await server.ConnectAsync(IPAddress.Loopback, server_port, mStop.Token);
				_ = PumpAsync(client, server, delay);
				_ = PumpAsync(server, client, delay);
			}
		}
		catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
		{
		}
	}

	private async Task PumpAsync(TcpClient from, TcpClient to, TimeSpan delay)
	{
		var held = Channel.CreateUnbounded<(DateTime Due, byte[] Bytes)>();
		var sending = SendAsync();

		try
		{
			var buffer = new byte[256 * 1024];
			var source = from.GetStream();

			while (await source.ReadAsync(buffer, mStop.Token) is var count and > 0)
			{
				held.Writer.TryWrite((DateTime.UtcNow + delay, buffer[..count]));
			}
		}
		catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
		{
		}

		held.Writer.TryComplete();
		await sending;
		to.Dispose();

		async Task SendAsync()
		{
			try
			{
				var target = to.GetStream();

				await foreach (var (due, bytes) in held.Reader.ReadAllAsync(mStop.Token))
				{
					// Task.Delay is only good to 15 ms or so, so the last of the wait is spent looking at the clock.
					while (due - DateTime.UtcNow is { Ticks: > 0 } left)
					{
						if (left > TimeSpan.FromMilliseconds(20)) await Task.Delay(left - TimeSpan.FromMilliseconds(18), mStop.Token);
						else Thread.Sleep(0);
					}

					await target.WriteAsync(bytes, mStop.Token);
				}
			}
			catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
			{
			}
		}
	}

	public void Dispose()
	{
		mStop.Cancel();
		mListener.Dispose();
	}
}

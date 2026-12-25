using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace RuntimeLens.LoadTest;

internal sealed record LoadResult(long Requests, long Errors, double Seconds, double[] LatenciesMs)
{
    public double RequestsPerSecond => Requests / Seconds;

    public double Percentile(double percentile)
        => LatenciesMs.Length == 0 ? 0 : LatenciesMs[Math.Min(LatenciesMs.Length - 1, (int)Math.Ceiling(LatenciesMs.Length * percentile / 100) - 1)];
}

/// <summary>
/// Sends requests over a fixed number of keep-alive connections. Plain sockets keep the generator cheap, because it shares the
/// machine with the server.
/// </summary>
internal static class LoadGenerator
{
    /// <summary>
    /// Sends at a constant rate, no matter how fast the server answers. Latency counts from the moment a request was due: a
    /// server which stalls cannot hide the requests that had to wait (coordinated omission).
    /// </summary>
    public static async Task<LoadResult> RunAtRateAsync(int port, int rate, TimeSpan duration, int connections)
    {
        var due = Channel.CreateUnbounded<long>(new UnboundedChannelOptions { SingleWriter = true });
        var total = (long)(rate * duration.TotalSeconds);
        var start = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10;
        var clock = new Thread(() =>
        {
            var spin = new SpinWait();
            for (long i = 0; i < total; i++)
            {
                var at = start + i * Stopwatch.Frequency / rate;
                while (Stopwatch.GetTimestamp() < at) spin.SpinOnce(sleep1Threshold: -1);
                due.Writer.TryWrite(at);
            }
            due.Writer.Complete();
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };

        var workers = Enumerable.Range(0, connections).Select(worker => Task.Run(async () =>
        {
            using var connection = await Connection.OpenAsync(port);
            var latencies = new List<double>((int)(total / connections * 2));
            long errors = 0;
            await foreach (var at in due.Reader.ReadAllAsync())
            {
                if (!await connection.SendAsync(worker)) errors++;
                latencies.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
            }
            return (latencies, errors);
        })).ToArray();

        clock.Start();
        return Combine(await Task.WhenAll(workers), Stopwatch.GetElapsedTime(start).TotalSeconds);
    }

    /// <summary>Every connection sends its next request as soon as the previous one is answered: the highest possible load.</summary>
    public static async Task<LoadResult> RunAtFullSpeedAsync(int port, TimeSpan duration, int connections)
    {
        var start = Stopwatch.GetTimestamp();
        var workers = Enumerable.Range(0, connections).Select(worker => Task.Run(async () =>
        {
            using var connection = await Connection.OpenAsync(port);
            var latencies = new List<double>(100_000);
            long errors = 0;
            while (Stopwatch.GetElapsedTime(start) < duration)
            {
                var sent = Stopwatch.GetTimestamp();
                if (!await connection.SendAsync(worker)) errors++;
                latencies.Add(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
            }
            return (latencies, errors);
        })).ToArray();

        return Combine(await Task.WhenAll(workers), Stopwatch.GetElapsedTime(start).TotalSeconds);
    }

    private static LoadResult Combine((List<double> Latencies, long Errors)[] workers, double seconds)
    {
        var latencies = workers.SelectMany(w => w.Latencies).ToArray();
        Array.Sort(latencies);
        return new LoadResult(latencies.Length, workers.Sum(w => w.Errors), seconds, latencies);
    }

    private sealed class Connection(Socket socket) : IDisposable
    {
        private static readonly byte[][] Requests = Enumerable.Range(0, 256)
            .Select(id => Encoding.ASCII.GetBytes($"GET /orders/{id} HTTP/1.1\r\nHost: 127.0.0.1\r\nAccept: application/json\r\n\r\n")).ToArray();

        private readonly byte[] _buffer = new byte[16 * 1024];
        private int _next;

        public static async Task<Connection> OpenAsync(int port)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(IPAddress.Loopback, port);
            return new Connection(socket);
        }

        public async ValueTask<bool> SendAsync(int worker)
        {
            await socket.SendAsync(Requests[(worker + _next++) & 255]);

            var received = 0;
            var expected = int.MaxValue;
            while (received < expected)
            {
                var read = await socket.ReceiveAsync(_buffer.AsMemory(received));
                if (read == 0) throw new IOException("The server closed the connection.");
                received += read;
                if (expected == int.MaxValue) expected = GetResponseLength(_buffer.AsSpan(0, received));
            }
            return _buffer.AsSpan(0, received).StartsWith("HTTP/1.1 200"u8);
        }

        private static int GetResponseLength(ReadOnlySpan<byte> response)
        {
            var end = response.IndexOf("\r\n\r\n"u8);
            if (end < 0) return int.MaxValue;
            var header = response[..end];
            var at = header.IndexOf("Content-Length: "u8);
            if (at < 0) throw new IOException("The response has no length.");
            _ = System.Buffers.Text.Utf8Parser.TryParse(header[(at + 16)..], out int length, out _);
            return end + 4 + length;
        }

        public void Dispose() => socket.Dispose();
    }
}

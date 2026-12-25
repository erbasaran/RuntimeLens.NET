using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime;
using System.Runtime.InteropServices;

namespace RuntimeLens.LoadTest;

/// <summary>Runs every configuration in rounds, so that slow drifts of the machine affect all of them alike, and prints the medians.</summary>
internal sealed class LoadTestRunner(string[] modes, int[] rates, TimeSpan duration, int rounds, int connections)
{
    private sealed record Measurement(string Mode, int Rate, LoadResult Load, ServerStats Before, ServerStats After)
    {
        /// <summary>Average number of busy cores at a fixed rate. It includes threads which spin while they wait for work.</summary>
        public double CpuCores => (After.CpuMs - Before.CpuMs) / 1000 / Load.Seconds;
        public double CpuMicroseconds => (After.CpuMs - Before.CpuMs) * 1000 / Load.Requests;
        public double GcPausePercent => (After.GcPauseMs - Before.GcPauseMs) / 10 / Load.Seconds;
        public double AllocatedKb => (After.AllocatedBytes - Before.AllocatedBytes) / 1024.0 / Load.Requests;
        public double WorkingSetMb => After.WorkingSet / 1024.0 / 1024.0;
        public double DroppedPercent => After.Dropped == Before.Dropped ? 0 : 100.0 * (After.Dropped - Before.Dropped) / (After.Dropped - Before.Dropped + After.Recorded - Before.Recorded);
    }

    private static readonly Dictionary<string, string> Names = new()
    {
        ["none"] = "Without RuntimeLens",
        ["memory"] = "RuntimeLens, in memory",
        ["sqlite"] = "RuntimeLens, SQLite",
        ["sampled"] = "RuntimeLens, 10% sampling",
        ["offline"] = "RuntimeLens, collector unreachable"
    };

    public async Task RunAsync()
    {
        Console.WriteLine($"{Environment.ProcessorCount} logical processors, {RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"{connections} connections, {duration.TotalSeconds:0.#} s per measurement, median of {rounds} round(s)");

        // Collections of the load generator itself must not show up as latency of the server.
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;

        var results = new List<Measurement>();
        for (var round = 1; round <= rounds; round++)
        {
            foreach (var mode in modes)
            {
                Console.Error.WriteLine($"Round {round}: {Names[mode]}");
                results.AddRange(await MeasureAsync(mode));
            }
        }

        foreach (var rate in rates.Append(0))
        {
            Console.WriteLine();
            Console.WriteLine(rate == 0 ? "### Full speed" : $"### {rate:N0} requests/s");
            Console.WriteLine();
            Console.WriteLine("| Configuration | Requests/s | P50 | P95 | P99 | P99.9 | " + (rate == 0 ? "CPU/request" : "CPU cores") + " | GC pauses | Allocated/request | Memory | Dropped telemetry | Errors |");
            Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
            foreach (var mode in modes)
            {
                var runs = results.Where(r => r.Mode == mode && r.Rate == rate).ToList();
                double Median(Func<Measurement, double> value) => runs.Select(value).Order().ElementAt(runs.Count / 2);
                Console.WriteLine(
                    $"| {Names[mode]} | {Median(r => r.Load.RequestsPerSecond):N0} | {Median(r => r.Load.Percentile(50)):0.00} ms | {Median(r => r.Load.Percentile(95)):0.00} ms | " +
                    $"{Median(r => r.Load.Percentile(99)):0.00} ms | {Median(r => r.Load.Percentile(99.9)):0.00} ms | {(rate == 0 ? $"{Median(r => r.CpuMicroseconds):0} µs" : $"{Median(r => r.CpuCores):0.00}")} | {Median(r => r.GcPausePercent):0.00}% | {Median(r => r.AllocatedKb):0.0} KB | " +
                    $"{Median(r => r.WorkingSetMb):0} MB | {(mode is "none" or "offline" ? "–" : $"{Median(r => r.DroppedPercent):0.0}%")} | {runs.Sum(r => r.Load.Errors)} |");
            }
        }
    }

    private async Task<List<Measurement>> MeasureAsync(string mode)
    {
        var port = GetFreePort();
        var directory = Directory.CreateTempSubdirectory("runtimelens-loadtest-");
        using var server = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["--server", mode, port.ToString(), directory.FullName]) { UseShellExecute = false })!;
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            await WaitUntilReadyAsync(client, server);

            // Tiered compilation needs a few thousand requests until the code runs at its final speed.
            await LoadGenerator.RunAtFullSpeedAsync(port, TimeSpan.FromSeconds(4), connections);
            await Task.Delay(1500);

            var results = new List<Measurement>();
            foreach (var rate in rates.Append(0))
            {
                var before = await ReadStatsAsync(client);
                var load = rate == 0
                    ? await LoadGenerator.RunAtFullSpeedAsync(port, duration, connections)
                    : await LoadGenerator.RunAtRateAsync(port, rate, duration, connections);

                // Telemetry is written in the background: its cost belongs to the measurement as well.
                await Task.Delay(1500);
                results.Add(new Measurement(mode, rate, load, before, await ReadStatsAsync(client)));
            }
            return results;
        }
        finally
        {
            server.Kill();
            await server.WaitForExitAsync();
            await DeleteAsync(directory);
        }
    }

    /// <summary>The files of a stopped process stay locked for a moment, for example by a virus scanner.</summary>
    private static async Task DeleteAsync(DirectoryInfo directory)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                directory.Delete(recursive: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(250);
            }
        }
    }

    private static async Task<ServerStats> ReadStatsAsync(HttpClient client) => (await client.GetFromJsonAsync<ServerStats>("/_stats"))!;

    private static async Task WaitUntilReadyAsync(HttpClient client, Process server)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (server.HasExited) throw new InvalidOperationException($"The server stopped with exit code {server.ExitCode}.");
            try
            {
                await ReadStatsAsync(client);
                return;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(100);
            }
        }
        throw new TimeoutException("The server did not start.");
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

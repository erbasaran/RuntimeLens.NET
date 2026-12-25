# Benchmarks

**In short:** at 5,000 requests per second, RuntimeLens with SQLite adds 0.05 ms to P95 latency and 0.13 ms to P99. At 10,000, the difference at P95 is the same, but P99 rises to 5 ms. Under more load than storage can handle, it drops telemetry and keeps serving requests.

## At a Glance

The test application answers every request with JSON and writes one log entry. RuntimeLens records both, so 1,000 requests per second are 2,000 records per second.

| Question | Measured |
|---|---|
| Typical latency (P50), up to 10,000 requests/s | At most +0.02 ms |
| P95, up to 10,000 requests/s | At most +0.05 ms |
| P99 at 1,000 / 5,000 / 10,000 requests/s with SQLite | 0.47 / 0.36 / 5.03 ms (without RuntimeLens: 0.46 / 0.23 / 0.36 ms) |
| CPU time per request | +19 µs, with 10% sampling +10 µs. SQLite adds the [cost of storage](#storage) in the background |
| Highest throughput of the application | 64,400 → 58,600 requests/s with SQLite (−9%); in memory −10%, with 10% sampling −7% |
| Memory of the process | +30 to 170 MB |
| Sustained load that SQLite stores without loss | 7,500 requests/s (15,000 records/s) in one process |
| More load than that | Telemetry is dropped and counted; no failed requests |
| Central collector unreachable | P50 and P95 as in memory; no failed requests |
| Tracing switched off | 1 ns per operation, no allocation |

**What this means for you**

- **Below about 5,000 requests per second and instance**, use the defaults. The difference is hard to measure.
- **Above that**, set `options.Sampling.Rate`, for example to `0.1`. Latency and memory allocation then stay close to those of the application alone.
- **If P99 below a few milliseconds matters at 10,000 requests per second and more**, sample as well. The additional garbage collections, not waiting for storage, cause those outliers.

## Behavior Under High Traffic

Every table shows the median of three rounds. No configuration caused a failed request. At 1,000 requests per second, differences below 0.1 ms are measurement noise, also where RuntimeLens looks faster.

### 1,000 requests/s

| Configuration | P50 | P95 | P99 | P99.9 | GC pauses | Allocated/request | Dropped telemetry |
|---|---:|---:|---:|---:|---:|---:|---:|
| Without RuntimeLens | 0.33 ms | 0.42 ms | 0.46 ms | 0.75 ms | 0.05% | 4.3 KB | – |
| In memory | 0.29 ms | 0.43 ms | 0.47 ms | 2.01 ms | 0.14% | 7.4 KB | 0% |
| SQLite | 0.26 ms | 0.43 ms | 0.47 ms | 2.80 ms | 0.17% | 10.8 KB | 0% |
| 10% sampling, in memory | 0.26 ms | 0.43 ms | 0.48 ms | 0.94 ms | 0.07% | 6.2 KB | 0% |
| Collector unreachable | 0.25 ms | 0.42 ms | 0.46 ms | 0.71 ms | 0.00% | 7.5 KB | – |

### 5,000 requests/s

| Configuration | P50 | P95 | P99 | P99.9 | GC pauses | Allocated/request | Dropped telemetry |
|---|---:|---:|---:|---:|---:|---:|---:|
| Without RuntimeLens | 0.08 ms | 0.10 ms | 0.23 ms | 0.63 ms | 0.16% | 4.2 KB | – |
| In memory | 0.10 ms | 0.12 ms | 0.34 ms | 6.00 ms | 0.64% | 7.3 KB | 0% |
| SQLite | 0.10 ms | 0.15 ms | 0.36 ms | 7.39 ms | 0.69% | 10.7 KB | 0% |
| 10% sampling, in memory | 0.09 ms | 0.11 ms | 0.26 ms | 2.06 ms | 0.29% | 6.1 KB | 0% |
| Collector unreachable | 0.09 ms | 0.13 ms | 1.93 ms | 13.84 ms | 0.97% | 7.3 KB | – |

### 10,000 requests/s

| Configuration | P50 | P95 | P99 | P99.9 | GC pauses | Allocated/request | Dropped telemetry |
|---|---:|---:|---:|---:|---:|---:|---:|
| Without RuntimeLens | 0.08 ms | 0.10 ms | 0.36 ms | 0.74 ms | 0.45% | 4.2 KB | – |
| In memory | 0.09 ms | 0.13 ms | 2.10 ms | 6.39 ms | 1.29% | 7.2 KB | 0% |
| SQLite | 0.09 ms | 0.15 ms | 5.03 ms | 11.06 ms | 1.77% | 10.7 KB | 0% in 4 s, see below |
| 10% sampling, in memory | 0.09 ms | 0.11 ms | 0.40 ms | 2.71 ms | 0.57% | 6.1 KB | 0% |
| Collector unreachable | 0.09 ms | 0.14 ms | 5.89 ms | 14.42 ms | 1.40% | 7.3 KB | – |

P99 with an unreachable collector varies from run to run: when this configuration was repeated with five rounds, it was 0.47 ms at 5,000 and 2.89 ms at 10,000 requests per second (in memory: 0.36 and 2.22 ms).

### Full speed

64 connections send the next request as soon as the previous one is answered. All processor cores are busy.

| Configuration | Requests/s | P50 | P95 | P99 | P99.9 | CPU/request | Memory | Dropped telemetry |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Without RuntimeLens | 64,405 | 0.95 ms | 1.18 ms | 2.01 ms | 2.78 ms | 45 µs | 67 MB | – |
| In memory | 57,722 | 1.02 ms | 1.19 ms | 5.87 ms | 8.28 ms | 64 µs | 139 MB | 0% |
| SQLite | 58,628 | 1.02 ms | 1.19 ms | 2.19 ms | 11.17 ms | 72 µs | 207 MB | 88.4% |
| 10% sampling, in memory | 59,920 | 1.01 ms | 1.20 ms | 2.80 ms | 4.60 ms | 55 µs | 99 MB | 0% |
| Collector unreachable | 57,799 | 1.02 ms | 1.18 ms | 5.03 ms | 13.79 ms | 66 µs | 238 MB | – |

With SQLite, about 117,000 records arrive per second here, far more than one file can take. The queue keeps the newest records and drops the rest, while the application answers as many requests as with telemetry in memory.

### Sustained load with SQLite

One round of 40 seconds for each rate. Short peaks above the limit are caught by the queue; longer ones lose telemetry.

| Requests/s | Records/s | P50 | P95 | P99 | Dropped telemetry |
|---:|---:|---:|---:|---:|---:|
| 5,000 | 10,000 | 0.10 ms | 0.15 ms | 0.44 ms | 0% |
| 7,500 | 15,000 | 0.10 ms | 0.16 ms | 2.33 ms | 0% |
| 10,000 | 20,000 | 0.10 ms | 0.24 ms | 10.82 ms | 9.1% |

The dashboard shows dropped telemetry under **Settings**. To store more, use sampling, a faster disk and processor, or a larger queue (`options.Pipeline.QueueCapacity`) for longer peaks.

## Why Requests Do Not Wait

- A request only puts finished telemetry into a bounded queue. If the queue is full, telemetry is dropped, by default the oldest. No setting makes a request wait.
- One background worker masks, evaluates, and stores the telemetry in batches. Under load, the batches grow, which makes each record cheaper.
- On Windows, this work and the SQLite writes run with lower thread priority, so that threads which serve requests go first.

## Single Operations

| Operation | Time | Allocated |
|---|---:|---:|
| Span, tracing switched off | 0.9 ns | 0 B |
| Span, not sampled | 42 ns | 104 B |
| Span with two tags, recorded | 3.7 µs | 1.8 KB |
| Log entry with two properties | 1.0 µs | 446 B |
| Counter, gauge, and histogram (all three) | 107 ns | 120 B |
| Masking one SQL statement and one URL | 2.6 µs | 1.5 KB |

A recorded span includes memory and garbage collection figures, the W3C activity, and handing it to the queue.

## Storage

| Storage | Cost per record | Where |
|---|---:|---|
| Memory, spans | 0.6 µs | Background worker |
| JSON Lines files, spans | 8 µs | Background worker |
| SQLite, small spans | 70 µs | Background worker |
| SQLite, request spans with HTTP details | 125 µs | Background worker |
| SQLite, log entries with properties | 49 µs | Background worker |

The SQLite values apply to batches of 500, depend on the disk, and vary more than the others. Under load the batches grow: in the sustained test above, one file took about 9,000 requests per second, which is about 110 µs for the span and the log entry together. Without payload compression, a request span takes about 107 µs and the files grow by a fifth.

**SQLite stays fast as files grow.** Version 2.1 uses a new file layout. The table shows the average cost of each row when the given number of spans and log entries of one hour is written in batches of 500. The records are small; 2.0 was measured on .NET 10, 2.1 on .NET 11:

| Rows in the file | Span, 2.0 | Span, 2.1 | Log entry, 2.0 | Log entry, 2.1 |
|---:|---:|---:|---:|---:|
| 20,000 | 130 µs | 92 µs | 64 µs | 21 µs |
| 200,000 | 660 µs | 69 µs | 125 µs | 16 µs |

**Reading** from a file with 400,000 spans and 400,000 log entries of several hours: the first page of requests, or of one category such as `HttpClient`, takes up to 18 ms, all spans of a trace up to 19 ms, its log entries up to 26 ms, and the connections of the topology map about 105 ms.

PostgreSQL, SQL Server, and Oracle are not listed, because their speed depends mainly on the server and the network.

## How It Was Measured

- **Machine:** Intel Core i7-1068NG7 (laptop, 2.30 GHz, 4 cores, 8 threads), Windows 10, .NET 11.0.1, RuntimeLens 2.1.0, December 2026.
- **Load test:** ASP.NET Core in its own process, 64 connections, 4 seconds per measurement after a warm-up. The configurations take turns in three rounds, and the tables show the median of each value.
- **Load generator on the same machine:** it competes for the same cores. Expect better values on a server. The differences between the configurations matter more than the absolute numbers.
- **P99.9 is only a rough indication.** At 1,000 requests per second it describes four requests per round, and other programs on the machine influence it.
- **CPU time per request** comes from the run at full speed. At lower rates, waiting .NET threads spin for a moment, which hides the real cost. With SQLite, this run stores only the 12% of the telemetry that is not dropped.
- **Single operations:** BenchmarkDotNet 0.15.8, short job (three iterations), so read them as an order of magnitude.

Run the measurements on your own hardware:

```bash
# Load test, about 7 minutes. --help lists all options; more rounds give steadier P99 values.
dotnet run -c Release --project benchmarks/RuntimeLens.LoadTest -- --rounds 3 --seconds 4

# Sustained load, about 3 minutes
dotnet run -c Release --project benchmarks/RuntimeLens.LoadTest -- --modes sqlite --rates 5000,7500,10000 --seconds 40 --rounds 1

# Single operations, about 2 minutes
dotnet run -c Release --project benchmarks/RuntimeLens.Benchmarks -- --filter "*"
```

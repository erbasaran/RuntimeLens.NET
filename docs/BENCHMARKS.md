# RuntimeLens — BenchmarkDotNet Measured Results

All numbers below were measured directly with `BenchmarkDotNet v0.15.8` (`--job short`, `MemoryDiagnoser`) on the codebase at `v2.0.0`.

## Environment

- **CPU**: 13th Gen Intel Core i7-13700 (2.10 GHz, 16 physical / 24 logical cores)
- **OS**: Windows 10 (10.0.19044)
- **SDK / Runtime**: .NET SDK 11.0.100 running on `.NET 10.0.15` (X64 RyuJIT x86-64-v3, Concurrent Workstation GC)
- **Job**: `ShortRun` (`WarmupCount=3`, `IterationCount=3`, `LaunchCount=1`)
- **Command**:
  ```bash
  dotnet run -c Release --project benchmarks/RuntimeLens.Benchmarks/RuntimeLens.Benchmarks.csproj -- --filter * --job short
  ```

## Measured Results (`v2.0.0`)

| Benchmark | Mean | StdDev | Allocated | Notes |
|---|---:|---:|---:|---|
| Scope lifecycle (Monitoring Disabled) | **0.56 ns** | 0.02 ns | **0 B** | Returns singleton `NoOpSpanScope.Instance` |
| Scope lifecycle (0% Sampling) | **3.94 ns** | 0.01 ns | **0 B** | Head-sampled root scope returns `NoOpSpanScope.Instance` |
| Scope lifecycle (Monitoring Enabled) | **4.04 µs** | 0.30 µs | **2,541 B** | Full span lifecycle: `Stopwatch.GetTimestamp`, memory/GC tracking, W3C Activity, 2 masked tags, async pipeline enqueue |
| Custom Metrics (Counter + Gauge + Histogram) | **1.40 µs** | 0.07 µs | **888 B** | 3 combined metric recordings (~466 ns & 296 B per metric) |
| SensitiveDataMasker (SQL + URL query) | **1.93 µs** | 0.08 µs | **2,144 B** | Masks SQL string literals + URL `token` query parameter via compiled regexes |
| InMemory Batch Store (100 traces) | **10.60 µs** | 0.06 µs | **4,800 B** | ~106 ns/trace in-memory ring buffer write |
| SQLite WAL Batch Store (100 traces) | **1.51 ms** | 0.07 ms | **489.77 KB** | Single prepared transactional commit (~15.1 µs/trace, WAL mode) |
| JSONL Batch Store (100 traces) | **5.04 ms** | 0.57 ms | **467.52 KB** | Append-only source-generated JSONL flush with lock + rotation check (~50.4 µs/trace) |
| InMemory Paginated Query (1,000 traces) | **34.51 µs** | 4.30 µs | **53.72 KB** | Filter + sort + page over 1,000 snapshots |
| SQLite Indexed Paginated Query (1,000 traces) | **1.05 ms** | 0.03 ms | **91.25 KB** | Indexed `ORDER BY DurationMs DESC LIMIT 25` over 1,000 rows |

## Key Takeaways

1. **Zero-Allocation Disabled & Sampled-Out Paths**: When tracing is disabled (`0.56 ns / 0 B`) or a root operation is sampled out (`3.94 ns / 0 B`), RuntimeLens adds virtually zero runtime or GC pressure.
2. **Non-Blocking Hot Path**: Even with full tracing, memory/GC deltas, W3C Activity correlation, and tag masking enabled, a span finishes in ~4 µs because persistence (SQLite/JSONL) runs asynchronously in batched background flushes.
3. **Batch Amortization**: Writing 100 traces to SQLite WAL takes `1.51 ms` total (~15 µs/trace), outperforming JSONL disk writes (`5.04 ms` / ~50 µs/trace) while providing indexed querying (`1.05 ms` over 1,000 traces).

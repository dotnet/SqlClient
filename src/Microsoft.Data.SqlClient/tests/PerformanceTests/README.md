# SqlClient performance tests

## Async-health diagnoser

The `[AsyncHealthDiagnoser]` suite attribute attaches the diagnoser. It observes startup/warmup
and the extra diagnostic iteration, not normal timing. Startup includes fixture setup; the extra
iteration excludes it.
Raw scheduling and operation evidence lives under `BenchmarkDotNet.Artifacts/async-health`;
short, censored or failed windows are not sufficient evidence of health.
Schema-3 summaries contain dispatch and first-worker queue p99s, both thread peaks, and completeness
fields. Additional latency statistics can be derived from raw observations. Schema 2 remains readable.

The compact report shows dispatch p99 and both thread peaks with baseline deltas and an expandable
legend. First-worker queue p99 and phase coverage remain in the raw JSON.
Its current dispatch-p99 indicator is green below 1ms, yellow from 1-10ms inclusive, and red
above 10ms; missing values are unknown. This does not replace sampling qualifications or
ordinary performance regression policy.

Use separate process configurations to compare pool versions; the switch is cached.
For native/interactive profiling, select a suite without `[AsyncHealthDiagnoser]`.
The [pipeline protocol](../../../../eng/pipelines/perf/async-health.md) documents lifecycle
boundaries, BDN preview/JIT preparation, network ownership/cleanup, reporting and limitations.

## OpenAsyncBurst workload

`OpenAsyncBurst` runs 64 open/query/close workers across `Empty`, `Warm`, `Oversubscribed` (16 slots)
and `NonPooled`. The default runner config enables it. Existing configs that omit or disable
`OpenAsyncBurstRunnerConfig` do not run it. Open/close-only bursts are excluded: tight synchronous
checkout loops can saturate the ThreadPool on their own.

The standard runner config must specify `"RunStrategy": "Monitoring"`, one launch, one warmup,
one invocation per iteration, and a positive timing iteration count. The template uses `PerCase`,
three timing iterations, a ten-minute case timeout, and `AdditionalRttMilliseconds: 100`.
The harness applies the configured delay on Linux only; set it to `0` or omit it to disable
shaping. Each case sets the worker minimum to 16 and restores it afterward.
Warm setup holds 64 connections (16 for Oversubscribed) before returning them; Empty clears
only its own pool.

`Empty` runs a single cold wave of 64 workers, each doing one operation. The other cases use
16 waves of 64 workers, with 20/5/1 operations per worker for Warm/Oversubscribed/NonPooled.
Each workload declares its own `[Benchmark(OperationsPerInvoke = ...)]` count for normalization.
Remove `SamplingProfile` from existing configs and increase `TimeoutMinutes` to `10` if needed.

For a focused Linux run, disable unrelated runners and select `useConnectionPoolV2=true` at queue
time. On a 16-CPU Linux host at 100 ms RTT, the steady diagnostic windows took roughly 33 seconds for
Warm and Oversubscribed and 53 seconds for NonPooled with both drivers. This is not a guarantee
for other hosts; check sampling evidence. Sustained non-pooled work can exhaust TCP source ports.

## Command and reader benchmarks

The command/parser coverage lives in the existing benchmark units. Select a unit with
`PERF_BENCHMARK`; the performance pipeline continues to discover enabled units through
`PERF_LIST_BENCHMARKS`. There are no separate command-execution or smoke-test runners.

| Unit | Coverage |
| --- | --- |
| `SqlCommand` | ExecuteNonQuery, ExecuteScalar, ExecuteReader, and ExecuteXmlReader, sync and async; stable one-row UPDATE/SELECT/XML workloads; SQL text, parameterized SQL, and stored-procedure RPCs |
| `DataTypeReader` | Every individual type from `datatypes.json`, plus mixed 16/64-column rows; drain baseline, typed getters, and GetValues, sync and async; Default and SequentialAccess |
| `LargeDataRead` | Binary and Unicode text; full-value materialization, GetBytes/GetChars, and sync/async GetStream/GetTextReader; Default and SequentialAccess; 8 KiB and 1 MiB streaming buffers |
| `AlwaysEncryptedDataTypeReader` | Encryptable individual types; drain baseline, typed getters, and GetValues, sync and async; Default behavior |
| `AlwaysEncryptedLargeDataRead` | Binary materialization, sync and async; Default behavior |

**Every unit above automatically runs with MARS off and on.** The shared base declares
`[Params(false, true)]` and overrides the connection string accordingly. No MARS flag or second
manual run is needed. These cases measure MARS overhead with one active command; they do not
measure concurrent readers. Unsupported sequential/streaming modes are excluded from encrypted
variants, and mixed-row fixtures are plaintext only.

The mixed-row fixture repeats 16 types: bit, tinyint, smallint, int, bigint, decimal, real, float,
datetime2, datetimeoffset, time, uniqueidentifier, varchar, nvarchar, binary, and varbinary.
Every fourth row contains NULLs. Typed reads check for NULL and consume fields in ordinal order.
Async typed reads use synchronous getters after ReadAsync. Large-value async materialization uses
GetFieldValueAsync; async streaming uses ReadAsync on the stream or text reader.
Row counts, row shapes, and large-value byte sizes are parameters in the exported reports.
Typed accessors are resolved from actual CLR metadata during setup, including `float(n)` precision.
Chunked getters (`GetBytes`/`GetChars`) are synchronous APIs, not simulated async reads.

SequentialAccess is a command behavior; streaming is an accessor choice. They are independent
dimensions: streaming with Default can still buffer inside the driver. Text sizes and streaming
buffer sizes are expressed in UTF-16 bytes, so a text buffer has half as many characters as bytes.
The existing GetBytes-named method uses GetChars for text, and GetStream-named methods use
GetTextReader for text; the Kind parameter identifies which path was measured.

## Measurement boundary

Global setup opens a dedicated physical connection, populates fixtures, creates reusable commands,
and allocates reusable buffers. Plaintext large values are generated and stored server-side, with
DATALENGTH checked before timing. Encrypted values are generated client-side during setup.
Global cleanup drops tables, disposes encryption fixtures and commands, and closes the connection.
Setup failures also clean up acquired resources. Mixed-row and command fixtures use session-local
temporary tables/procedures; individual-type and large-data fixtures use unique table names.
The command fixture checks all eight API paths outside timing. Reader cleanup checks observed
row/value or byte counts, also outside timing, so a truncated transfer is not a successful case.

Timed invocations execute an existing command and fully consume its result. Per-execution readers
and streams are disposed within the invocation. Full-value allocations and accessor costs are
intentionally measured. NonQuery updates the same row to the same value, avoiding growing fixtures
or per-invocation reset work. No connection open/close, command construction, buffer allocation,
or fixture population is timed.

These are end-to-end SQL benchmarks: server execution, network transfer, XML parsing, and accessor
costs contribute to timings. Use the same server, transport, runtime, and configuration for
comparisons. Warmup warms fixtures and code; these are not cold-connection benchmarks.

**Baseline boundary:** the existing runner names are retained, but their measurements changed.
Commands/buffers formerly allocated in benchmark bodies now live in setup; DataTypeReader adds
materialization alongside its drain baseline; SqlCommand now uses focused one-row workloads.
Compare baseline and candidate drivers using the same updated benchmark sources. Historical
results from the old implementations are not directly comparable. No parser or driver API code
is changed by this suite consolidation. The source-baseline pipeline builds each ref's own harness,
so changes to a workload can affect timing comparisons as well as changes to the driver.

## Running and configuration

Package baselines can be built with `-p:ReferenceType=Package -p:MdsPackageVersion=6.1.7`.
TestCommon uses the baseline package's public reference assemblies and excludes helpers that
access current driver switch internals. Normal project and current-package test builds retain
those helpers and their implementation-assembly reference.

Build in Release and run from the output directory so `datatypes.json` can be found:

```powershell
dotnet build .\src\Microsoft.Data.SqlClient\tests\PerformanceTests\Microsoft.Data.SqlClient.PerformanceTests.csproj -c Release -f net10.0
Set-Location .\src\Microsoft.Data.SqlClient\tests\PerformanceTests\bin\Release\net10.0
$env:RUNNER_CONFIG = (Resolve-Path .\runnerconfig.jsonc).Path
$env:PERF_BENCHMARK = 'DataTypeReader'
dotnet .\PerformanceTests.dll
```

Set ConnectionString to an existing test database. The account needs permission to create/drop
test tables and, for encrypted variants, column encryption/master keys. Encrypted fixtures also
use the existing certificate-store infrastructure. All five runners disable pooling so connection
and fixture lifetime match; other connection settings and the harness's AppContext switches remain
in effect.

The existing `SqlCommandRunnerConfig`, `DataTypeReaderRunnerConfig`, `LargeDataReadRunnerConfig`,
and corresponding AlwaysEncrypted entries remain the configuration points. Their shared defaults
are one launch, 20 iterations, one invocation, one warmup, 10,000 rows, and a 1,800-second SQL
command timeout. Only Enabled and desired overrides are needed, for example:

```json
"DataTypeReaderRunnerConfig": { "Enabled": true, "RowCount": 1000 }
```

Plaintext large-data defaults use five iterations, Monitoring, and a 120-minute case timeout,
including when a private configuration specifies only Enabled. RowCount does not apply to LOB
or command-entry-point fixtures.

Repetitions are controlled by LaunchCount/WarmupCount/IterationCount/InvocationCount. The fast
SqlCommand benchmarks additionally batch 512 sequential command executions per invocation to
reach BenchmarkDotNet's recommended iteration duration. OperationsPerInvoke normalizes reported
timings and allocations to one command execution. The checked-in large-data entries use
Monitoring and a longer TimeoutMinutes
for slow transfers. CommandTimeoutSeconds controls workload/setup commands and row bulk-copy
population; existing encryption-key fixture helpers retain their own timeouts. TimeoutMinutes
controls the entire BenchmarkDotNet case. Invalid configurations and failed benchmark cases
produce failures rather than silently changing the workload or reporting a successful empty run.

**Plaintext large-data defaults include 1/5/10/20 MiB and 128 MiB (134,217,728 bytes).**
The 128 MiB value runs by default across materialization, chunked getters, and streaming, for
binary and Unicode text under both command behaviors and both MARS settings. Encrypted defaults
retain 1/5/10/20 MiB. To select sizes, override `PayloadSizesBytes` in the existing large-data job:

```json
"LargeDataReadRunnerConfig": {
    "Enabled": true,
    "PayloadSizesBytes": [1048576, 134217728],
    "IterationCount": 5,
    "RunStrategy": "Monitoring",
    "TimeoutMinutes": 120
}
```

Sizes must be distinct, positive, even byte counts up to 1 GiB. An explicit `[1073741824]` override
can still exercise a 1 GiB column. Materialization and Default buffering need memory proportional
to the payload, with additional copies possible; generating/storing fixtures also needs server
memory and database space. Streaming with Default can still buffer the full value inside SqlClient.
Each plaintext size expands to 64 cases, plus warmup and diagnostic executions. These diagnostic
executions also transfer data. Use the same size list for baseline and candidate runs.

Default-mode binary chunk/stream access can be particularly expensive: the current buffered
`GetBytes` path obtains `GetSqlBinary(...).Value` for each chunk, which copies the complete value.
Small buffers therefore expose repeated full-value copying, not just network throughput. These
cases intentionally remain in the suite to make such regressions/improvements visible.

The harness supports BenchmarkDotNet selection and information arguments, including `--filter`,
`--list`, `--info`, and `--help`. Execution jobs come from RUNNER_CONFIG; command-line job settings
do not override the validated configuration. Failed units retain a failing process exit code,
but later selected units still run. For a focused run of all materialization methods and the
1 MiB chunk/stream arguments:

```powershell
$env:PERF_BENCHMARK = 'LargeDataRead'
dotnet .\PerformanceTests.dll --filter '*GetFieldValue*' '*1048576*'
```

Filters match full benchmark names, including parameters. Select payload sizes in RUNNER_CONFIG;
the example's numeric filter matches 1 MiB payloads too if they are present. Omitting `--filter`
continues to run the entire enabled unit. Filtering a subset does not remove any default cases.

## Quick execution checks

Use the ordinary harness with a private RUNNER_CONFIG copy: set IterationCount and InvocationCount
to 1, WarmupCount to 0, and RunStrategy to Monitoring. For small data use RowCount 17 and
PayloadSizesBytes [65538, 131074], which exercise partial chunks. Select a unit using the usual
PERF_BENCHMARK selector and verify that each exported case has measurements. This checks setup,
execution, cleanup, and export on the actual performance-run path. Follow with a real 128 MiB
configuration to exercise the large-payload boundary. These short-run timings are not suitable
for performance comparisons.

## MARS performance baselines

`MarsOverhead` measures checkout, command construction and a single mixed-row query together.
`SqlConnection` varies pooling and MARS. The command and reader units above already cover a
single active command, including large individual values. Use these additional units to separate
transfer size, interference between sessions and contention across connections:

| Unit | Timed operation | Comparison |
| --- | --- | --- |
| `MarsTransfer` | Read 1 x 4,096 bytes, 2,000 x 2,500 bytes or 8,192 x 4,096 bytes; separately send a 1 MiB parameter and check its server-reported length | Sync/async, MARS off/on; [#1283](https://github.com/dotnet/SqlClient/issues/1283), [#502](https://github.com/dotnet/SqlClient/issues/502) |
| `MarsSession` | Run a scalar probe with 0, 1 or 3 paused 5,000,000-byte results on the same connection | Sync/async, MARS on only; zero paused readers is the control |
| `MarsConcurrency` | Open, begin, read an empty result, commit and return to pool; 1 worker once, then 20 or 200 workers each repeating 210 times | Sync/async, MARS off/on; [#422](https://github.com/dotnet/SqlClient/issues/422) |
| `MarsConcurrency` | OpenAsync, synchronous SET TEXTSIZE inside StateChange or immediately after open, then check @@TEXTSIZE asynchronously; 20, 200 or 1,000 callers | MARS off/on; [#1992](https://github.com/dotnet/SqlClient/issues/1992) |

Transfers reuse a dedicated open connection and commands. Downloads include server-side row
generation, reader disposal and `GetBytes` into a reusable buffer after `Read` or `ReadAsync`.
Each invocation checks the row and byte counts. These are payload bytes, not wire bytes. For
payload MiB/s, divide payload bytes by 1,048,576 and by elapsed seconds. The send measures a
healthy write, not a disconnect while waiting for credit.

The session probe leaves each other reader open after its first row, then resumes and checks
the row count in cleanup. It never shares a connection across threads. The concurrency cases
instead give each outstanding operation its own connection from a pool capped at 100. A shared
start signal releases callers together; the runtime schedules them. Timings include scheduling,
pool acquisition and disposal for the **whole burst**, not individual request percentiles.
Warmup exercises the pool; without warmup, initial physical opens are included.

### Collecting comparable results

The new units are opt-in: interleaved comparisons select units from the candidate and an older
source baseline cannot run an unknown selector. Use the same benchmark sources on both sides.
Copy the three `Mars*RunnerConfig` entries for the new units from `runnerconfig.default.jsonc`
to the private `RUNNER_CONFIG` and set `Enabled` to `true` for the units being run. Existing
private files are not regenerated by a build. No permanent database objects are needed.

From the Release output directory with `RUNNER_CONFIG` set as above:

```powershell
$env:PERF_BENCHMARK = 'MarsTransfer'
dotnet .\PerformanceTests.dll
$env:PERF_BENCHMARK = 'MarsSession'
dotnet .\PerformanceTests.dll

# Dedicated test server only. Start below pool capacity before attempting saturation.
$env:PERF_BENCHMARK = 'MarsConcurrency'
dotnet .\PerformanceTests.dll --filter '*workers: 20,*'
dotnet .\PerformanceTests.dll
```

Use a dedicated Linux TCP client and record the driver SHA, .NET and SQL Server versions,
CPU limits, actual RTT, TLS, negotiated packet size and pool/parser settings. Compare a local
path with a controlled higher-latency path (about 11 ms RTT and 8,192-byte packets for #1283).
The harness does not introduce latency. Run `UseOptimizedAsyncBehaviour` false and true in
separate processes, holding `UseConnectionPoolV2` fixed. For comparison on Windows, repeat
with `UseManagedSniOnWindows` true and false. Do not equate Windows loopback with Linux.

Keep the full JSON reports from `BenchmarkDotNet.Artifacts` for repeated runs. Compare matched
cases for latency, allocations, completed work items and lock contention. Use one invocation per
iteration and enough independent samples for tail latency; the short defaults are not p99
evidence. Record timeouts and failed runs separately, never as completed work. Use an external
process deadline for starvation experiments. These workloads do not establish ACK timing or
lock causality and do not replace cancellation, disconnect, teardown or soak tests.

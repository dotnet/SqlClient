# Sequential Unicode Decoding Regression

See [BUILDGUIDE.md](BUILDGUIDE.md) for this release's SDK, build, and SQL Server test setup.

`SqlUnicodeEncodingTests` checks raw UTF-16LE code-unit preservation, partial consumption,
offsets, zero-capacity conversions, and unchanged input bytes. Run it without a database:

```powershell
dotnet test src\Microsoft.Data.SqlClient\tests\UnitTests\Microsoft.Data.SqlClient.UnitTests.csproj --framework net8.0 --filter "FullyQualifiedName~SqlUnicodeEncodingTests" --blame-hang-timeout 10m
```

Repeat with `--framework net9.0` and, on Windows, `--framework net462` to cover this
release's test targets. The .NET and .NET Framework projects link the same decoder source.

With SQL Server test configuration in place, run the Unicode round-trip regression:

```powershell
dotnet test src\Microsoft.Data.SqlClient\tests\ManualTests\Microsoft.Data.SqlClient.ManualTesting.Tests.csproj --framework net8.0 -p:TestSet=3 --filter "FullyQualifiedName~UnicodeParameterAndReaderRoundTrip_PreservesWorldwideText" --blame-hang-timeout 10m
```

The integration test covers buffered and streamed parameters, synchronous and asynchronous
readers, single-character and mixed-size reads, destination offsets, zero-length reads, and
EOF over packet-spanning `nvarchar(max)` text. It uses a connection-scoped temporary table
and skips when connection strings are not configured. Confirm the selected cases actually
execute; skipped tests do not validate the round trip.

SQL Server may run remotely; verifying the big-endian decoder path requires running the test
client on a real big-endian runtime (for example, s390x). Passing on x64 verifies only the
little-endian path.

## Managed networking scheduler regressions

`SsrpClientTests` verifies parallel SQL Browser requests on a single-worker scheduler,
including response and silent-peer timeout cases. `SniHandleTests` verifies synchronous-wait
and asynchronous TLS authentication cancellation without capturing the caller's scheduler.
Both use the nonparallel `SimulatedServerTestCollection` to avoid unrelated blocking work
competing for socket completion workers.

```console
dotnet test src/Microsoft.Data.SqlClient/tests/UnitTests/Microsoft.Data.SqlClient.UnitTests.csproj --framework net8.0 --filter "(FullyQualifiedName~SsrpClientTests|FullyQualifiedName~SniHandleTests)&category!=failing" --blame-hang-timeout 1m
```

`[PlatformSpecific]` adds `category=failing` on unsupported platforms instead of automatically
skipping tests. Explicit `Filter` or `--filter` expressions replace the default exclusions.
Use `category=flaky&category!=failing` for quarantine runs: selecting only `flaky` also selects
tests with both traits. The legacy Windows and Unix pipeline steps preserve this exclusion.

# Legacy Value Length Regression

`SqlDataReaderTests` covers legacy `image`, `text`, and `ntext` materialization with null, empty,
packet-boundary, and large multipacket values, including asynchronous reads, sequential streaming,
and cleanup after a pre-cancelled read. Malformed negative legacy value lengths are rejected as
corrupted TDS data in both synchronous and asynchronous reader paths, while zero-length values
remain valid. `TdsParserStateObjectTests` checks the same rejection in the non-PLP string helper.
These tests use a simulated server and need no SQL Server:

```powershell
dotnet test src\Microsoft.Data.SqlClient\tests\UnitTests\Microsoft.Data.SqlClient.UnitTests.csproj --framework net8.0 --filter "FullyQualifiedName~UnitTests.SqlDataReaderTests|FullyQualifiedName~UnitTests.TdsParserStateObjectTests" --blame-hang-timeout 10m
```

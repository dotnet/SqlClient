// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;

namespace Microsoft.Data.SqlClient.PerformanceTests;

/// <summary>
/// Compares downloads and uploads separately, excluding login and checkout. Fixed-width
/// rows avoid confounding the cost of MARS with a single large-value read (#1283 and #502).
/// </summary>
public class MarsTransferRunner : CommandRunnerBase
{
    /// <summary>
    /// Generates up to 10,000 fixed-width rows without depending on catalog size or permissions.
    /// The payload fits in a non-MAX column even for the 32 MiB transfer.
    /// </summary>
    internal const string ReadSql = """
        WITH digits(n) AS (SELECT n FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) d(n))
        SELECT TOP (@rows) CONVERT(varbinary(4096), REPLICATE('x', @width))
        FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits d
        """;

    /// <summary>One MiB exceeds the send window even at the largest TDS packet size.</summary>
    private const int SendBytes = 1_048_576;

    /// <summary>Reuses the largest row buffer across reads.</summary>
    private readonly byte[] _buffer = new byte[4096];

    /// <summary>Reusable multi-row SELECT.</summary>
    private SqlCommand _read;

    /// <summary>Reusable upload with a scalar response to avoid timing a large download.</summary>
    private SqlCommand _send;

    /// <inheritdoc/>
    protected override CommandRunnerJob Settings => s_config.Benchmarks.MarsTransferRunnerConfig;

    /// <inheritdoc/>
    protected override void SetupCommands()
    {
        _read = CreateCommand(ReadSql);
        _read.Parameters.Add("@rows", SqlDbType.Int);
        _read.Parameters.Add("@width", SqlDbType.Int);
        _send = CreateCommand("SELECT DATALENGTH(@payload)");
        _send.Parameters.Add("@payload", SqlDbType.VarBinary, -1).Value = new byte[SendBytes];
    }

    /// <summary>Compares a small control, the reported SELECT and a 32 MiB read.</summary>
    [Benchmark]
    [Arguments(1, 4096)]
    [Arguments(2000, 2500)]
    [Arguments(8192, 4096)]
    public void ReadRows(int rows, int rowBytes)
    {
        _read.Parameters[0].Value = rows;
        _read.Parameters[1].Value = rowBytes;
        using SqlDataReader reader = _read.ExecuteReader();
        int count = 0;
        long bytes = 0;
        while (reader.Read())
        {
            bytes += reader.GetBytes(0, 0, _buffer, 0, _buffer.Length);
            count++;
        }
        VerifyRead(rows, rowBytes, count, bytes);
    }

    /// <summary>Measures the same transfers through the asynchronous reader path.</summary>
    [Benchmark]
    [Arguments(1, 4096)]
    [Arguments(2000, 2500)]
    [Arguments(8192, 4096)]
    public async Task ReadRowsAsync(int rows, int rowBytes)
    {
        _read.Parameters[0].Value = rows;
        _read.Parameters[1].Value = rowBytes;
        await using SqlDataReader reader = await _read.ExecuteReaderAsync().ConfigureAwait(false);
        int count = 0;
        long bytes = 0;
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            bytes += reader.GetBytes(0, 0, _buffer, 0, _buffer.Length);
            count++;
        }
        VerifyRead(rows, rowBytes, count, bytes);
    }

    /// <summary>Rejects early EOF or truncated payloads instead of reporting a speedup.</summary>
    private static void VerifyRead(int rows, int rowBytes, int count, long bytes)
    {
        if (count != rows || bytes != (long)rows * rowBytes)
        {
            throw new InvalidOperationException($"Received {count} rows and {bytes} bytes.");
        }
    }

    /// <summary>Measures a healthy multi-packet send while the server grants credit.</summary>
    [Benchmark]
    public void SendOneMiB() => VerifySend(_send.ExecuteScalar());

    /// <summary>Measures asynchronous queueing and completion of the same upload.</summary>
    [Benchmark]
    public async Task SendOneMiBAsync() =>
        VerifySend(await _send.ExecuteScalarAsync().ConfigureAwait(false));

    /// <summary>Checks the server-observed byte count for the varbinary(max) parameter.</summary>
    private static void VerifySend(object result)
    {
        if (result is not long bytes || bytes != SendBytes)
        {
            throw new InvalidOperationException($"Expected {SendBytes} bytes, received {result}.");
        }
    }
}

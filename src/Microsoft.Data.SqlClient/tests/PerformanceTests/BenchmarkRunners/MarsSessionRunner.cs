// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;

namespace Microsoft.Data.SqlClient.PerformanceTests;

/// <summary>
/// Measures whether a small command makes progress while other sessions have unread data.
/// Calls are interleaved, never issued from concurrent threads on one SqlConnection.
/// </summary>
public class MarsSessionRunner : BaseRunner
{
    /// <summary>Keep approximately 5 MB outstanding per paused reader, as in #1283.</summary>
    private const int Rows = 2000;

    /// <summary>Readers remain open between probes; each owns a separate logical session.</summary>
    private readonly List<SqlDataReader> _readers = new();

    /// <summary>One dedicated physical connection shared by the probe and paused readers.</summary>
    private SqlConnection _connection;

    /// <summary>Reusable command timed separately from the large reads.</summary>
    private SqlCommand _probe;

    /// <summary>Zero provides the same MARS-enabled probe without competing sessions.</summary>
    [Params(0, 1, 3)]
    public int PausedReaders { get; set; }

    /// <summary>Start each result and stop consuming it before the timed commands run.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var builder = new SqlConnectionStringBuilder(s_config.ConnectionString)
        {
            MultipleActiveResultSets = true,
            Pooling = false
        };
        _connection = new SqlConnection(builder.ConnectionString);
        int timeout = s_config.Benchmarks.MarsSessionRunnerConfig.CommandTimeoutSeconds;
        bool ready = false;
        try
        {
            _connection.Open();
            _probe = new SqlCommand("SELECT 42", _connection) { CommandTimeout = timeout };
            for (int i = 0; i < PausedReaders; i++)
            {
                using var command = new SqlCommand(MarsTransferRunner.ReadSql, _connection)
                {
                    CommandTimeout = timeout
                };
                command.Parameters.Add("@rows", SqlDbType.Int).Value = Rows;
                command.Parameters.Add("@width", SqlDbType.Int).Value = 2500;
                SqlDataReader reader = command.ExecuteReader();
                _readers.Add(reader);
                if (!reader.Read())
                {
                    throw new InvalidOperationException("Cannot pause an empty reader.");
                }
            }
            ready = true;
        }
        finally
        {
            if (!ready)
            {
                DisposeSessions();
            }
        }
    }

    /// <summary>Measures synchronous probe latency, excluding reader startup and drain.</summary>
    [Benchmark]
    public void Probe() => VerifyProbe(_probe.ExecuteScalar());

    /// <summary>Measures asynchronous probe latency under the same backpressure.</summary>
    [Benchmark]
    public async Task ProbeAsync() =>
        VerifyProbe(await _probe.ExecuteScalarAsync().ConfigureAwait(false));

    /// <summary>Checks that the small result reached the intended session.</summary>
    private static void VerifyProbe(object result)
    {
        if (result is not 42)
        {
            throw new InvalidOperationException($"Unexpected probe result: {result}.");
        }
    }

    /// <summary>Verify that every paused result can resume and drain after the probes.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        try
        {
            foreach (SqlDataReader reader in _readers)
            {
                int count = 1;
                while (reader.Read())
                {
                    count++;
                }
                if (count != Rows)
                {
                    throw new InvalidOperationException($"Resumed reader returned {count} rows.");
                }
            }
        }
        finally
        {
            DisposeSessions();
        }
    }

    /// <summary>Release the physical connection even if a reader fails to close.</summary>
    private void DisposeSessions()
    {
        try
        {
            foreach (SqlDataReader reader in _readers)
            {
                reader.Dispose();
            }
        }
        finally
        {
            _readers.Clear();
            _probe?.Dispose();
            _connection?.Dispose();
        }
    }
}

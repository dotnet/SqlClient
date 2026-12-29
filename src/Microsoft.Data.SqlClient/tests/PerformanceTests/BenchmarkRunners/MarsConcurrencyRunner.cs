// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;

namespace Microsoft.Data.SqlClient.PerformanceTests;

/// <summary>
/// Measures whole bursts of pooled operations, not parallel use of one connection. The high
/// fan-out cases deliberately exceed the 100-connection pool in the customer reports.
/// </summary>
public class MarsConcurrencyRunner : BaseRunner
{
    /// <summary>Return metadata but no rows to exclude bulk transfer costs.</summary>
    private const string EmptyQuery = "SELECT 1 WHERE 1 = 0";

    /// <summary>Use an uncommon value so a missed StateChange callback is detectable.</summary>
    private const int TextSize = 12345;

    /// <summary>Separate pool for each MARS setting, cleared between benchmark cases.</summary>
    private string _connectionString;

    /// <summary>SQL timeout in seconds, independent of the pool wait timeout.</summary>
    private int _timeout;

    /// <summary>Run identical bursts with and without the MARS transport.</summary>
    [Params(false, true)]
    public bool Mars { get; set; }

    /// <summary>Use a separate pool without changing ThreadPool settings.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _connectionString = new SqlConnectionStringBuilder(s_config.ConnectionString)
        {
            ApplicationName = nameof(MarsConcurrencyRunner),
            MultipleActiveResultSets = Mars,
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 100
        }.ConnectionString;
        _timeout = s_config.Benchmarks.MarsConcurrencyRunnerConfig.CommandTimeoutSeconds;
    }

    /// <summary>Retire only this case's connections after warmup and measured bursts.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        using var connection = new SqlConnection(_connectionString);
        SqlConnection.ClearPool(connection);
    }

    /// <summary>Replays #422's synchronous transaction loop on ThreadPool workers.</summary>
    [Benchmark]
    [Arguments(1, 1)]
    [Arguments(20, 210)]
    [Arguments(200, 210)]
    public Task Transactions(int workers, int transactionsPerWorker) =>
        RunBurst(workers, async start =>
        {
            await start.ConfigureAwait(false);
            for (int i = 0; i < transactionsPerWorker; i++)
            {
                using var connection = new SqlConnection(_connectionString);
                connection.Open();
                using SqlTransaction transaction = connection.BeginTransaction();
                using var command = new SqlCommand(EmptyQuery, connection, transaction)
                {
                    CommandTimeout = _timeout
                };
                using (SqlDataReader reader = command.ExecuteReader())
                {
                    VerifyEmpty(reader.Read());
                }
                transaction.Commit();
            }
        });

    /// <summary>Uses the async APIs for the same open/read/commit/return cycle.</summary>
    [Benchmark]
    [Arguments(1, 1)]
    [Arguments(20, 210)]
    [Arguments(200, 210)]
    public Task TransactionsAsync(int workers, int transactionsPerWorker) =>
        RunBurst(workers, async start =>
        {
            await start.ConfigureAwait(false);
            for (int i = 0; i < transactionsPerWorker; i++)
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await using var transaction =
                    (SqlTransaction)await connection.BeginTransactionAsync().ConfigureAwait(false);
                await using var command = new SqlCommand(EmptyQuery, connection, transaction)
                {
                    CommandTimeout = _timeout
                };
                await using (SqlDataReader reader =
                    await command.ExecuteReaderAsync().ConfigureAwait(false))
                {
                    VerifyEmpty(await reader.ReadAsync().ConfigureAwait(false));
                }
                await transaction.CommitAsync().ConfigureAwait(false);
            }
        });

    /// <summary>Exercises synchronous SQL inside the OpenAsync state transition (#1992).</summary>
    [Benchmark]
    [Arguments(20)]
    [Arguments(200)]
    [Arguments(1000)]
    public Task StateChangeAsync(int workers) =>
        RunBurst(workers, async start =>
        {
            await start.ConfigureAwait(false);
            await using var connection = new SqlConnection(_connectionString);
            connection.StateChange += OnStateChange;
            await connection.OpenAsync().ConfigureAwait(false);
            await VerifyTextSizeAsync(connection).ConfigureAwait(false);
        });

    /// <summary>Controls for the same SQL executed immediately after OpenAsync returns.</summary>
    [Benchmark]
    [Arguments(20)]
    [Arguments(200)]
    [Arguments(1000)]
    public Task AfterOpenAsync(int workers) =>
        RunBurst(workers, async start =>
        {
            await start.ConfigureAwait(false);
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            SetTextSize(connection);
            await VerifyTextSizeAsync(connection).ConfigureAwait(false);
        });

    /// <summary>Start all callers together even when OpenAsync completes inline.</summary>
    /// <param name="workers">Number of callers, not the number of physical connections.</param>
    /// <param name="run">One worker that awaits the shared start signal before opening.</param>
    /// <returns>Completion of the whole burst, including any worker failures.</returns>
    private static Task RunBurst(int workers, Func<Task, Task> run)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new Task[workers];
        for (int i = 0; i < workers; i++)
        {
            tasks[i] = run(start.Task);
        }
        start.SetResult();
        return Task.WhenAll(tasks);
    }

    /// <summary>Reject unexpected results before committing the transaction.</summary>
    private static void VerifyEmpty(bool hasRow)
    {
        if (hasRow)
        {
            throw new InvalidOperationException("Expected an empty result.");
        }
    }

    /// <summary>Only initialize the session on the transition to open, not on close.</summary>
    private void OnStateChange(object sender, StateChangeEventArgs args)
    {
        if (args.CurrentState == ConnectionState.Open)
        {
            SetTextSize((SqlConnection)sender);
        }
    }

    /// <summary>Keep initialization synchronous to isolate its placement.</summary>
    private void SetTextSize(SqlConnection connection)
    {
        using var command = new SqlCommand($"SET TEXTSIZE {TextSize}", connection)
        {
            CommandTimeout = _timeout
        };
        command.ExecuteNonQuery();
    }

    /// <summary>Check the setting in a second command on the same pooled connection.</summary>
    private async Task VerifyTextSizeAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand("SELECT @@TEXTSIZE", connection)
        {
            CommandTimeout = _timeout
        };
        if (await command.ExecuteScalarAsync().ConfigureAwait(false) is not TextSize)
        {
            throw new InvalidOperationException("Session initialization did not take effect.");
        }
    }
}

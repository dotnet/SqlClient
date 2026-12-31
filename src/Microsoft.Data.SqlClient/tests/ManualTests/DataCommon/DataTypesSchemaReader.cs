// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests;

/// <summary>
/// Reads DataTypes while other CI jobs can create or drop table types in the same database.
/// Each call builds a fresh table, so a deadlock during the sys.types scan leaves no partial
/// results to reuse. Only the standalone read is safe to repeat, not a caller's transaction.
/// </summary>
/// <remarks>
/// Retries alone were not enough: CI showed all attempts losing to the same competing DDL.
/// The read therefore raises its session deadlock priority, so SQL Server chooses the
/// competing default-priority work as the victim, and restores the default afterwards.
/// </remarks>
internal static class DataTypesSchemaReader
{
    /// <summary>SQL Server error for a transaction chosen as a deadlock victim.</summary>
    private const int DeadlockVictim = 1205;

    /// <summary>Allow two retries, then surface persistent contention to the test.</summary>
    private const int MaxAttempts = 3;

    /// <summary>Prefers other sessions as deadlock victims while the schema is read.</summary>
    private const string RaiseDeadlockPriority = "SET DEADLOCK_PRIORITY HIGH;";

    /// <summary>Restores the default priority before the connection is used again.</summary>
    private const string RestoreDeadlockPriority = "SET DEADLOCK_PRIORITY NORMAL;";

    /// <summary>Reads the schema synchronously, retrying only a deadlock victim.</summary>
    /// <param name="connection">An open connection without an active transaction.</param>
    /// <returns>The complete DataTypes collection for the negotiated connection.</returns>
    internal static DataTable Read(SqlConnection connection)
    {
        Execute(connection, RaiseDeadlockPriority);
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return connection.GetSchema(DbMetaDataCollectionNames.DataTypes);
                }
                catch (SqlException ex) when (ex.Number == DeadlockVictim && attempt < MaxAttempts)
                {
                    Thread.Sleep(GetRetryDelay(attempt));
                }
            }
        }
        finally
        {
            Execute(connection, RestoreDeadlockPriority);
        }
    }

    /// <summary>Reads the schema asynchronously, retrying only a deadlock victim.</summary>
    /// <param name="connection">An open connection without an active transaction.</param>
    /// <returns>The complete DataTypes collection for the negotiated connection.</returns>
    internal static async Task<DataTable> ReadAsync(SqlConnection connection)
    {
        await ExecuteAsync(connection, RaiseDeadlockPriority);
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await connection.GetSchemaAsync(DbMetaDataCollectionNames.DataTypes);
                }
                catch (SqlException ex) when (ex.Number == DeadlockVictim && attempt < MaxAttempts)
                {
                    await Task.Delay(GetRetryDelay(attempt));
                }
            }
        }
        finally
        {
            await ExecuteAsync(connection, RestoreDeadlockPriority);
        }
    }

    /// <summary>Runs a session-level SET statement synchronously.</summary>
    /// <param name="connection">The open connection whose session is changed.</param>
    /// <param name="statement">The SET statement to run.</param>
    private static void Execute(SqlConnection connection, string statement)
    {
        using SqlCommand command = new(statement, connection);
        command.ExecuteNonQuery();
    }

    /// <summary>Runs a session-level SET statement asynchronously.</summary>
    /// <param name="connection">The open connection whose session is changed.</param>
    /// <param name="statement">The SET statement to run.</param>
    /// <returns>A task that completes when the statement has run.</returns>
    private static async Task ExecuteAsync(SqlConnection connection, string statement)
    {
        using SqlCommand command = new(statement, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Logs the deadlock and staggers retries across jobs using the SQL Server deadlocks
    /// guide's suggested one-to-three-second pause so competing DDL can finish.
    /// </summary>
    /// <param name="attempt">The failed attempt, starting at one.</param>
    /// <returns>The delay in milliseconds before the next read.</returns>
    private static int GetRetryDelay(int attempt)
    {
        int delay = new Random(Guid.NewGuid().GetHashCode()).Next(1000, 3001);
        Console.WriteLine($"DataTypes read {attempt}/{MaxAttempts} deadlocked (1205); " +
            $"retrying in {delay} ms.");
        return delay;
    }
}

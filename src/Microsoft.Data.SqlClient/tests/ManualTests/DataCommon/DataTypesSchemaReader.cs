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
internal static class DataTypesSchemaReader
{
    /// <summary>SQL Server error for a transaction chosen as a deadlock victim.</summary>
    private const int DeadlockVictim = 1205;

    /// <summary>Allow two retries, then surface persistent contention to the test.</summary>
    private const int MaxAttempts = 3;

    /// <summary>Reads the schema synchronously, retrying only a deadlock victim.</summary>
    /// <param name="connection">An open connection without an active transaction.</param>
    /// <returns>The complete DataTypes collection for the negotiated connection.</returns>
    internal static DataTable Read(SqlConnection connection)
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

    /// <summary>Reads the schema asynchronously, retrying only a deadlock victim.</summary>
    /// <param name="connection">An open connection without an active transaction.</param>
    /// <returns>The complete DataTypes collection for the negotiated connection.</returns>
    internal static async Task<DataTable> ReadAsync(SqlConnection connection)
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

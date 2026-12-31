// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A transient system-versioned table that owns the history table created alongside it.
/// </summary>
public sealed class TemporalTable : DatabaseObject<string>
{
    /// <summary>
    /// Creates a system-versioned table and lets SQL Server create its named history table.
    /// </summary>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="prefix">The prefix for the current table name.</param>
    /// <param name="historyPrefix">The prefix for the history table name in the <c>dbo</c> schema.</param>
    /// <param name="columns">
    /// The column definitions, including the PERIOD FOR SYSTEM_TIME clause, in parentheses.
    /// </param>
    public TemporalTable(SqlConnection connection, string prefix, string historyPrefix, string columns)
        : base(
            connection,
            NameUtilities.GenerateLongName(prefix),
            (state, historyName) => CreateObject(state, historyName, columns),
            DropObject,
            extendedState: $"[dbo].{NameUtilities.GenerateLongName(historyPrefix)}")
    {
    }

    private static void CreateObject(ConstructionState state, string historyName, string columns)
    {
        using SqlCommand command = state.Connection.CreateCommand();
        command.CommandType = CommandType.Text;
        command.CommandText = $"CREATE TABLE {state.EscapedName} {columns} WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = {historyName}))";
        command.ExecuteNonQuery();
    }

    private static void DropObject(ConstructionState state, string historyName)
    {
        // NOTE: The name is passed to OBJECT_ID() as a parameter rather than being interpolated
        //   into a string literal, because it embeds Environment.UserName/MachineName (see
        //   NameUtilities.GenerateLongName) and an apostrophe in either would break the batch.
        //   The identifier in ALTER/DROP TABLE is already bracket-quoted by GenerateLongName.
        //
        // Each step can be retried after a timeout or lost connection, even if the current
        // table is already gone and only its former history table remains.
        using SqlCommand command = state.Connection.CreateCommand();
        command.CommandType = CommandType.Text;
        command.CommandText = $"""
            IF EXISTS (SELECT 1 FROM sys.tables WHERE object_id = OBJECT_ID(@currentTable, N'U') AND temporal_type = 2)
                ALTER TABLE {state.EscapedName} SET (SYSTEM_VERSIONING = OFF);

            DROP TABLE IF EXISTS {state.EscapedName};
            DROP TABLE IF EXISTS {historyName};
            """;
        command.Parameters.AddWithValue("@currentTable", state.EscapedName);
        command.ExecuteNonQuery();
    }
}

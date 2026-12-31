// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A transient table, created at the start of its scope and dropped when disposed.
/// </summary>
public sealed class Table : DatabaseObject<string>
{
    /// <summary>
    /// Initializes a new instance of the Table class using the specified SQL connection, table name prefix, and table
    /// definition.
    /// </summary>
    /// <remarks>
    /// If a table with the specified name already exists, it will be dropped automatically before
    /// creation.
    /// </remarks>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="namePrefix">The prefix for the table name. Can begin with '#' or '##' to indicate a temporary table.</param>
    /// <param name="definition">The SQL definition describing the structure of the table, including columns and data types.</param>
    /// <param name="schemaName">The raw name of an existing schema, or null to use SQL Server's default.</param>
    public Table(SqlConnection connection, string namePrefix, string definition, string? schemaName = null)
        : this(NameUtilities.GenerateLongName(namePrefix), connection, definition, schemaName)
    {
    }

    private Table(string escapedName, SqlConnection connection, string definition, string? schemaName = null)
        : base(connection, escapedName, CreateObject, DropObject, extendedState: definition, schemaName: schemaName)
    {
    }

    /// <summary>
    /// Creates a table with the exact caller-supplied, unquoted name.
    /// </summary>
    /// <param name="connection">The connection used to create and drop the table.</param>
    /// <param name="name">The unqualified table name.</param>
    /// <param name="definition">The SQL table definition.</param>
    /// <param name="schemaName">The raw name of an existing schema, or null to use SQL Server's default.</param>
    public static Table WithName(SqlConnection connection, string name, string definition, string? schemaName = null) =>
        new(NameUtilities.QuoteIdentifier(name), connection, definition, schemaName);

    /// <summary>
    /// Deletes all data from the table.
    /// </summary>
    public void DeleteData()
    {
        using SqlCommand deleteCommand = Connection.CreateCommand();
        deleteCommand.CommandType = CommandType.Text;
        deleteCommand.CommandText = $"DELETE FROM {Name}";

        deleteCommand.ExecuteNonQuery();
    }

    /// <summary>
    /// Truncates the table.
    /// </summary>
    public void Truncate()
    {
        using SqlCommand truncateCommand = Connection.CreateCommand();
        truncateCommand.CommandType = CommandType.Text;
        truncateCommand.CommandText = $"TRUNCATE TABLE {Name}";

        truncateCommand.ExecuteNonQuery();
    }

    /// <inheritdoc />
    private static void CreateObject(ConstructionState baseState, string tableDefinition)
    {
        using SqlCommand createCommand = baseState.Connection.CreateCommand();
        createCommand.CommandType = CommandType.Text;
        createCommand.CommandText = $"CREATE TABLE {baseState.EscapedName} {tableDefinition}";

        createCommand.ExecuteNonQuery();
    }

    /// <inheritdoc />
    private static void DropObject(ConstructionState baseState, string _)
    {
        // OBJECT_ID parses multipart names. Pass the quoted name as a parameter so it
        // preserves schema qualification and handles apostrophes in either identifier.
        using SqlCommand dropCommand = baseState.Connection.CreateCommand();
        dropCommand.CommandType = CommandType.Text;
        dropCommand.CommandText =
            $"IF (OBJECT_ID(@name) IS NOT NULL) " +
            $"DROP TABLE {baseState.EscapedName}";
        dropCommand.Parameters.AddWithValue("@name", baseState.EscapedName);

        dropCommand.ExecuteNonQuery();
    }
}

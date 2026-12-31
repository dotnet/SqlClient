// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A transient stored procedure, created at the start of its scope and dropped when disposed.
/// </summary>
public sealed class StoredProcedure : DatabaseObject<string>
{
    /// <summary>
    /// Initializes a new instance of the StoredProcedure class using the specified SQL connection,
    /// name and definition.
    /// </summary>
    /// <remarks>
    /// If a stored procedure with the specified name already exists, it will be dropped automatically
    /// before creation.
    /// </remarks>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="namePrefix">The stored procedure name. Can begin with '#' or '##' to indicate a temporary procedure.</param>
    /// <param name="definition">The SQL definition of the stored procedure.</param>
    public StoredProcedure(SqlConnection connection, string namePrefix, string definition)
        : this(NameUtilities.GenerateLongName(namePrefix), connection, definition)
    {
    }

    private StoredProcedure(string escapedName, SqlConnection connection, string definition)
        : base(connection, escapedName, CreateObject, DropObject, extendedState: definition)
    {
    }

    /// <summary>
    /// Creates a procedure with the exact caller-supplied, unquoted name for fixtures that share a name across databases.
    /// </summary>
    /// <param name="connection">The connection used to create and drop the procedure.</param>
    /// <param name="name">The unqualified procedure name.</param>
    /// <param name="definition">The SQL procedure definition following the procedure name.</param>
    public static StoredProcedure WithName(SqlConnection connection, string name, string definition) =>
        new(NameUtilities.QuoteIdentifier(name), connection, definition);

    private static void CreateObject(ConstructionState baseState, string sprocDefinition)
    {
        using SqlCommand createCommand = baseState.Connection.CreateCommand();
        createCommand.CommandType = CommandType.Text;
        createCommand.CommandText = $"CREATE PROCEDURE {baseState.EscapedName} {sprocDefinition}";

        createCommand.ExecuteNonQuery();
    }

    private static void DropObject(ConstructionState baseState, string _)
    {
        // Pass the quoted name to OBJECT_ID so delimiters in the identifier are preserved.
        using SqlCommand dropCommand = baseState.Connection.CreateCommand();
        dropCommand.CommandType = CommandType.Text;
        dropCommand.CommandText =
            $"IF (OBJECT_ID(@name) IS NOT NULL) " +
            $"DROP PROCEDURE {baseState.EscapedName}";
        dropCommand.Parameters.AddWithValue("@name", baseState.EscapedName);

        dropCommand.ExecuteNonQuery();
    }
}

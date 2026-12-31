// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A transient scalar user-defined function, created at the start of its scope and dropped when
/// disposed.
/// </summary>
public sealed class ScalarFunction : DatabaseObject<string>
{
    /// <summary>
    /// Initializes a new instance of the ScalarFunction class using the specified SQL connection,
    /// name prefix and definition.
    /// </summary>
    /// <remarks>
    /// If a function with the specified name already exists, it will be dropped automatically
    /// before creation.
    /// </remarks>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="namePrefix">The prefix for the function name.</param>
    /// <param name="definition">The SQL definition of the function, following the function name.</param>
    public ScalarFunction(SqlConnection connection, string namePrefix, string definition)
        : this(NameUtilities.GenerateLongName(namePrefix), connection, definition)
    {
    }

    private ScalarFunction(string escapedName, SqlConnection connection, string definition)
        : base(connection, escapedName, CreateObject, DropObject, extendedState: definition)
    {
    }

    /// <summary>
    /// Creates a function with the exact caller-supplied, unquoted name for fixtures that share a name across databases.
    /// </summary>
    /// <param name="connection">The connection used to create and drop the function.</param>
    /// <param name="name">The unqualified function name.</param>
    /// <param name="definition">The SQL function definition following the function name.</param>
    public static ScalarFunction WithName(SqlConnection connection, string name, string definition) =>
        new(NameUtilities.QuoteIdentifier(name), connection, definition);

    /// <inheritdoc/>
    private static void CreateObject(ConstructionState baseState, string funcDefinition)
    {
        using SqlCommand createCommand = baseState.Connection.CreateCommand();
        createCommand.CommandType = CommandType.Text;
        createCommand.CommandText = $"CREATE FUNCTION {baseState.EscapedName} {funcDefinition}";

        createCommand.ExecuteNonQuery();
    }

    /// <inheritdoc/>
    private static void DropObject(ConstructionState baseState, string _)
    {
        // Pass the quoted name to OBJECT_ID so delimiters in the identifier are preserved.
        using SqlCommand dropCommand = baseState.Connection.CreateCommand();
        dropCommand.CommandType = CommandType.Text;
        dropCommand.CommandText =
            $"IF (OBJECT_ID(@name) IS NOT NULL) " +
            $"DROP FUNCTION {baseState.EscapedName}";
        dropCommand.Parameters.AddWithValue("@name", baseState.EscapedName);

        dropCommand.ExecuteNonQuery();
    }
}

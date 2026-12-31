// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A transient schema, created at the start of its scope and dropped when disposed.
/// </summary>
/// <remarks>
/// A schema can only be dropped once it is empty, so any object created inside it must be
/// declared after the schema and therefore disposed before it.
/// </remarks>
public sealed class Schema : DatabaseObject
{
    /// <summary>
    /// Initializes a new instance of the Schema class using the specified SQL connection and name prefix.
    /// </summary>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="namePrefix">The prefix for the schema name.</param>
    public Schema(SqlConnection connection, string namePrefix)
        : base(connection, NameUtilities.GenerateLongName(namePrefix), CreateObject, DropObject)
    {
    }

    /// <inheritdoc/>
    private static void CreateObject(ConstructionState state)
    {
        // NOTE: CREATE SCHEMA must be the first statement in its batch, so it cannot be guarded
        //   by an IF the way the other objects are. The base class drops before creating, which
        //   covers the (vanishingly unlikely) case of a name collision.
        using SqlCommand createCommand = state.Connection.CreateCommand();
        createCommand.CommandType = CommandType.Text;
        createCommand.CommandText = $"CREATE SCHEMA {state.EscapedName}";

        createCommand.ExecuteNonQuery();
    }

    /// <inheritdoc/>
    private static void DropObject(ConstructionState state)
    {
        // NOTE: The name is passed to SCHEMA_ID() as a parameter rather than being interpolated
        //   into a string literal, because it may embed Environment.UserName/MachineName (see
        //   NameUtilities.GenerateLongName) and an apostrophe in either would break the batch.
        //   The identifier in DROP SCHEMA is already bracket-quoted.
        using SqlCommand dropCommand = state.Connection.CreateCommand();
        dropCommand.CommandType = CommandType.Text;
        dropCommand.CommandText =
            $"IF (SCHEMA_ID(@name) IS NOT NULL) " +
            $"DROP SCHEMA {state.EscapedName}";
        dropCommand.Parameters.AddWithValue("@name", state.UnescapedName);

        dropCommand.ExecuteNonQuery();
    }
}

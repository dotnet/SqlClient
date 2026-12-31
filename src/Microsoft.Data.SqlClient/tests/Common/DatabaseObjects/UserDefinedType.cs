// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A transient user-defined type, created at the start of its scope and dropped when disposed.
/// </summary>
public sealed class UserDefinedType : DatabaseObject<string>
{
    /// <summary>
    /// Initializes a new instance of the UserDefinedType class using the specified SQL connection,
    /// name and definition.
    /// </summary>
    /// <remarks>
    /// If a user-defined type with the specified name already exists, it will be dropped automatically
    /// before creation.
    /// </remarks>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="namePrefix">The type name.</param>
    /// <param name="definition">The SQL definition of the type.</param>
    public UserDefinedType(SqlConnection connection, string namePrefix, string definition)
        : base(
            connection,
            NameUtilities.GenerateLongName(namePrefix),
            CreateObject,
            DropObject,
            extendedState: definition)
    {
    }

    private static void CreateObject(ConstructionState baseState, string udtDefinition)
    {
        using SqlCommand createCommand = baseState.Connection.CreateCommand();
        createCommand.CommandType = CommandType.Text;
        createCommand.CommandText = $"CREATE TYPE [dbo].{baseState.EscapedName} AS {udtDefinition}";

        createCommand.ExecuteNonQuery();
    }

    private static void DropObject(ConstructionState baseState, string _)
    {
        // NOTE: User-defined types live in sys.types, not sys.objects, so OBJECT_ID() always
        //   returns NULL for them. Using it here silently skipped every drop and leaked the type
        //   into the (shared) test database. TYPE_ID() is the correct lookup.
        // NOTE: The name is passed to TYPE_ID() as a parameter rather than being interpolated into
        //   a string literal, because it embeds Environment.UserName/MachineName (see
        //   NameUtilities.GenerateLongName) and an apostrophe in either would break the batch.
        //   The identifier in DROP TYPE is already bracket-quoted by GenerateLongName.
        using SqlCommand dropCommand = baseState.Connection.CreateCommand();
        dropCommand.CommandType = CommandType.Text;
        dropCommand.CommandText =
            $"IF (TYPE_ID(@typeName) IS NOT NULL) " +
            $"DROP TYPE {baseState.EscapedName}";
        dropCommand.Parameters.AddWithValue("@typeName", baseState.UnescapedName);

        dropCommand.ExecuteNonQuery();
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A transient database user, created at the start of its scope and dropped when disposed.
/// </summary>
/// <remarks>
/// This class assumes that the associated server login already exists.
/// </remarks>
public sealed class DatabaseUser : DatabaseObject<string>
{
    /// <summary>
    /// Initializes a new instance of the DatabaseUser class using the specified SQL connection
    /// and associated server login.
    /// </summary>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="database">The name of the database where the user will be created.</param>
    /// <param name="login">The server login which the database user will be associated with.</param>
    public DatabaseUser(SqlConnection connection, string database, ServerLogin login)
        : base(connection, login.Name, CreateObject, DropObject, extendedState: database)
    {
    }

    private static void CreateObject(ConstructionState baseState, string databaseName)
    {
        using SqlCommand createCommand = baseState.Connection.CreateCommand();
        createCommand.CommandType = CommandType.Text;
        createCommand.CommandText = $"CREATE USER {baseState.EscapedName} FOR LOGIN {baseState.EscapedName}";

        ExecuteCommandInDatabase(createCommand, databaseName);
    }

    private static void DropObject(ConstructionState baseState, string databaseName)
    {
        // NOTE: The name is passed to USER_ID() as a parameter rather than being interpolated into
        //   a string literal, because it embeds Environment.UserName/MachineName (see
        //   NameUtilities.GenerateLongName) and an apostrophe in either would break the batch.
        //   The identifier in DROP USER is already bracket-quoted by GenerateLongName.
        using SqlCommand dropCommand = baseState.Connection.CreateCommand();
        dropCommand.CommandType = CommandType.Text;
        dropCommand.CommandText =
            $"IF USER_ID(@name) IS NOT NULL " +
            $"DROP USER {baseState.EscapedName}";

        dropCommand.Parameters.AddWithValue("@name", baseState.UnescapedName);

        ExecuteCommandInDatabase(dropCommand, databaseName);
    }

    private static void ExecuteCommandInDatabase(SqlCommand command, string databaseName)
    {
        // In some cases, we want to manage a database user in a different database to the one that the connection
        // currently has open. In such a case, we need to change the database context for the command execution
        // and then restore it afterwards.
        string? originalDatabase = databaseName == command.Connection.Database
            ? null
            : command.Connection.Database;

        try
        {
            if (originalDatabase is not null)
            {
                command.Connection.ChangeDatabase(databaseName);
            }

            command.ExecuteNonQuery();
        }
        finally
        {
            if (originalDatabase is not null)
            {
                command.Connection.ChangeDatabase(originalDatabase);
            }
        }
    }
}

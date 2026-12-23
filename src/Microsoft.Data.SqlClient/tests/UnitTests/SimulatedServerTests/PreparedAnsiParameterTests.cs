// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Reflection;
using System.Text;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.SqlServer.TDS.Servers;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests
{
    /// <summary>Verifies prepared commands reuse only ANSI declarations with sufficient encoded byte capacity.</summary>
    [Collection(SimulatedServerTestCollection.Name)]
    public class PreparedAnsiParameterTests
    {
        /// <summary>Requires preparation only when a new value exceeds the committed declaration's byte capacity.</summary>
        [Theory]
        [InlineData(4000, 'a', '\u00e9', true)]
        [InlineData(4000, '\u00e9', 'a', false)]
        [InlineData(8000, 'a', '\u00e9', false)]
        [InlineData(-1, 'a', '\u00e9', false)]
        public void PreparedParametersRequireReprepare_ValueChanges_RequiresOnlyWiderByteCapacity(
            int size, char initialCharacter, char nextCharacter, bool expectReprepare)
        {
            // Arrange
            // Start a simulated session to provide a negotiated parser and physical state.
            using TdsServer server = new();
            server.Start();
            using SqlConnection connection = new(new SqlConnectionStringBuilder
            {
                DataSource = $"localhost,{server.EndPoint.Port}",
                Encrypt = SqlConnectionEncryptOption.Optional,
                Pooling = false
            }.ConnectionString);
            connection.Open();
            TdsParser parser = connection.Parser;
            typeof(TdsParser).GetField("_defaultEncoding",
                BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(parser, Encoding.UTF8);
            object state = typeof(TdsParser).GetField("_physicalStateObj",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(parser)!;

            // Include non-ANSI and return parameters to check the full parameter collection's snapshot.
            using SqlCommand command = new("SELECT @p", connection);
            SqlParameter parameter = command.Parameters.Add("@p", SqlDbType.VarChar, size);
            parameter.Value = new string(initialCharacter, 4000);
            command.Parameters.Add("@integer", SqlDbType.Int).Value = 1;
            command.Parameters.Add("@legacy", SqlDbType.Text, 10).Value = "legacy";
            command.Parameters.Add("@return", SqlDbType.VarChar, 10).Direction =
                ParameterDirection.ReturnValue;
            command.Prepare();
            typeof(SqlCommand).GetField("_stateObj",
                BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, state);

            _SqlRPC rpc = (_SqlRPC)typeof(SqlCommand).GetMethod("BuildPrepExec",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(command,
                    new object[] { CommandBehavior.Default })!;
            object? declaration = rpc.systemParams[1].Value;
            int initialBytes = Encoding.UTF8.GetByteCount((string)parameter.Value);
            string expectedDeclaration = size == -1 ? "@p varchar(max)" :
                $"@p varchar({Math.Max(size, initialBytes)})";

            // Commit the server's returned handle before replacing the value to test capacity reuse.
            typeof(SqlCommand).GetField("_inPrepare",
                BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, true);
            TdsReturnValueToken handle = new();
            handle.Value.Int32 = 123;
            command.OnReturnValue(handle, (TdsParserStateObject)state);
            parameter.Value = new string(nextCharacter, 4000);

            // Act
            bool requiresReprepare = (bool)typeof(SqlCommand)
                .GetMethod("PreparedParametersRequireReprepare",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(command, null)!;

            // Assert
            Assert.Contains(expectedDeclaration, Assert.IsType<string>(declaration));
            Assert.Equal(expectReprepare, requiresReprepare);
            Assert.Equal(size, parameter.Size);
            Assert.Null(typeof(SqlCommand).GetField("_pendingParameterByteCapacities",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(command));
        }

        /// <summary>A command without a committed snapshot cannot reuse a prepared declaration.</summary>
        [Fact]
        public void PreparedParametersRequireReprepare_MissingSnapshot_RequiresFreshPreparation()
        {
            // Arrange
            using SqlCommand command = new();
            command.Parameters.Add("@p", SqlDbType.VarChar, 8000).Value = "value";

            // Act
            bool requiresReprepare = (bool)typeof(SqlCommand)
                .GetMethod("PreparedParametersRequireReprepare",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(command, null)!;

            // Assert
            Assert.True(requiresReprepare);
        }

        /// <summary>A snapshot for a different parameter collection cannot describe the current declaration.</summary>
        [Fact]
        public void PreparedParametersRequireReprepare_ChangedSchema_RequiresFreshPreparation()
        {
            // Arrange
            using SqlCommand command = new();
            command.Parameters.Add("@p", SqlDbType.VarChar, 8000).Value = "value";
            typeof(SqlCommand).GetField("_preparedParameterByteCapacities",
                BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, Array.Empty<int>());

            // Act
            bool requiresReprepare = (bool)typeof(SqlCommand)
                .GetMethod("PreparedParametersRequireReprepare",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(command, null)!;

            // Assert
            Assert.True(requiresReprepare);
        }
    }
}

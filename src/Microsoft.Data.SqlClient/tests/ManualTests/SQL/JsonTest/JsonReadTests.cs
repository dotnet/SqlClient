// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests;

/// <summary>Checks native JSON value boundaries in rows with adjacent PLP fields.</summary>
[Trait("Set", "3")]
public sealed class JsonReadTests
{
    /// <summary>Repeats each value after null, short JSON and binary fields.</summary>
    private const string Query = """
        SELECT i, j, CAST(NULL AS json), CAST(N'[1]' AS json),
               CAST(0xABCD AS varbinary(max)), j, i+1
        FROM #docs ORDER BY i
        """;

    /// <summary>Sync reads must return only the payload, not spare buffer capacity.</summary>
    [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.IsJsonSupported))]
    [InlineData(512, CommandBehavior.Default)]
    [InlineData(512, CommandBehavior.SequentialAccess)]
    [InlineData(8000, CommandBehavior.Default)]
    [InlineData(8000, CommandBehavior.SequentialAccess)]
    public void Read_MixedJsonRows_PreservesValues(int packetSize, CommandBehavior behavior)
    {
        // Arrange
        using SqlConnection connection = CreateConnection(packetSize);
        connection.Open();
        string[] documents = InsertDocuments(connection);
        using SqlCommand command = new(Query, connection);

        // Act
        using SqlDataReader reader = command.ExecuteReader(behavior);

        // Assert
        for (int i = 0; i < documents.Length; i++)
        {
            Assert.True(reader.Read());
            Assert.Equal(i + 1, reader.GetInt32(0));
            Assert.Equal(documents[i], reader.GetString(1));
            Assert.True(reader.IsDBNull(2));
            Assert.Equal("[1]", reader.GetString(3));
            Assert.Equal(new byte[] { 0xAB, 0xCD }, reader.GetFieldValue<byte[]>(4));
            Assert.Equal(Encoding.UTF8.GetBytes(documents[i]), reader.GetFieldValue<byte[]>(5));
            Assert.Equal(i + 2, reader.GetInt32(6));
        }
        Assert.False(reader.Read());
    }

    /// <summary>
    /// Both replay and continuation must preserve the prefix and multibyte suffix across packets.
    /// </summary>
    [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.IsJsonSupported))]
    [InlineData(512, CommandBehavior.Default, true)]
    [InlineData(512, CommandBehavior.Default, false)]
    [InlineData(512, CommandBehavior.SequentialAccess, true)]
    [InlineData(512, CommandBehavior.SequentialAccess, false)]
    [InlineData(8000, CommandBehavior.Default, true)]
    [InlineData(8000, CommandBehavior.Default, false)]
    [InlineData(8000, CommandBehavior.SequentialAccess, true)]
    [InlineData(8000, CommandBehavior.SequentialAccess, false)]
    public async Task ReadAsync_MixedJsonRows_PreservesValues(
        int packetSize, CommandBehavior behavior, bool compatibility)
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new()
        {
            UseCompatibilityProcessSni = compatibility,
            UseCompatibilityAsyncBehaviour = compatibility
        };
        using SqlConnection connection = CreateConnection(packetSize);
        await connection.OpenAsync();
        string[] documents = InsertDocuments(connection);
        using SqlCommand command = new(Query, connection);

        // Act
        using SqlDataReader reader = await command.ExecuteReaderAsync(behavior);

        // Assert
        for (int i = 0; i < documents.Length; i++)
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(i + 1, reader.GetInt32(0));
            Assert.Equal(documents[i], await reader.GetFieldValueAsync<string>(1));
            Assert.True(reader.IsDBNull(2));
            Assert.Equal("[1]", reader.GetString(3));
            Assert.Equal(new byte[] { 0xAB, 0xCD }, reader.GetFieldValue<byte[]>(4));
            Assert.Equal(Encoding.UTF8.GetBytes(documents[i]),
                await reader.GetFieldValueAsync<byte[]>(5));
            Assert.Equal(i + 2, reader.GetInt32(6));
        }
        Assert.False(await reader.ReadAsync());
    }

    /// <summary>Isolates the packet size and networking settings from pooled sessions.</summary>
    /// <param name="packetSize">Requested TDS packet size in bytes.</param>
    /// <returns>An unopened connection to the configured test database.</returns>
    private static SqlConnection CreateConnection(int packetSize)
    {
        SqlConnectionStringBuilder builder = new(DataTestUtility.TCPConnectionString)
        {
            PacketSize = packetSize,
            Pooling = false
        };
        return DataTestUtility.CreateConnection(builder.ConnectionString);
    }

    /// <summary>Varies UTF-8 lengths around packet and chunk boundaries in one result.</summary>
    /// <param name="connection">Session owning the temporary table.</param>
    /// <returns>The documents in identity order.</returns>
    private static string[] InsertDocuments(SqlConnection connection)
    {
        int[] lengths =
        {
            11, 128, 494, 506, 511, 512, 513, 7990, 7998, 8000, 8001, 8191, 8192, 8193, 16000
        };
        string[] documents = new string[lengths.Length];
        using SqlCommand command = new("CREATE TABLE #docs (i int identity, j json)", connection);
        command.ExecuteNonQuery();
        command.CommandText = "INSERT #docs VALUES (CAST(@v AS json))";
        SqlParameter parameter = command.Parameters.Add("@v", SqlDbType.NVarChar, -1);
        for (int i = 0; i < lengths.Length; i++)
        {
            // Brackets, quotes and the two non-ASCII characters occupy 11 UTF-8 bytes.
            documents[i] = "[\"" + new string('x', lengths[i] - 11) + "\u754C\U0001F600\"]";
            parameter.Value = documents[i];
            command.ExecuteNonQuery();
        }
        return documents;
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Text;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "3")]
    public static class Utf8SupportTest
    {
        // Synapse: 'CONNECTIONPROPERTY' is not a recognized built-in function name.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsUTF8Supported), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void CheckSupportUtf8ConnectionProperty()
        {
            using (SqlConnection connection = DataTestUtility.CreateConnection())
            using (SqlCommand command = new SqlCommand())
            {
                command.Connection = connection;
                command.CommandText = "SELECT CONNECTIONPROPERTY('SUPPORT_UTF8')";
                connection.Open();

                using (SqlDataReader reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        Assert.Equal(1, reader.GetInt32(0));
                    }
                }
            }
        }


        // skip creating database on Azure
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer), nameof(DataTestUtility.IsNotAzureSynapse), nameof(DataTestUtility.IsUTF8Supported))]
        public static void UTF8databaseTest()
        {
            const string letters = @"!\#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~\u007f€\u0081‚ƒ„…†‡ˆ‰Š‹Œ\u008dŽ\u008f\u0090‘’“”•–—˜™š›œ\u009džŸ ¡¢£¤¥¦§¨©ª«¬­®¯°±²³´µ¶·¸¹º»¼½¾¿ÀÁÂÃÄÅÆÇÈÉÊËÌÍÎÏÐÑÒÓÔÕÖ×ØÙÚÛÜÝÞßàáâãäåæçèéêëìíîïðñòóôõö÷øùúûüýþÿ";
            string dbName = DataTestUtility.GetLongName("UTF8databaseTest", false);
            string tblName = "Table1";

            SqlConnectionStringBuilder builder = new(DataTestUtility.TCPConnectionString);
            builder.InitialCatalog = "master";

            using SqlConnection cn = DataTestUtility.CreateConnection(builder.ConnectionString);
            cn.Open();

            try
            {
                PrepareDatabaseUTF8(cn, dbName, tblName, letters);

                builder.InitialCatalog = dbName;
                using SqlConnection cnnTest = DataTestUtility.CreateConnection(builder.ConnectionString);
                // creating a databse is a time consumer action and could be retried.
                SqlRetryLogicOption retryOption = new() { NumberOfTries = 3, DeltaTime = TimeSpan.FromMilliseconds(200) };
                cnnTest.RetryLogicProvider = SqlConfigurableRetryFactory.CreateIncrementalRetryProvider(retryOption);
                cnnTest.Open();

                using SqlCommand cmd = cnnTest.CreateCommand();
                cmd.CommandText = $"SELECT * FROM {tblName}";

                using SqlDataReader reader = cmd.ExecuteReader();

                Assert.True(reader.Read(), "The test table should have a row!");
                object[] data = new object[1];
                reader.GetSqlValues(data);
                Assert.Equal(letters, data[0].ToString());
                reader.Close();
                cnnTest.Close();
            }
            finally
            {
                DataTestUtility.DropDatabase(cn, dbName);
            }
        }

        private static void PrepareDatabaseUTF8(SqlConnection cnn, string dbName, string tblName, string letters)
        {
            StringBuilder sb = new();

            using SqlCommand cmd = cnn.CreateCommand();

            cmd.CommandText = $"CREATE DATABASE [{dbName}] COLLATE Latin1_General_100_CI_AS_SC_UTF8;";
            cmd.ExecuteNonQuery();

            sb.AppendLine($"CREATE TABLE [{dbName}].dbo.[{tblName}] (col VARCHAR(7633) COLLATE Latin1_General_100_CI_AS_SC);");
            sb.AppendLine($"INSERT INTO [{dbName}].dbo.[{tblName}] VALUES (@letters);");

            cmd.Parameters.Add(new SqlParameter("letters", letters));
            cmd.CommandText = sb.ToString();
            cmd.ExecuteNonQuery();
        }

        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsUTF8Supported), nameof(DataTestUtility.IsNotAzureSynapse))]
        [InlineData("max")]
        [InlineData("8000")]
        public static void GetString_Utf8ValuesAcrossPackets_ReturnsValues(string size)
        {
            // Arrange: lengths around the packet size, so that values are split between packets
            // and decoded from a temporary buffer. Each value is shorter than the one before it,
            // so that leftovers in a reused buffer would show up.
            int[] repeats = { 2600, 2000, 1334, 1000, 700, 1, 0 };
            StringBuilder query = new();
            for (int i = 0; i < repeats.Length; i++)
            {
                query.Append(i == 0 ? "" : " UNION ALL ");
                query.Append($"SELECT {i} AS Id, CAST(REPLICATE(CAST(N'\u00e8' AS nvarchar(max)) + N'a', {repeats[i]}) " +
                    $"COLLATE Latin1_General_100_CI_AS_SC_UTF8 AS varchar({size})) AS Value");
            }
            query.Append(" ORDER BY Id");

            SqlConnectionStringBuilder builder = new(DataTestUtility.TCPConnectionString) { PacketSize = 512 };
            using SqlConnection connection = new(builder.ConnectionString);
            connection.Open();
            using SqlCommand command = new(query.ToString(), connection);
            using SqlDataReader reader = command.ExecuteReader();

            foreach (int repeat in repeats)
            {
                // Act
                Assert.True(reader.Read());
                string value = reader.GetString(1);

                // Assert
                Assert.Equal(new StringBuilder().Insert(0, "\u00e8a", repeat).ToString(), value);
            }
            Assert.False(reader.Read());
        }
    }
}

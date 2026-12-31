// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data.SqlTypes;
using System.Reflection;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "3")]
    public class SqlCommandSetTest
    {
        private static Assembly mds = Assembly.GetAssembly(typeof(SqlConnection));

        // Synapse: The statement failed. Column 'ByteArrayColumn' has a data type that cannot participate in a columnstore index.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public void TestByteArrayParameters()
        {
            byte[] bArray = new byte[] { 1, 2, 3 };

            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();

            // - Set up test table
            using Table testTable = new Table(connection, "sqst_cmd", "(ByteArrayColumn VARBINARY(MAX))");

            // - Set up test sproc
            string testSprocDefinition =
                $"(@array VARBINARY(MAX)) " +
                $"AS BEGIN" +
                $"  SET NOCOUNT ON;" +
                $"  INSERT INTO {testTable.Name} (ByteArrayColumn)" +
                $"  VALUES (@array); " +
                $"END";
            using StoredProcedure testSproc = new StoredProcedure(connection, "spst_cmdsproc", testSprocDefinition);

            // Insert with SqlCommand
            using SqlCommand cmd = connection.CreateCommand();
            cmd.CommandType = System.Data.CommandType.StoredProcedure;
            cmd.CommandText = testSproc.Name;

            SqlCommandBuilder.DeriveParameters(cmd);
            cmd.Parameters["@array"].Value = bArray;

            cmd.ExecuteNonQuery();

            // Insert with command Set
            var commandSetType = mds.GetType("Microsoft.Data.SqlClient.SqlCommandSet");
            var cmdSet = Activator.CreateInstance(commandSetType, true);
            commandSetType.GetMethod("Append", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(cmdSet, new object[] { cmd });
            commandSetType.GetProperty("Connection", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetSetMethod(true).Invoke(cmdSet, new object[] { connection });
            commandSetType.GetMethod("ExecuteNonQuery", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(cmdSet, new object[] { });

            cmd.CommandType = System.Data.CommandType.Text;
            cmd.CommandText = $"SELECT * FROM {testTable.Name}";
            using (SqlDataReader reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    SqlBytes byteArray = reader.GetSqlBytes(0);
                    Assert.Equal(byteArray.Length, bArray.Length);

                    for (int i = 0; i < bArray.Length; i++)
                    {
                        Assert.Equal(bArray[i], byteArray[i]);
                    }
                }
            }
        }
    }
}

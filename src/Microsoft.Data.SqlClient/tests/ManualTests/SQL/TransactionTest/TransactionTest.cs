// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "3")]
    public static class TransactionTest
    {
        public static TheoryData<string> PoolEnabledConnectionStrings =>
            new TheoryData<string>
            {
                new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString)
                {
                    MultipleActiveResultSets = false,
                    Pooling = true,
                    MaxPoolSize = 1
                }.ConnectionString
                , new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString)
                {
                    Pooling = true,
                    MultipleActiveResultSets = true
                }.ConnectionString
            };

        public static TheoryData<string> PoolDisabledConnectionStrings =>
            new TheoryData<string>
            {
                new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString)
                {
                    Pooling = false,
                    MultipleActiveResultSets = false
                }.ConnectionString
                , new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString)
                {
                    Pooling = false,
                    MultipleActiveResultSets = true
                }.ConnectionString
            };

        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [MemberData(nameof(PoolEnabledConnectionStrings))]
        public static void ReadNextQueryAfterTxAbortedPoolEnabled(string connString)
            => ReadNextQueryAfterTxAbortedTest(connString);

        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [MemberData(nameof(PoolDisabledConnectionStrings))]
        public static void ReadNextQueryAfterTxAbortedPoolDisabled(string connString)
            => ReadNextQueryAfterTxAbortedTest(connString);

        private static void ReadNextQueryAfterTxAbortedTest(string connString)
        {
            using (System.Transactions.TransactionScope scope = new System.Transactions.TransactionScope())
            {
                using (SqlConnection sqlConnection = new SqlConnection(connString))
                {
                    SqlCommand cmd = new SqlCommand("SELECT 1", sqlConnection);
                    sqlConnection.Open();
                    var reader = cmd.ExecuteReader();
                    // Disposing Transaction Scope before completing read triggers GitHub issue #980 use-case that leads to wrong data in future rounds.
                    scope.Dispose();
                }

                using (SqlConnection sqlConnection = new SqlConnection(connString))
                using (SqlCommand cmd = new SqlCommand("SELECT 2", sqlConnection))
                {
                    sqlConnection.Open();
                    using (SqlDataReader reader = cmd.ExecuteReader())
                    {
                        bool result = reader.Read();
                        Assert.True(result);
                        Assert.Equal(2, reader.GetValue(0));
                    }
                }

                using (SqlConnection sqlConnection = new SqlConnection(connString))
                using (SqlCommand cmd = new SqlCommand("SELECT 3", sqlConnection))
                {
                    sqlConnection.Open();
                    using (SqlDataReader reader = cmd.ExecuteReaderAsync().Result)
                    {
                        bool result = reader.ReadAsync().Result;
                        Assert.True(result);
                        Assert.Equal(3, reader.GetValue(0));
                    }
                }

                if (DataTestUtility.IsNotAzureSynapse())
                {
                    using (SqlConnection sqlConnection = new SqlConnection(connString))
                    using (SqlCommand cmd = new SqlCommand("SELECT TOP(1) 4 Clm0 FROM sysobjects FOR XML AUTO", sqlConnection))
                    {
                        sqlConnection.Open();
                        using (System.Xml.XmlReader reader = cmd.ExecuteXmlReader())
                        {
                            bool result = reader.Read();
                            Assert.True(result);
                            Assert.Equal("4", reader[0]);
                        }
                    }
                }
            }
        }

        // Synapse: Enforced unique constraints are not supported. To create an unenforced unique constraint you must include the NOT ENFORCED syntax as part of your statement.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void TestMain()
        {
            new TransactionTestWorker((new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString) { MultipleActiveResultSets = true }).ConnectionString).StartTest();
        }

        private sealed class TransactionTestWorker
        {
            private string _connectionString;

            public TransactionTestWorker(string connectionString)
            {
                _connectionString = connectionString;
            }

            public void StartTest()
            {
                using SqlConnection setupConn = new SqlConnection(_connectionString);
                setupConn.Open();

                const string testTable1Definition =
                    "(" +
                    "  [CustomerID] NCHAR(5) NOT NULL PRIMARY KEY," +
                    "  [CompanyName] NVARCHAR(40) NOT NULL," +
                    "  [ContactName] NVARCHAR(30) NULL" +
                    ")";
                using Table testTable1 = new Table(setupConn, "txntest1", testTable1Definition);

                CommitTransactionTest(testTable1);
                testTable1.Truncate();

                RollbackTransactionTest(testTable1);
                testTable1.Truncate();

                ScopedTransactionTest(testTable1);
                testTable1.Truncate();

                ExceptionTest();
                testTable1.Truncate();

                ReadUncommitedIsolationLevel_ShouldReturnUncommitedData(testTable1);
                testTable1.Truncate();

                ReadCommitedIsolationLevel_ShouldReceiveTimeoutExceptionBecauseItWaitsForUncommitedTransaction(testTable1);
                testTable1.Truncate();
            }

            private void CommitTransactionTest(Table testTable1)
            {
                using (SqlConnection connection = new SqlConnection(_connectionString))
                {
                    connection.Open();

                    using SqlTransaction tx = connection.BeginTransaction();

                    using SqlCommand command = connection.CreateCommand();
                    command.CommandType = CommandType.Text;
                    command.CommandText =
                        $"SELECT * " +
                        $"FROM {testTable1.Name} " +
                        $"WHERE CustomerID='ZYXWV'";
                    command.Transaction = tx;

                    using (SqlDataReader reader = command.ExecuteReader())
                    {
                        Assert.False(reader.HasRows, "Error: table is in incorrect state for test.");
                    }

                    using SqlCommand command2 = connection.CreateCommand();
                    command2.CommandType = CommandType.Text;
                    command2.CommandText =
                        $"INSERT INTO {testTable1.Name} " +
                        $"VALUES ('ZYXWV', 'XYZ', 'John')";
                    command2.Transaction = tx;

                    command2.ExecuteNonQuery();
                    tx.Commit();

                    using (SqlDataReader reader = command.ExecuteReader())
                    {
                        int count = 0;
                        while (reader.Read())
                        {
                            count++;
                        }

                        Assert.True(count == 1, "Error: incorrect number of rows in table after update.");
                        Assert.Equal(1, count);
                    }
                }
            }

            private void RollbackTransactionTest(Table testTable1)
            {
                using (SqlConnection connection = new SqlConnection(_connectionString))
                {
                    connection.Open();

                    using SqlTransaction tx = connection.BeginTransaction();

                    using SqlCommand command = connection.CreateCommand();
                    command.CommandType = CommandType.Text;
                    command.CommandText =
                        $"SELECT * " +
                        $"FROM {testTable1.Name} " +
                        $"WHERE CustomerID='ZYXWV'";
                    command.Transaction = tx;

                    using (SqlDataReader reader = command.ExecuteReader())
                    {
                        Assert.False(reader.HasRows, "Error: table is in incorrect state for test.");
                    }

                    using SqlCommand command2 = connection.CreateCommand();
                    command2.CommandType = CommandType.Text;
                    command2.CommandText =
                        $"INSERT INTO {testTable1.Name} " +
                        $"VALUES ('ZYXWV', 'XYZ', 'John')";
                    command2.Transaction = tx;

                    command2.ExecuteNonQuery();
                    tx.Rollback();

                    using (SqlDataReader reader = command.ExecuteReader())
                    {
                        Assert.False(reader.HasRows, "Error Rollback Test : incorrect number of rows in table after rollback.");
                        int count = 0;
                        while (reader.Read())
                        {
                            count++;
                        }

                        Assert.Equal(0, count);
                    }

                    connection.Close();
                }
            }


            private void ScopedTransactionTest(Table testTable1)
            {
                using (SqlConnection connection = new SqlConnection(_connectionString))
                {
                    connection.Open();

                    using SqlTransaction tx = connection.BeginTransaction("txnName");

                    using SqlCommand command = connection.CreateCommand();
                    command.CommandType = CommandType.Text;
                    command.CommandText =
                        $"SELECT * " +
                        $"FROM {testTable1.Name} " +
                        $"WHERE CustomerID='ZYXWV'";
                    command.Transaction = tx;

                    using (SqlDataReader reader = command.ExecuteReader())
                    {
                        Assert.False(reader.HasRows, "Error: table is in incorrect state for test.");
                    }


                    using (SqlCommand command2 = connection.CreateCommand())
                    {
                        command2.CommandType = CommandType.Text;
                        command2.CommandText =
                            $"INSERT INTO {testTable1.Name} " +
                            $"VALUES ('ZYXWV', 'XYZ', 'John')";
                        command2.Transaction = tx;

                        command2.ExecuteNonQuery();
                    }
                    tx.Save("saveName");

                    //insert another one
                    using (SqlCommand command2 = connection.CreateCommand())
                    {
                        command2.CommandType = CommandType.Text;
                        command2.CommandText =
                            $"INSERT INTO {testTable1.Name} " +
                            $"VALUES ('ZYXW2', 'XY2', 'KK')";
                        command2.Transaction = tx;

                        command2.ExecuteNonQuery();
                    }
                    tx.Rollback("saveName");

                    using (SqlDataReader reader = command.ExecuteReader())
                    {
                        Assert.True(reader.HasRows, "Error Scoped Transaction Test : incorrect number of rows in table after rollback to save state one.");
                        int count = 0;
                        while (reader.Read())
                        {
                            count++;
                        }

                        Assert.Equal(1, count);
                    }

                    tx.Rollback();

                    connection.Close();
                }
            }


            private void ExceptionTest()
            {
                using (SqlConnection connection = new SqlConnection(_connectionString))
                {
                    connection.Open();

                    SqlTransaction tx = connection.BeginTransaction();

                    string invalidSaveStateMessage = SystemDataResourceManager.Instance.SQL_NullEmptyTransactionName;
                    string executeCommandWithoutTransactionMessage = SystemDataResourceManager.Instance.ADP_TransactionRequired("ExecuteNonQuery");
                    string transactionConflictErrorMessage = SystemDataResourceManager.Instance.ADP_TransactionConnectionMismatch;
                    string parallelTransactionErrorMessage = SystemDataResourceManager.Instance.ADP_ParallelTransactionsNotSupported("SqlConnection");
                    AssertUtilities.Throws<InvalidOperationException>(() =>
                    {
                        SqlCommand command = new SqlCommand("sql", connection);
                        command.ExecuteNonQuery();
                    }, executeCommandWithoutTransactionMessage);

                    AssertUtilities.Throws<InvalidOperationException>(() =>
                    {
                        using (SqlConnection con1 = new SqlConnection(_connectionString))
                        {
                            con1.Open();

                            SqlCommand command = new SqlCommand("sql", con1);
                            command.Transaction = tx;
                            command.ExecuteNonQuery();
                        }
                    }, transactionConflictErrorMessage);

                    AssertUtilities.Throws<InvalidOperationException>(() =>
                    {
                        connection.BeginTransaction(null);
                    }, parallelTransactionErrorMessage);

                    AssertUtilities.Throws<InvalidOperationException>(() =>
                    {
                        connection.BeginTransaction("");
                    }, parallelTransactionErrorMessage);

                    AssertUtilities.Throws<ArgumentException>(() =>
                    {
                        tx.Rollback(null);
                    }, invalidSaveStateMessage);

                    AssertUtilities.Throws<ArgumentException>(() =>
                    {
                        tx.Rollback("");
                    }, invalidSaveStateMessage);

                    AssertUtilities.Throws<ArgumentException>(() =>
                    {
                        tx.Save(null);
                    }, invalidSaveStateMessage);

                    AssertUtilities.Throws<ArgumentException>(() =>
                    {
                        tx.Save("");
                    }, invalidSaveStateMessage);
                }
            }

            private void ReadUncommitedIsolationLevel_ShouldReturnUncommitedData(Table testTable1)
            {
                using (SqlConnection connection1 = new SqlConnection(_connectionString))
                {
                    connection1.Open();
                    using SqlTransaction tx1 = connection1.BeginTransaction();

                    using (SqlCommand command1 = connection1.CreateCommand())
                    {
                        command1.CommandType = CommandType.Text;
                        command1.CommandText = $"INSERT INTO {testTable1.Name} VALUES ( 'ZYXWV', 'XYZ', 'John' );";
                        command1.Transaction = tx1;

                        command1.ExecuteNonQuery();
                    }

                    using (SqlConnection connection2 = new SqlConnection(_connectionString))
                    {
                        connection2.Open();

                        using SqlTransaction tx2 = connection2.BeginTransaction(IsolationLevel.ReadUncommitted);

                        using SqlCommand command2 = connection2.CreateCommand();
                        command2.CommandType = CommandType.Text;
                        command2.CommandText = $"SELECT * FROM {testTable1.Name} WHERE CustomerID='ZYXWV'";
                        command2.Transaction = tx2;

                        using (SqlDataReader reader = command2.ExecuteReader())
                        {
                            int count = 0;
                            while (reader.Read())
                            {
                                count++;
                            }

                            Assert.True(count == 1, "Should Expected 1 row because Isolation Level is read uncommitted which should return uncommitted data.");
                        }

                        tx2.Rollback();
                        connection2.Close();
                    }

                    tx1.Rollback();
                    connection1.Close();
                }
            }

            private void ReadCommitedIsolationLevel_ShouldReceiveTimeoutExceptionBecauseItWaitsForUncommitedTransaction(
                Table testTable1)
            {
                using (SqlConnection connection1 = new SqlConnection(_connectionString))
                {
                    connection1.Open();

                    using SqlTransaction tx1 = connection1.BeginTransaction();

                    using (SqlCommand command1 = connection1.CreateCommand())
                    {
                        command1.CommandType = CommandType.Text;
                        command1.CommandText = $"INSERT INTO {testTable1.Name} VALUES ( 'ZYXWV', 'XYZ', 'John' );";
                        command1.Transaction = tx1;

                        command1.ExecuteNonQuery();
                    }

                    using (SqlConnection connection2 = new SqlConnection(_connectionString))
                    {
                        connection2.Open();

                        using SqlTransaction tx2 = connection2.BeginTransaction(IsolationLevel.ReadCommitted);

                        using SqlCommand command2 = connection2.CreateCommand();
                        command2.CommandType = CommandType.Text;
                        command2.CommandText = $"SELECT * FROM {testTable1.Name} WHERE CustomerID='ZYXWV'";
                        command2.Transaction = tx2;

                        AssertUtilities.Throws<SqlException>(() => command2.ExecuteReader(), SystemDataResourceManager.Instance.SQL_Timeout_Execution as string);

                        tx2.Rollback();
                        connection2.Close();
                    }

                    tx1.Rollback();
                    connection1.Close();
                }
            }
        }
    }
}

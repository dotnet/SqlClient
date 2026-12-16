// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Threading.Tasks;
using System.Transactions;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{

    /// <summary>
    /// Verifies distributed transaction completion and preservation across pooled connection reuse.
    /// </summary>
    [Trait("Set", "3")]
    [PlatformSpecific(TestPlatforms.Windows)]
    public class DistributedTransactionTestWindows
    {

        #if NET
        private static bool s_DelegatedTransactionCondition => DataTestUtility.AreConnStringsSetup() && DataTestUtility.IsNotAzureServer() && DataTestUtility.IsNotX86Architecture;

        [ConditionalFact(nameof(s_DelegatedTransactionCondition), Timeout = 10000)]
        public async Task Delegated_transaction_deadlock_in_SinglePhaseCommit()
        {
            TransactionManager.ImplicitDistributedTransactions = true;
            using var transaction = new CommittableTransaction();

            // Uncommenting the following makes the deadlock go away as a workaround. If the transaction is promoted before
            // the first SqlClient enlistment, it never goes into the delegated state.
            // _ = TransactionInterop.GetTransmitterPropagationToken(transaction);
            await using var conn = DataTestUtility.CreateConnection();
            await conn.OpenAsync();
            conn.EnlistTransaction(transaction);

            // Enlisting the transaction in second connection causes the transaction to be promoted.
            // After this, the transaction state will be "delegated" (delegated to SQL Server), and the commit below will
            // trigger a call to SqlDelegatedTransaction.SinglePhaseCommit.
            await using var conn2 = DataTestUtility.CreateConnection();
            await conn2.OpenAsync();
            conn2.EnlistTransaction(transaction);

            // Possible deadlock
            transaction.Commit();
        }
        #endif

        /** Test fails on SQL Managed Instance with error:
        *   Failure: Item not found in collection
        *        Collection: [typeof(System.Transactions.TransactionAbortedException), typeof(System.Transactions.TransactionInDoubtException)]
        *        Not found:  typeof(Microsoft.Data.SqlClient.SqlException)
        **/
        private static bool s_EnlistedTransactionPreservedWhilePooledCondition => DataTestUtility.AreConnStringsSetup() && DataTestUtility.IsNotX86Architecture && DataTestUtility.IsNotManagedInstance();

        /// <summary>
        /// Verifies that killing the root session prevents pooled enlisted writes from committing.
        /// </summary>
        [Trait("category", "flaky")]
        [Trait("category", "probation")]
        [ConditionalFact(nameof(s_EnlistedTransactionPreservedWhilePooledCondition), Timeout = 10000)]
        public async Task Test_EnlistedTransactionPreservedWhilePooled()
        {
            #if NET
            if (OperatingSystem.IsWindows())
            {
                TransactionManager.ImplicitDistributedTransactions = true;
            }
            #endif

            await RunTestSet(EnlistedTransactionPreservedWhilePooled);
        }

        #nullable enable
        private async Task EnlistedTransactionPreservedWhilePooled()
        {
            // Arrange
            Exception? commandException;
            Exception? transactionException;

            using (SqlConnection rootConnection = DataTestUtility.CreateConnection(ConnectionString))
            using (SqlConnection enlistedConnection = DataTestUtility.CreateConnection(ConnectionString))
            {
                using (TransactionScope txScope = new(
                    TransactionScopeOption.Required,
                    TimeSpan.MaxValue,
                    TransactionScopeAsyncFlowOption.Enabled))
                {
                    // Leave first connection open so that the transaction is promoted
                    await rootConnection.OpenAsync();
                    using (SqlCommand command = rootConnection.CreateCommand())
                    {
                        command.CommandText = $"INSERT INTO {TestTableName} VALUES ({InputCol1}, '{InputCol2}')";
                        command.ExecuteNonQuery();
                    }

                    // Closing and reopening cycles the connection through the pool.
                    // We want to verify that the transaction state is preserved through this cycle.
                    enlistedConnection.Open();
                    int enlistedServerProcessId = enlistedConnection.ServerProcessId;
                    Transaction? transaction = Transaction.Current;
                    Assert.NotNull(transaction);
                    Assert.NotEqual(
                        Guid.Empty,
                        transaction.TransactionInformation.DistributedIdentifier);

                    // Act
                    enlistedConnection.Close();
                    enlistedConnection.Open();
                    Assert.Equal(enlistedServerProcessId, enlistedConnection.ServerProcessId);

                    // Exercise reset before abort notification can prevent a command from reaching
                    // the server. This successful pooled write must also roll back after KILL.
                    using (SqlCommand command = enlistedConnection.CreateCommand())
                    {
                        command.CommandText =
                            $"INSERT INTO {TestTableName} VALUES ({InputCol1}, '{InputCol2}')";
                        Assert.Equal(1, command.ExecuteNonQuery());
                    }

                    // Leave another reset pending for the original post-KILL command scenario.
                    enlistedConnection.Close();
                    enlistedConnection.Open();
                    Assert.Equal(enlistedServerProcessId, enlistedConnection.ServerProcessId);

                    // Forcibly kill the root connection to mimic gateway's behavior when using the proxy connection policy
                    // https://techcommunity.microsoft.com/blog/azuredbsupport/azure-sql-database-idle-sessions-are-killed-after-about-30-minutes-when-proxy-co/3268601
                    // Can also represent a general server-side, process failure
                    KillProcess(rootConnection.ServerProcessId);


                    using (SqlCommand command = enlistedConnection.CreateCommand())
                    {
                        command.CommandText = $"INSERT INTO {TestTableName} VALUES ({InputCol1}, '{InputCol2}')";
                        commandException = Record.Exception(() => command.ExecuteNonQuery());
                    }

                    txScope.Complete();
                    // Capture only completion failure; setup and KILL failures must propagate.
                    transactionException = Record.Exception(txScope.Dispose);
                }
            }

            // Assert
            // Even if an application swallows the command exception, completing the transaction should indicate that it failed.
            Type[] expectedTransactionExceptions = new[] { typeof(TransactionAbortedException), typeof(TransactionInDoubtException) };
            Assert.NotNull(transactionException);
            Assert.Contains(transactionException.GetType(), expectedTransactionExceptions);

            // KILL does not wait for abort notification on the enlisted session. The command may
            // finish before that notification, but its write must still roll back with the scope.
            if (commandException is not null)
            {
                Type[] expectedCommandExceptions =
                    new[] { typeof(SqlException), typeof(InvalidOperationException) };
                Assert.Contains(commandException.GetType(), expectedCommandExceptions);
            }

            if (commandException is SqlException exception)
            {
                // See https://learn.microsoft.com/en-us/sql/relational-databases/errors-events/database-engine-events-and-errors-8000-to-8999?view=sql-server-ver16
                // The distributed transaction failed
                // See https://learn.microsoft.com/en-us/sql/relational-databases/errors-events/database-engine-events-and-errors-3000-to-3999?view=sql-server-ver16
                // Error 3971 corresponds to "The server failed to resume the transaction."
                var expectedExceptionCodes = new[] { 3971, 8525 };
                Assert.Contains(exception.Number, expectedExceptionCodes);
            }

            // Verify that nothing made it into the database
            using DataTable result = DataTestUtility.RunQuery(
                ConnectionString,
                $"select col2 from {TestTableName} where col1 = {InputCol1}");
            Assert.Equal(0, result.Rows.Count);
        }
        #nullable disable

        private void KillProcess(int serverProcessId)
        {
            using (TransactionScope txScope = new TransactionScope(TransactionScopeOption.Suppress))
            {
                using (SqlConnection connection = DataTestUtility.CreateConnection(ConnectionString))
                {
                    connection.Open();
                    using (SqlCommand command = connection.CreateCommand())
                    {
                        command.CommandText = $"KILL {serverProcessId}";
                        command.ExecuteNonQuery();
                    }
                }
                txScope.Complete();
            }
        }

        private static string TestTableName;
        private static string ConnectionString;
        private const int InputCol1 = 1;
        private const string InputCol2 = "One";

        private static async Task RunTestSet(Func<Task> TestCase)
        {
            SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString);

            builder.Pooling = true;
            builder.MaxPoolSize = 5;
            builder.Enlist = true;
            ConnectionString = builder.ConnectionString;

            TestTableName = DataTestUtility.GetShortName("DistributedTransactionTest");
            DataTestUtility.RunNonQuery(ConnectionString, $"create table {TestTableName} (col1 int, col2 text)");
            try
            {
                await TestCase();
            }
            finally
            {
                DataTestUtility.RunNonQuery(ConnectionString, $"drop table {TestTableName}");
            }
        }
    }
}

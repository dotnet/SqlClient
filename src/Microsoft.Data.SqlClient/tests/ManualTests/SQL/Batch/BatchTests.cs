// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    /// <summary>Verifies batch execution, command attribution, and reader behavior.</summary>
    [Trait("Set", "3")]
    public static class BatchTests
    {

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void MissingCommandTextThrows()
        {
            using (var connection = DataTestUtility.CreateConnection())
            using (var batch = new SqlBatch { Connection = connection, BatchCommands = { new SqlBatchCommand() } })
            {
                connection.Open();
                Assert.Throws<InvalidOperationException>(() => batch.ExecuteNonQuery());
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static async Task MissingCommandsThrows()
        {
            using (var connection = DataTestUtility.CreateConnection())
            using (var batch = new SqlBatch { Connection = connection })
            {
                connection.Open();
                await Assert.ThrowsAsync<InvalidOperationException>(() => batch.ExecuteReaderAsync());
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void MissingConnectionThrows()
        {
            using (var batch = new SqlBatch { BatchCommands = { new SqlBatchCommand("SELECT @@SPID") } })
            {
                Assert.Throws<InvalidOperationException>(() => batch.ExecuteNonQuery());
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ConnectionCanCreateBatch()
        {
            using (var connection = DataTestUtility.CreateConnection())
            {
                #if NET
                Assert.True(connection.CanCreateBatch);
                using (var batch = connection.CreateBatch())
                #else
                using (var batch = new SqlBatch(connection))
                #endif
                {
                    Assert.NotNull(batch);
                    Assert.Equal(connection, batch.Connection);

                    batch.BatchCommands.Add(new SqlBatchCommand("SELECT @@SPID"));
                    connection.Open();
                    batch.ExecuteNonQuery();
                }
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void SqlBatchCanCreateParameter()
        {
            using var connection = DataTestUtility.CreateConnection();
            connection.Open();
#if NET
            using DbBatch batch = connection.CreateBatch();
#else
            using SqlBatch batch = new SqlBatch(connection);
#endif
            SqlBatchCommand batchCommand = new SqlBatchCommand("SELECT @p");

            Assert.True(batchCommand.CanCreateParameter);
            SqlParameter parameter = (SqlParameter)batchCommand.CreateParameter();
            Assert.NotNull(parameter);
            parameter.ParameterName = "@p";
            parameter.Value = 1;
            batchCommand.Parameters.Add(parameter);
            batch.BatchCommands.Add(batchCommand);
            batch.ExecuteNonQuery();
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void StoredProcedureBatchSupported()
        {
            SqlRetryLogicOption rto = new() { NumberOfTries = 3, DeltaTime = TimeSpan.FromMilliseconds(100), TransientErrors = new[] { 1205 } }; // Retry on 1205 / Deadlock
            SqlRetryLogicBaseProvider prov = SqlConfigurableRetryFactory.CreateIncrementalRetryProvider(rto);

            using (var connection = DataTestUtility.CreateConnection())
            using (var batch = new SqlBatch { Connection = connection, BatchCommands = { new SqlBatchCommand("sp_help", CommandType.StoredProcedure, new List<SqlParameter> { new("@objname", "sys.indexes") }) } })
            {
                connection.RetryLogicProvider = prov;
                connection.Open();
                batch.ExecuteNonQuery();
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void CommandTextBatchSupported()
        {
            using (var connection = DataTestUtility.CreateConnection())
            using (var batch = new SqlBatch { Connection = connection, BatchCommands = { new SqlBatchCommand("select @@SPID", CommandType.Text) } })
            {
                connection.Open();
                batch.ExecuteNonQuery();
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void TableDirectBatchNotSupported()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SqlBatchCommand("UnusedTable", CommandType.TableDirect));
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void MixedBatchSupported()
        {
            SqlRetryLogicOption rto = new() { NumberOfTries = 3, DeltaTime = TimeSpan.FromMilliseconds(100), TransientErrors = new[] { 1205 } }; // Retry on 1205 / Deadlock
            SqlRetryLogicBaseProvider prov = SqlConfigurableRetryFactory.CreateIncrementalRetryProvider(rto);

            using (var connection = DataTestUtility.CreateConnection())
            using (var batch = new SqlBatch
                   {
                       Connection = connection,
                       BatchCommands =
                       {
                           new SqlBatchCommand("select @@SPID", CommandType.Text),
                           new SqlBatchCommand("sp_help", CommandType.StoredProcedure, new List<SqlParameter> { new("@objname", "sys.indexes") })
                       }
                   })
            {
                connection.RetryLogicProvider = prov;
                connection.Open();
                batch.ExecuteNonQuery();
                return;
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void DisposedThrows()
        {
            var batch = new SqlBatch { BatchCommands = { new SqlBatchCommand("SELECT @@SPID") } };
            batch.Dispose();
            Assert.Throws<ObjectDisposedException>(() => batch.ExecuteNonQuery());
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ProviderApi()
        {
            decimal foundFreight = 0.0m;
            int resultCount = 0;
            int rowCount = 0;
            var dbProviderFactory = SqlClientFactory.Instance;

#if NET
            DbBatch batch = dbProviderFactory.CreateBatch();
            #else
            SqlBatch batch = new SqlBatch();
            #endif

            using (var connection = DataTestUtility.CreateConnection())
            {
                connection.Open();
                using Table orders = CreateFreightTable(connection);
                using (var transaction = new RollbackTransaction(connection))
                {
                    {
                        DbParameter p1 = dbProviderFactory.CreateParameter();
                        DbParameter p2 = dbProviderFactory.CreateParameter();
                        p1.ParameterName = "@p1";
                        p2.ParameterName = "@p2";
                        p1.Value = 50.0f;
                        p2.Value = 10248;

                        #if NET
                        DbBatchCommand command = dbProviderFactory.CreateBatchCommand();
                        #else
                        SqlBatchCommand command = new SqlBatchCommand();
                        #endif

                        command.CommandText = $"UPDATE {orders.Name} SET Freight=@p1 WHERE OrderID=@p2";
                        command.Parameters.Add(p1);
                        command.Parameters.Add(p2);
                        batch.BatchCommands.Add(command);
                    }

                    {
                        DbParameter parameter = dbProviderFactory.CreateParameter();
                        parameter.ParameterName = "@p4";
                        parameter.Value = 10248;

                        #if NET
                        DbBatchCommand command = dbProviderFactory.CreateBatchCommand();
                        #else
                        SqlBatchCommand command = new SqlBatchCommand();
                        #endif

                        command.CommandText = $"SELECT Freight FROM {orders.Name} WHERE OrderID={parameter.ParameterName}";
                        command.Parameters.Add(parameter);
                        batch.BatchCommands.Add(command);
                    }

                    batch.Connection = connection;
                    batch.Transaction = transaction;

                    using (var reader = batch.ExecuteReader())
                    {
                        do
                        {
                            resultCount += 1;
                            while (reader.Read())
                            {
                                foundFreight = reader.GetDecimal(0);
                                rowCount += 1;
                            }
                        }
                        while (reader.NextResult());
                    }
                }
            }

            Assert.Equal(1, resultCount);
            Assert.Equal(1, rowCount);
            Assert.Equal(50.0m, foundFreight);

            Assert.Equal(1, batch.BatchCommands[0].RecordsAffected);
            Assert.Equal(0, batch.BatchCommands[1].RecordsAffected);

        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void DirectApi()
        {
            decimal foundFreight = 0.0m;
            int resultCount = 0;
            int rowCount = 0;

            SqlException exception = null;
            using (var connection = DataTestUtility.CreateConnection())
            {
                connection.Open();
                using (var transaction = new RollbackTransaction(connection))
                {
                    var batch = new SqlBatch
                    {
                        Connection = connection,
                        Transaction = transaction,
                        BatchCommands =
                        {
                            new SqlBatchCommand("UPDATE table SET f1=@p1 WHERE f2=@p2")
                            {
                                Parameters =
                                {
                                    new SqlParameter("p1", 8),
                                    new SqlParameter("p2", 9),
                                }
                            },
                            new SqlBatchCommand("SELECT * FROM [does not exist] WHERE f2=@p1")
                            {
                                Parameters =
                                {
                                    new SqlParameter("p1", 8),
                                }
                            }
                        }
                    };

                    using (batch)
                    {
                        try
                        {
                            using (var reader = batch.ExecuteReader())
                            {
                                do
                                {
                                    resultCount += 1;
                                    while (reader.Read())
                                    {
                                        foundFreight = reader.GetDecimal(0);
                                        rowCount += 1;
                                    }
                                }
                                while (reader.NextResult());
                            }
                        }
                        catch (SqlException sqlex)
                        {
                            exception = sqlex;
                        }
                    }
                }
            }

            Assert.NotNull(exception);
            Assert.NotNull(exception.BatchCommand);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ExceptionInBatchContainsBatch()
        {
            SqlException exception = null;
            using (var connection = DataTestUtility.CreateConnection())
            {
                connection.Open();
                using (var transaction = new RollbackTransaction(connection))
                {
                    using SqlBatch batch = new SqlBatch
                    {
                        Connection = connection,
                        Transaction = transaction,
                        BatchCommands = { new SqlBatchCommand("RAISERROR ( 'an intentional error occured.', 15, 1)") }
                    };

                    try
                    {
                        batch.ExecuteNonQuery();
                    }
                    catch (SqlException sqlex)
                    {
                        exception = sqlex;
                    }
                }
            }

            Assert.NotNull(exception);
            Assert.NotNull(exception.BatchCommand);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ExceptionWithoutBatchContainsNoBatch()
        {
            SqlException exception = null;
            using (var connection = DataTestUtility.CreateConnection())
            {
                connection.Open();
                using (var transaction = new RollbackTransaction(connection))
                using (var command = new SqlCommand("RAISERROR ( 'an intentional error occured.', 15, 1)", connection, transaction))
                {
                    try
                    {
                        command.ExecuteNonQuery();
                    }
                    catch (SqlException sqlex)
                    {
                        exception = sqlex;
                    }
                }
            }

            Assert.NotNull(exception);
            Assert.Null(exception.BatchCommand);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ParameterInOutAndReturn()
        {
            SqlParameter input = CreateParameter("@Input", SqlDbType.Int, 2);
            SqlParameter inputOutput = CreateParameter("@InOut", SqlDbType.Int, 4, ParameterDirection.InputOutput);
            SqlParameter output = CreateParameter("@Output", SqlDbType.Int, DBNull.Value, ParameterDirection.Output);
            SqlParameter returned = CreateParameter("@RETURN_VALUE", SqlDbType.Int, DBNull.Value, ParameterDirection.ReturnValue);

            using (SqlConnection conn = DataTestUtility.CreateConnection())
            using (StoredProcedure spTestInAndOutParams = new(conn, "TestInAndOutParams", @"
	@Input int,
	@InOut int OUTPUT,
	@Output int = default OUTPUT
AS
BEGIN
	SET NOCOUNT ON;
	SELECT @InOut = 2 * @InOut, @Output = 2 * @Input
	RETURN @Input
END"))
            {
                using (SqlBatch batch = new SqlBatch(conn))
                {
                    batch.Commands.Add(new SqlBatchCommand("SELECT @@VERSION"));
                    batch.Commands.Add(
                        new SqlBatchCommand(
                            spTestInAndOutParams.Name,
                            CommandType.StoredProcedure,
                            new[] { input, inputOutput, output, returned }
                        )
                    );
                    batch.Commands.Add(new SqlBatchCommand("SELECT @@SPID"));
                    batch.ExecuteNonQuery();
                }
            }

            Assert.Equal(8, Convert.ToInt32(inputOutput.Value));
            Assert.Equal(4, Convert.ToInt32(output.Value));
            Assert.Equal(2, Convert.ToInt32(returned.Value));
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ExecuteNonQuery()
        {
            int count = 0;

            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();
            using Table orders = CreateFreightTable(connection);

            using var batch = new SqlBatch
            {
                BatchCommands =
                {
                    new SqlBatchCommand($"UPDATE {orders.Name} SET Freight=@p1 WHERE OrderID=@p2")
                    {
                        Parameters =
                        {
                            new SqlParameter("@p1", 50.0f),
                            new SqlParameter("@p2", 10248),
                        }
                    },
                    new SqlBatchCommand($"UPDATE {orders.Name} SET Freight=@p1 WHERE OrderID=@p2")
                    {
                        Parameters =
                        {
                            new SqlParameter("@p1", 36.0f),
                            new SqlParameter("@p2", -10248),
                        }
                    },
                    new SqlBatchCommand($"UPDATE {orders.Name} SET Freight=@p1 WHERE OrderID=@p2")
                    {
                        Parameters =
                        {
                            new SqlParameter("@p1", 90.0f),
                            new SqlParameter("@p2", 10248),
                        }
                    }
                }
            };

            using (var transaction = new RollbackTransaction(connection))
            {
                batch.Connection = connection;
                batch.Transaction = transaction;

                count = batch.ExecuteNonQuery();
            }

            Assert.Equal(3, batch.Commands.Count);
            Assert.Equal(2, count);
            Assert.Equal(1, batch.Commands[0].RecordsAffected);
            Assert.Equal(0, batch.Commands[1].RecordsAffected);
            Assert.Equal(1, batch.Commands[2].RecordsAffected);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static async Task ExecuteNonQueryAsync()
        {
            int count = 0;

            using SqlConnection connection = DataTestUtility.CreateConnection();
            await connection.OpenAsync();
            using Table orders = CreateFreightTable(connection);

            using var batch = new SqlBatch
            {
                BatchCommands =
                {
                    new SqlBatchCommand($"UPDATE {orders.Name} SET Freight=@p1 WHERE OrderID=@p2")
                    {
                        Parameters =
                        {
                            new SqlParameter("@p1", 50.0f),
                            new SqlParameter("@p2", 10248),
                        }
                    },
                    new SqlBatchCommand($"UPDATE {orders.Name} SET Freight=@p1 WHERE OrderID=@p2")
                    {
                        Parameters =
                        {
                            new SqlParameter("@p1", 36.0f),
                            new SqlParameter("@p2", -10248),
                        }
                    },
                    new SqlBatchCommand($"UPDATE {orders.Name} SET Freight=@p1 WHERE OrderID=@p2")
                    {
                        Parameters =
                        {
                            new SqlParameter("@p1", 90.0f),
                            new SqlParameter("@p2", 10248),
                        }
                    }
                }
            };

            using (var transaction = new RollbackTransaction(connection))
            {
                batch.Connection = connection;
                batch.Transaction = transaction;

                count = await batch.ExecuteNonQueryAsync();
            }

            Assert.Equal(3, batch.Commands.Count);
            Assert.Equal(2, count);
            Assert.Equal(1, batch.Commands[0].RecordsAffected);
            Assert.Equal(0, batch.Commands[1].RecordsAffected);
            Assert.Equal(1, batch.Commands[2].RecordsAffected);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ExecuteScalarMultiple()
        {
            int value = 0;

            using (SqlConnection conn = DataTestUtility.CreateConnection())
            using (SqlBatch batch = new SqlBatch(conn))
            {
                conn.Open();
                for (int index = 0; index < 10; index++)
                {
                    batch.Commands.Add(new SqlBatchCommand($"SELECT {index}"));
                }
                value = Convert.ToInt32(batch.ExecuteScalar());
            }

            Assert.Equal(9, value);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static async Task ExecuteScalarAsyncMultiple()
        {
            int value = 0;

            using (SqlConnection conn = DataTestUtility.CreateConnection())
            using (SqlBatch batch = new SqlBatch(conn))
            {
                await conn.OpenAsync();
                for (int index = 0; index < 10; index++)
                {
                    batch.Commands.Add(new SqlBatchCommand($"SELECT {index}"));
                }
                value = Convert.ToInt32(await batch.ExecuteScalarAsync());
            }

            Assert.Equal(9, value);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ExecuteReaderMultiple()
        {
            int resultSetCount = 0;
            int resultRowCount = 0;

            using (SqlConnection conn = DataTestUtility.CreateConnection())
            using (SqlBatch batch = new SqlBatch(conn))
            {
                conn.Open();
                for (int index = 0; index < 10; index++)
                {
                    batch.Commands.Add(new SqlBatchCommand($"SELECT {index}"));
                }
                using (var reader = batch.ExecuteReader())
                {
                    do
                    {
                        resultSetCount += 1;
                        while (reader.Read())
                        {
                            resultRowCount += 1;
                        }
                    } while (reader.NextResult());
                }
            }

            Assert.Equal(10, resultSetCount);
            Assert.Equal(10, resultRowCount);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static async Task ExecuteReaderAsyncMultiple()
        {
            int resultSetCount = 0;
            int resultRowCount = 0;

            using (SqlConnection conn = DataTestUtility.CreateConnection())
            using (SqlBatch batch = new SqlBatch(conn))
            {
                await conn.OpenAsync();
                for (int index = 0; index < 10; index++)
                {
                    batch.Commands.Add(new SqlBatchCommand($"SELECT {index}"));
                }
                using (var reader = await batch.ExecuteReaderAsync())
                {
                    do
                    {
                        resultSetCount += 1;
                        while (await reader.ReadAsync())
                        {
                            resultRowCount += 1;
                        }
                    } while (await reader.NextResultAsync());
                }
            }

            Assert.Equal(10, resultSetCount);
            Assert.Equal(10, resultRowCount);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ExecuteReaderCommandCommandBehaviorSchemaOnlyKeyInfo()
        {
            System.Collections.ObjectModel.ReadOnlyCollection<DbColumn> schema;

            using (SqlConnection conn = DataTestUtility.CreateConnection())
            using (SqlBatch batch = new SqlBatch(conn))
            {
                conn.Open();
                using Table categories = new(conn, "SchemaCategories",
                    "(Id INT PRIMARY KEY, Name NVARCHAR(15), Description NVARCHAR(40), IsActive BIT)");

                var cmd = new SqlBatchCommand($"SELECT * FROM {categories.Name}");
                cmd.CommandBehavior = CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo;
                batch.BatchCommands.Add(cmd);

                using var reader = batch.ExecuteReader();

                Assert.False(reader.Read());

                schema = reader.GetColumnSchema();
            }

            Assert.Equal(4, schema.Count);
            Assert.True(schema[0].IsKey);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static async Task ExecuteReaderAsyncCommandCommandBehaviorSchemaOnlyKeyInfo()
        {
            System.Collections.ObjectModel.ReadOnlyCollection<DbColumn> schema;

            using (SqlConnection conn = DataTestUtility.CreateConnection())
            await using (SqlBatch batch = new SqlBatch(conn))
            {
                await conn.OpenAsync();
                using Table categories = new(conn, "SchemaCategories",
                    "(Id INT PRIMARY KEY, Name NVARCHAR(15), Description NVARCHAR(40), IsActive BIT)");

                var cmd = new SqlBatchCommand($"SELECT * FROM {categories.Name}");
                cmd.CommandBehavior = CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo;
                batch.BatchCommands.Add(cmd);

                using var reader = await batch.ExecuteReaderAsync();

                Assert.False(await reader.ReadAsync());

                schema = reader.GetColumnSchema();
            }

            Assert.Equal(4, schema.Count);
            Assert.True(schema[0].IsKey);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ExecuteReaderCommandBehaviorCloseConnection()
        {
            int resultSetCount = 0;
            int resultRowCount = 0;

            using (SqlConnection conn = DataTestUtility.CreateConnection())
            using (SqlBatch batch = new SqlBatch(conn))
            {
                conn.Open();

                batch.BatchCommands.Add(new SqlBatchCommand("SELECT 1"));
                batch.BatchCommands.Add(new SqlBatchCommand("SELECT 2"));

                using (var reader = batch.ExecuteReader(CommandBehavior.CloseConnection))
                {
                    do
                    {
                        resultSetCount += 1;
                        while (reader.Read())
                        {
                            resultRowCount += 1;
                        }
                    } while (reader.NextResult());
                }

                Assert.Equal(ConnectionState.Closed, conn.State);
            }

            Assert.Equal(2, resultSetCount);
            Assert.Equal(2, resultRowCount);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static async Task ExecuteReaderAsyncCommandBehaviorCloseConnection()
        {
            int resultSetCount = 0;
            int resultRowCount = 0;

            using (SqlConnection conn = DataTestUtility.CreateConnection())
            await using (SqlBatch batch = new SqlBatch(conn))
            {
                await conn.OpenAsync();

                batch.BatchCommands.Add(new SqlBatchCommand("SELECT 1"));
                batch.BatchCommands.Add(new SqlBatchCommand("SELECT 2"));

                using (var reader = await batch.ExecuteReaderAsync(CommandBehavior.CloseConnection))
                {
                    do
                    {
                        resultSetCount += 1;
                        while (await reader.ReadAsync())
                        {
                            resultRowCount += 1;
                        }
                    } while (await reader.NextResultAsync());
                }

                Assert.Equal(ConnectionState.Closed, conn.State);
            }

            Assert.Equal(2, resultSetCount);
            Assert.Equal(2, resultRowCount);
        }

        /// <summary>Cancelling an executing batch preserves the SQL cancellation error.</summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup),
            nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void ExecuteNonQuery_CancelledBatch_ThrowsSqlException()
        {
            // Arrange
            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();
            // Deliver the signal before WAITFOR finishes instead of accumulating warnings.
            connection.FireInfoMessageEventOnUserErrors = true;
            using SqlBatch batch = new(connection);
            batch.BatchCommands.Add(new SqlBatchCommand(
                "RAISERROR ('Cancel batch', 10, 1) WITH NOWAIT; WAITFOR DELAY '00:00:10';"));
            connection.InfoMessage += (_, _) => batch.Cancel();

            // Act
            SqlException exception = Assert.Throws<SqlException>(() => batch.ExecuteNonQuery());

            // Assert
            Assert.Contains("Operation cancelled by user", exception.Message);
            Assert.Equal(0, exception.Number);
            using SqlCommand verify = new("SELECT 1", connection);
            Assert.Equal(1, verify.ExecuteScalar());
        }

        /// <summary>Token cancellation preserves its exception and leaves the connection usable.</summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup),
            nameof(DataTestUtility.IsNotAzureSynapse))]
        public static async Task ExecuteNonQueryAsync_CancelledBatch_ThrowsCancellationException()
        {
            // Arrange
            using SqlConnection connection = DataTestUtility.CreateConnection();
            await connection.OpenAsync();
            // Deliver the signal before WAITFOR finishes instead of accumulating warnings.
            connection.FireInfoMessageEventOnUserErrors = true;
            using SqlBatch batch = new(connection);
            batch.BatchCommands.Add(new SqlBatchCommand(
                "RAISERROR ('Cancel batch', 10, 1) WITH NOWAIT; WAITFOR DELAY '00:00:10';"));
            using CancellationTokenSource cancellation = new();
            connection.InfoMessage += (_, _) => cancellation.Cancel();

            // Act
            Exception exception = await Record.ExceptionAsync(
                () => batch.ExecuteNonQueryAsync(cancellation.Token));

            // Assert
            Assert.True(cancellation.IsCancellationRequested);
            // Depending on timing, token cancellation surfaces as either exception type.
            if (exception is SqlException sqlException)
            {
                Assert.Contains("Operation cancelled by user", sqlException.Message);
                Assert.Equal(0, sqlException.Number);
            }
            else
            {
                Assert.IsAssignableFrom<OperationCanceledException>(exception);
            }
            using SqlCommand verify = new("SELECT 1", connection);
            Assert.Equal(1, await verify.ExecuteScalarAsync());
        }

        /// <summary>Creates a single matching row for the batch update tests.</summary>
        private static Table CreateFreightTable(SqlConnection connection)
        {
            Table table = new(connection, "BatchFreight", "(OrderID INT PRIMARY KEY, Freight MONEY)");
            try
            {
                using SqlCommand command = new($"INSERT INTO {table.Name} VALUES (10248, 0)", connection);
                command.ExecuteNonQuery();
                return table;
            }
            catch
            {
                table.Dispose();
                throw;
            }
        }

        private static SqlParameter CreateParameter<T>(string name, SqlDbType type, T value, ParameterDirection direction = ParameterDirection.Input)
        {
            var parameter = new SqlParameter(name, type);
            parameter.Direction = direction;
            parameter.Value = value;
            return parameter;
        }
    }
}

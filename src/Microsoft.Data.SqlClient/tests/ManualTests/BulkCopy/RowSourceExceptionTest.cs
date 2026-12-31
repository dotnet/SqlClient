// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.Tests.Common.Fixtures.DatabaseObjects;
using Xunit;
#if DEBUG
using System.Reflection;
#endif

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    /// <summary>
    /// Verifies how <see cref="SqlBulkCopy"/> reports failures and cancellations that come from a
    /// user-supplied row source. An <see cref="OperationCanceledException"/> thrown by the row
    /// source, or carried by a faulted task it returns, is a fault: the batch is aborted and the
    /// caller receives an <see cref="InvalidOperationException"/> wrapping it. Only a read task
    /// that is itself canceled, or cancellation of the caller's token, is a cancellation: the
    /// rows copied before it are committed.
    /// </summary>
    [Trait("Set", "2")]
    public class RowSourceExceptionTest
    {
        private const string TwoIntColumns = "(c0 int, c1 int)";

        #region Async, DbDataReader source

        /// <summary>
        /// Verifies a ReadAsync task that faults with an OperationCanceledException aborts the
        /// batch and faults the copy, even though the caller's token was never canceled.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_ReadAsyncFaultedWithOperationCanceled_AbortsBatchAndFaults()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkReadFaultOce", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            // Two rows are read before the third read faults.
            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnReadAsync = (readNumber, _) => readNumber == 2
                    ? Task.FromException<bool>(new OperationCanceledException())
                    : null,
            };

            // Act
            Task writeTask = bulkCopy.WriteToServerAsync(reader, CancellationToken.None);

            // Assert
            AssertFaultedWithWrappedCancellation(writeTask);
            Assert.Equal(0, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        /// <summary>
        /// Verifies a ReadAsync call that throws an OperationCanceledException synchronously
        /// aborts the batch and faults the copy.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_ReadAsyncThrowsOperationCanceled_AbortsBatchAndFaults()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkReadThrowOce", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnReadAsync = (readNumber, _) => readNumber == 2
                    ? throw new OperationCanceledException()
                    : null,
            };

            // Act
            Task writeTask = bulkCopy.WriteToServerAsync(reader, CancellationToken.None);

            // Assert
            AssertFaultedWithWrappedCancellation(writeTask);
            Assert.Equal(0, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        /// <summary>
        /// Verifies a fault on the very first ReadAsync, before any row is copied, faults the copy
        /// rather than canceling it.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_FirstReadAsyncFaultedWithOperationCanceled_Faults()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkFirstReadFault", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnReadAsync = (_, _) => Task.FromException<bool>(new OperationCanceledException()),
            };

            // Act
            Task writeTask = bulkCopy.WriteToServerAsync(reader, CancellationToken.None);

            // Assert
            AssertFaultedWithWrappedCancellation(writeTask);
            Assert.Equal(0, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        /// <summary>
        /// Verifies a read task faulted with an OperationCanceledException is still a fault when
        /// the reader also canceled the caller's token: the task's status decides, not the token.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_ReaderCancelsTokenThenFaultsWithOperationCanceled_AbortsBatchAndFaults()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkCancelThenFault", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };
            using CancellationTokenSource cts = new();

            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnReadAsync = (readNumber, _) =>
                {
                    if (readNumber != 2)
                    {
                        return null;
                    }

                    cts.Cancel();
                    return Task.FromException<bool>(new OperationCanceledException());
                },
            };

            // Act
            Task writeTask = bulkCopy.WriteToServerAsync(reader, cts.Token);

            // Assert
            AssertFaultedWithWrappedCancellation(writeTask);
            Assert.Equal(0, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        /// <summary>
        /// Verifies a ReadAsync task faulted with an exception other than
        /// OperationCanceledException reaches the caller unchanged and aborts the batch.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_ReadAsyncFaultedWithOtherException_AbortsBatchAndFaultsWithOriginalException()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkReadFaultOther", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            InvalidOperationException readerException = new("reader failure");
            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnReadAsync = (readNumber, _) => readNumber == 2
                    ? Task.FromException<bool>(readerException)
                    : null,
            };

            // Act
            Task writeTask = bulkCopy.WriteToServerAsync(reader, CancellationToken.None);

            // Assert
            AggregateException aggregate = Assert.Throws<AggregateException>(() => writeTask.Wait());
            Assert.Equal(TaskStatus.Faulted, writeTask.Status);
            Assert.Same(readerException, Assert.Single(aggregate.InnerExceptions));
            Assert.Equal(0, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        /// <summary>
        /// Verifies a ReadAsync task that is itself canceled is a cancellation, even with an
        /// uncanceled caller token: the copy is canceled and the rows already copied are committed.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_ReadAsyncReturnsCanceledTask_CommitsPriorRowsAndCancels()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkReadCanceled", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            // This token only produces a Canceled read task; it is not the caller's token.
            using CancellationTokenSource readerCts = new();
            readerCts.Cancel();
            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnReadAsync = (readNumber, _) => readNumber == 2
                    ? Task.FromCanceled<bool>(readerCts.Token)
                    : null,
            };

            // Act
            Task writeTask = bulkCopy.WriteToServerAsync(reader, CancellationToken.None);

            // Assert
            Assert.Throws<AggregateException>(() => writeTask.Wait());
            Assert.Equal(TaskStatus.Canceled, writeTask.Status);
            Assert.Equal(2, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        /// <summary>
        /// Verifies canceling the caller's token between rows cancels the copy and commits the
        /// rows copied before the cancellation.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_TokenCanceledBetweenRows_CommitsPriorRowsAndCancels()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkTokenCanceled", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };
            using CancellationTokenSource cts = new();

            // The third read succeeds, but cancels the token before its row is copied.
            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnReadAsync = (readNumber, _) =>
                {
                    if (readNumber == 2)
                    {
                        cts.Cancel();
                    }

                    return null;
                },
            };

            // Act
            Task writeTask = bulkCopy.WriteToServerAsync(reader, cts.Token);

            // Assert
            Assert.Throws<AggregateException>(() => writeTask.Wait());
            Assert.Equal(TaskStatus.Canceled, writeTask.Status);
            Assert.Equal(2, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        /// <summary>
        /// Verifies cancellation is still reported when the final read reaches the end of the
        /// rows synchronously after canceling the caller's token.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_TokenCanceledDuringFinalSynchronousRead_CommitsRowsAndCancels()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkCanceledAtEnd", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };
            using CancellationTokenSource cts = new();

            // The second read reports the end of the rows, synchronously, after canceling.
            ScriptedDbDataReader reader = new(rowCount: 1)
            {
                OnReadAsync = (readNumber, _) =>
                {
                    if (readNumber == 1)
                    {
                        cts.Cancel();
                    }

                    return null;
                },
            };

            // Act
            Task writeTask = bulkCopy.WriteToServerAsync(reader, cts.Token);

            // Assert
            Assert.Throws<AggregateException>(() => writeTask.Wait());
            Assert.Equal(TaskStatus.Canceled, writeTask.Status);
            Assert.Equal(1, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        /// <summary>
        /// Verifies a GetValue call that throws an OperationCanceledException aborts the batch
        /// and faults the copy.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_GetValueThrowsOperationCanceled_AbortsBatchAndFaults()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkGetValueOce", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnGetValue = (row, ordinal) =>
                {
                    if (row == 2 && ordinal == 1)
                    {
                        throw new OperationCanceledException();
                    }
                },
            };

            // Act
            Task writeTask = bulkCopy.WriteToServerAsync(reader, CancellationToken.None);

            // Assert
            AssertFaultedWithWrappedCancellation(writeTask);
            Assert.Equal(0, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

#if DEBUG
        /// <summary>
        /// Verifies every row is copied when every column write pends, which drives the copy
        /// through its async continuations.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_PendingWrites_CopiesAllRows()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkPendingWrites", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };
            ScriptedDbDataReader reader = new(rowCount: 5);

            // Act
            using (ForcePendingWrites())
            {
                bulkCopy.WriteToServerAsync(reader, CancellationToken.None).GetAwaiter().GetResult();
            }

            // Assert
            Assert.Equal(5, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        /// <summary>
        /// Verifies a GetValue call that throws an OperationCanceledException after column writes
        /// have pended, so it runs inside the async row and column loops, still aborts the batch
        /// and faults the copy.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_GetValueThrowsOperationCanceledAfterPendingWrite_AbortsBatchAndFaults()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkPendingGetValueOce", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            // The second column of the third row throws, after the first column's write pended.
            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnGetValue = (row, ordinal) =>
                {
                    if (row == 2 && ordinal == 1)
                    {
                        throw new OperationCanceledException();
                    }
                },
            };

            // Act
            Task writeTask;
            using (ForcePendingWrites())
            {
                writeTask = bulkCopy.WriteToServerAsync(reader, CancellationToken.None);
                ((IAsyncResult)writeTask).AsyncWaitHandle.WaitOne();
            }

            // Assert
            AssertFaultedWithWrappedCancellation(writeTask);
            Assert.Equal(0, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }
#endif

        #endregion

        #region Async, IDataReader source

        /// <summary>
        /// Verifies a synchronous Read on a source that is only an IDataReader, which async copies
        /// call instead of ReadAsync, aborts the batch and faults the copy when it throws an
        /// OperationCanceledException.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServerAsync_DataReaderReadThrowsOperationCanceled_AbortsBatchAndFaults()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkIDataReaderOce", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            IDataReader reader = new DataReaderOnly(new ScriptedDbDataReader(rowCount: 5)
            {
                OnRead = readNumber =>
                {
                    if (readNumber == 2)
                    {
                        throw new OperationCanceledException();
                    }
                },
            });

            // Act
            Task writeTask = bulkCopy.WriteToServerAsync(reader, CancellationToken.None);

            // Assert
            AssertFaultedWithWrappedCancellation(writeTask);
            Assert.Equal(0, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        #endregion

        #region Sync

        /// <summary>
        /// Verifies a synchronous copy whose reader's Read throws an OperationCanceledException
        /// aborts the batch and throws an InvalidOperationException wrapping it.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServer_ReadThrowsOperationCanceled_AbortsBatchAndThrows()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkSyncReadOce", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnRead = readNumber =>
                {
                    if (readNumber == 2)
                    {
                        throw new OperationCanceledException();
                    }
                },
            };

            // Act
            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
                () => bulkCopy.WriteToServer(reader));

            // Assert
            Assert.IsType<OperationCanceledException>(exception.InnerException);
            Assert.Equal(0, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        /// <summary>
        /// Verifies a synchronous copy whose reader's GetValue throws an
        /// OperationCanceledException aborts the batch and throws an InvalidOperationException
        /// wrapping it.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void WriteToServer_GetValueThrowsOperationCanceled_AbortsBatchAndThrows()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BulkSyncGetValueOce", TwoIntColumns);
            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            ScriptedDbDataReader reader = new(rowCount: 5)
            {
                OnGetValue = (row, ordinal) =>
                {
                    if (row == 2 && ordinal == 1)
                    {
                        throw new OperationCanceledException();
                    }
                },
            };

            // Act
            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
                () => bulkCopy.WriteToServer(reader));

            // Assert
            Assert.IsType<OperationCanceledException>(exception.InnerException);
            Assert.Equal(0, CountRows(connection, table));
            AssertConnectionUsable(connection);
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Opens a connection to the test server.
        /// </summary>
        private static SqlConnection OpenConnection()
        {
            SqlConnection connection = new(DataTestUtility.TCPConnectionString);
            connection.Open();
            return connection;
        }

        /// <summary>
        /// Counts the rows committed to <paramref name="table"/>.
        /// </summary>
        private static int CountRows(SqlConnection connection, Table table)
        {
            using SqlCommand command = new($"SELECT COUNT(*) FROM {table.Name}", connection);
            return (int)command.ExecuteScalar();
        }

        /// <summary>
        /// Asserts that <paramref name="connection"/> can still run a command after a bulk copy
        /// ended early.
        /// </summary>
        private static void AssertConnectionUsable(SqlConnection connection)
        {
            using SqlCommand command = new("SELECT 1", connection);
            Assert.Equal(1, (int)command.ExecuteScalar());
        }

        /// <summary>
        /// Waits for <paramref name="writeTask"/> and asserts that it faulted with an
        /// <see cref="InvalidOperationException"/> wrapping the row source's
        /// <see cref="OperationCanceledException"/>.
        /// </summary>
        private static void AssertFaultedWithWrappedCancellation(Task writeTask)
        {
            AggregateException aggregate = Assert.Throws<AggregateException>(() => writeTask.Wait());
            Assert.Equal(TaskStatus.Faulted, writeTask.Status);
            InvalidOperationException exception = Assert.IsType<InvalidOperationException>(
                Assert.Single(aggregate.InnerExceptions));
            Assert.IsType<OperationCanceledException>(exception.InnerException);
        }

#if DEBUG
        /// <summary>
        /// Makes every bulk copy column write return a task until disposed, through the
        /// DEBUG-only <c>SqlBulkCopy.SetAlwaysTaskOnWrite</c> hook, so that copies take their
        /// async continuation paths deterministically.
        /// </summary>
        private static IDisposable ForcePendingWrites()
        {
            PropertyInfo hook = typeof(SqlBulkCopy).GetProperty(
                "SetAlwaysTaskOnWrite",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(hook);

            bool previous = (bool)hook.GetValue(null);
            hook.SetValue(null, true);
            return new Restore(() => hook.SetValue(null, previous));
        }

        /// <summary>
        /// Runs an action when disposed.
        /// </summary>
        private sealed class Restore : IDisposable
        {
            private readonly Action _restore;

            public Restore(Action restore) => _restore = restore;

            public void Dispose() => _restore();
        }
#endif

        /// <summary>
        /// A <see cref="DbDataReader"/> over two int columns, <c>c0</c> and <c>c1</c>, whose reads
        /// and value reads can be scripted to throw or to return a given task.
        /// </summary>
        private sealed class ScriptedDbDataReader : DbDataReader
        {
            private readonly int _rowCount;
            private int _readCount;

            /// <summary>
            /// Creates a reader that returns <paramref name="rowCount"/> rows unless scripted otherwise.
            /// </summary>
            public ScriptedDbDataReader(int rowCount) => _rowCount = rowCount;

            /// <summary>
            /// Called with the zero-based read number on each <see cref="ReadAsync"/>. It may
            /// throw, or return the task to hand to the caller; null means read normally.
            /// </summary>
            public Func<int, CancellationToken, Task<bool>> OnReadAsync { get; set; }

            /// <summary>
            /// Called with the zero-based read number on each <see cref="Read"/>; it may throw.
            /// </summary>
            public Action<int> OnRead { get; set; }

            /// <summary>
            /// Called with the zero-based row number and the ordinal on each value read; it may throw.
            /// </summary>
            public Action<int, int> OnGetValue { get; set; }

            public override int FieldCount => 2;

            public override bool HasRows => _rowCount > 0;

            public override int Depth => 0;

            public override bool IsClosed => false;

            public override int RecordsAffected => -1;

            public override object this[int ordinal] => GetValue(ordinal);

            public override object this[string name] => GetValue(GetOrdinal(name));

            public override Task<bool> ReadAsync(CancellationToken cancellationToken)
            {
                int readNumber = _readCount;
                Task<bool> scripted = OnReadAsync?.Invoke(readNumber, cancellationToken);
                _readCount++;
                return scripted ?? Task.FromResult(readNumber < _rowCount);
            }

            public override bool Read()
            {
                int readNumber = _readCount;
                OnRead?.Invoke(readNumber);
                _readCount++;
                return readNumber < _rowCount;
            }

            public override object GetValue(int ordinal) => GetInt32(ordinal);

            public override int GetInt32(int ordinal)
            {
                int row = _readCount - 1;
                OnGetValue?.Invoke(row, ordinal);
                return (row * 10) + ordinal;
            }

            public override int GetValues(object[] values)
            {
                values[0] = GetValue(0);
                values[1] = GetValue(1);
                return 2;
            }

            public override bool IsDBNull(int ordinal) => false;

            public override string GetName(int ordinal) => "c" + ordinal;

            public override int GetOrdinal(string name) => name == "c1" ? 1 : 0;

            public override Type GetFieldType(int ordinal) => typeof(int);

            public override string GetDataTypeName(int ordinal) => "int";

            public override DataTable GetSchemaTable()
            {
                DataTable schema = new();
                schema.Columns.Add("ColumnName", typeof(string));
                schema.Columns.Add("ColumnOrdinal", typeof(int));
                schema.Columns.Add("DataType", typeof(Type));
                schema.Columns.Add("ColumnSize", typeof(int));
                schema.Columns.Add("AllowDBNull", typeof(bool));
                schema.Rows.Add("c0", 0, typeof(int), 4, true);
                schema.Rows.Add("c1", 1, typeof(int), 4, true);
                return schema;
            }

            public override bool NextResult() => false;

            public override IEnumerator GetEnumerator() => throw new NotSupportedException();

            public override bool GetBoolean(int ordinal) => throw new NotSupportedException();

            public override byte GetByte(int ordinal) => throw new NotSupportedException();

            public override long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length) => throw new NotSupportedException();

            public override char GetChar(int ordinal) => throw new NotSupportedException();

            public override long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length) => throw new NotSupportedException();

            public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();

            public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();

            public override double GetDouble(int ordinal) => throw new NotSupportedException();

            public override float GetFloat(int ordinal) => throw new NotSupportedException();

            public override Guid GetGuid(int ordinal) => throw new NotSupportedException();

            public override short GetInt16(int ordinal) => throw new NotSupportedException();

            public override long GetInt64(int ordinal) => throw new NotSupportedException();

            public override string GetString(int ordinal) => throw new NotSupportedException();
        }

        /// <summary>
        /// Exposes a reader only through <see cref="IDataReader"/>, so that <see cref="SqlBulkCopy"/>
        /// cannot use it as a <see cref="DbDataReader"/> and calls its synchronous
        /// <see cref="IDataReader.Read"/> even in async copies.
        /// </summary>
        private sealed class DataReaderOnly : IDataReader
        {
            private readonly IDataReader _inner;

            /// <summary>
            /// Wraps <paramref name="inner"/>.
            /// </summary>
            public DataReaderOnly(IDataReader inner) => _inner = inner;

            public int Depth => _inner.Depth;

            public bool IsClosed => _inner.IsClosed;

            public int RecordsAffected => _inner.RecordsAffected;

            public int FieldCount => _inner.FieldCount;

            public object this[int i] => _inner[i];

            public object this[string name] => _inner[name];

            public void Close() => _inner.Close();

            public void Dispose() => _inner.Dispose();

            public DataTable GetSchemaTable() => _inner.GetSchemaTable();

            public bool NextResult() => _inner.NextResult();

            public bool Read() => _inner.Read();

            public bool GetBoolean(int i) => _inner.GetBoolean(i);

            public byte GetByte(int i) => _inner.GetByte(i);

            public long GetBytes(int i, long fieldOffset, byte[] buffer, int bufferoffset, int length) => _inner.GetBytes(i, fieldOffset, buffer, bufferoffset, length);

            public char GetChar(int i) => _inner.GetChar(i);

            public long GetChars(int i, long fieldoffset, char[] buffer, int bufferoffset, int length) => _inner.GetChars(i, fieldoffset, buffer, bufferoffset, length);

            public IDataReader GetData(int i) => _inner.GetData(i);

            public string GetDataTypeName(int i) => _inner.GetDataTypeName(i);

            public DateTime GetDateTime(int i) => _inner.GetDateTime(i);

            public decimal GetDecimal(int i) => _inner.GetDecimal(i);

            public double GetDouble(int i) => _inner.GetDouble(i);

            public Type GetFieldType(int i) => _inner.GetFieldType(i);

            public float GetFloat(int i) => _inner.GetFloat(i);

            public Guid GetGuid(int i) => _inner.GetGuid(i);

            public short GetInt16(int i) => _inner.GetInt16(i);

            public int GetInt32(int i) => _inner.GetInt32(i);

            public long GetInt64(int i) => _inner.GetInt64(i);

            public string GetName(int i) => _inner.GetName(i);

            public int GetOrdinal(string name) => _inner.GetOrdinal(name);

            public string GetString(int i) => _inner.GetString(i);

            public object GetValue(int i) => _inner.GetValue(i);

            public int GetValues(object[] values) => _inner.GetValues(values);

            public bool IsDBNull(int i) => _inner.IsDBNull(i);
        }

        #endregion
    }
}

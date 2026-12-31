// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.Tracing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.Data.SqlClient.UnitTests.Utilities;
using Microsoft.SqlServer.TDS;
using Microsoft.SqlServer.TDS.EndPoint;
using Microsoft.SqlServer.TDS.Servers;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies command execution guards, batch command lookup for SQL errors and info messages,
/// cancellation handling when asynchronous execution ends, asynchronous query metadata cache
/// dispatch, and observation of connection failures that start the asynchronous read stage.
/// </summary>
[Collection(SimulatedServerTestCollection.Name)]
public class SqlCommandTests
{
    private const string CanceledExecutionConnectionString =
        "Data Source=async-ae-unit-test;Column Encryption Setting=Enabled";

    /// <summary>A pending parameter write must keep the original connection attached.</summary>
    [Fact]
    public Task Connection_PendingAsyncWrite_Throws() =>
        AssertPendingWriteAsync(command =>
        {
            // Arrange
            SqlConnection original = command.Connection;

            // Act
            Exception? error = Record.Exception(
                () => command.Connection = null);
            command.Connection = original;

            // Assert
            Assert.Equal(SQL.CannotModifyPropertyAsyncOperationInProgress("Connection").Message,
                Assert.IsType<InvalidOperationException>(error).Message);
            return Task.CompletedTask;
        });

    /// <summary>A pending parameter write must not accept a replacement transaction.</summary>
    [Fact]
    public Task Transaction_PendingAsyncWrite_Throws() =>
        AssertPendingWriteAsync(command =>
        {
            // Arrange
            SqlConnection connection = command.Connection;
            // This unattached transaction has no server-side state to roll back.
            SqlTransaction transaction = new(
                (SqlConnectionInternal)connection.InnerConnection, connection,
                IsolationLevel.ReadCommitted, null);

            // Act
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(
                () => command.Transaction = transaction);

            // Assert
            Assert.Equal(SQL.CannotModifyPropertyAsyncOperationInProgress("Transaction").Message,
                error.Message);
            return Task.CompletedTask;
        });

    /// <summary>Sync execution must not reuse a command whose async write is pending.</summary>
    [Fact]
    public Task ExecuteReader_PendingAsyncWrite_Throws() =>
        AssertPendingWriteAsync(command =>
        {
            // Act
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(
                () => command.ExecuteReader());

            // Assert
            Assert.Equal(SQL.PendingBeginXXXExists().Message, error.Message);
            return Task.CompletedTask;
        });

    /// <summary>Another async execution must be rejected before it can disturb the first write.</summary>
    [Fact]
    public Task ExecuteReaderAsync_PendingAsyncWrite_Throws() =>
        AssertPendingWriteAsync(async command =>
        {
            // Act
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => command.ExecuteReaderAsync());

            // Assert
            Assert.Equal(SQL.PendingBeginXXXExists().Message, error.Message);
        });

    /// <summary>Exercises the public API while parameter streaming is deterministically suspended.</summary>
    /// <param name="assertion">The operation and assertions to run during the pending write.</param>
    /// <returns>Completion after the failed write has been observed and its guard released.</returns>
    private static async Task AssertPendingWriteAsync(Func<SqlCommand, Task> assertion)
    {
        // Arrange
        using TdsServer server = new();
        server.Start();
        using SqlConnection connection = new(new SqlConnectionStringBuilder
        {
            DataSource = $"localhost,{server.EndPoint.Port}",
            Encrypt = SqlConnectionEncryptOption.Optional,
            Pooling = false
        }.ConnectionString);
        connection.Open();
        using GatedReadStream stream = new();
        using SqlCommand command = new("SELECT @value", connection);
        command.Parameters.Add("@value", SqlDbType.VarBinary, -1).Value = stream;
        Task<SqlDataReader> execution = command.ExecuteReaderAsync();
        try
        {
            Assert.True(stream.ReadStarted);
            Assert.False(execution.IsCompleted);
            await assertion(command);
        }
        finally
        {
            // Cleanup
            stream.Fail();
            await Assert.ThrowsAsync<IOException>(() => execution);
        }

        // Assert
        command.Connection = null;
        Assert.Null(command.Connection);
    }

    /// <summary>
    /// A connection reset that is already pending when the read stage starts must fault only the
    /// task returned by <see cref="SqlCommand.ExecuteNonQueryAsync()"/>. Guards against the read
    /// stage faulting an internal completion that no caller can observe (GH#5363).
    /// </summary>
    [Fact]
    public async Task ExecuteNonQueryAsync_ConnectionResetBeforeRead_LeavesNoUnobservedException()
    {
        // Arrange
        using ResetOnBatchTdsServer server = new();
        server.Start();
        using SqlConnection connection = OpenResetConnection(server);
        Guid clientConnectionId = connection.ClientConnectionId;
        using UnobservedSqlExceptionMonitor monitor = new(clientConnectionId);
        using ReadStageGate gate = new(clientConnectionId, server.ConnectionReset);
        using SqlCommand command = new("UPDATE T SET A = 1", connection);

        // Act
        SqlException error = await Assert.ThrowsAsync<SqlException>(
            () => RunWithoutCallerReferences(command.ExecuteNonQueryAsync));
        int unobserved = await monitor.CollectAsync();

        // Assert
        Assert.Equal(1, gate.HoldCount);
        Assert.Equal(clientConnectionId, error.ClientConnectionId);
        Assert.Equal(0, unobserved);
    }

    /// <summary>
    /// <see cref="SqlCommand.BeginExecuteNonQuery()"/> must keep reporting a connection reset that
    /// is already pending when the read stage starts as a <see cref="SqlException"/> thrown to the
    /// caller, without also leaving an unobserved faulted task (GH#5363).
    /// </summary>
    [Fact]
    public async Task BeginExecuteNonQuery_ConnectionResetBeforeRead_LeavesNoUnobservedException()
    {
        // Arrange
        using ResetOnBatchTdsServer server = new();
        server.Start();
        using SqlConnection connection = OpenResetConnection(server);
        Guid clientConnectionId = connection.ClientConnectionId;
        using UnobservedSqlExceptionMonitor monitor = new(clientConnectionId);
        using ReadStageGate gate = new(clientConnectionId, server.ConnectionReset);
        using SqlCommand command = new("UPDATE T SET A = 1", connection);

        // Act
        SqlException error = await Assert.ThrowsAsync<SqlException>(
            () => RunWithoutCallerReferences(() =>
            {
                command.BeginExecuteNonQuery();
                return Task.CompletedTask;
            }));
        int unobserved = await monitor.CollectAsync();

        // Assert
        Assert.Equal(1, gate.HoldCount);
        Assert.Equal(clientConnectionId, error.ClientConnectionId);
        Assert.Equal(0, unobserved);
    }

    /// <summary>
    /// Runs <paramref name="execute"/> on a separate stack, so no local of the caller keeps an
    /// internal driver task reachable when unobserved tasks are collected afterwards.
    /// </summary>
    /// <param name="execute">The command execution to run.</param>
    /// <returns>The completion of the execution.</returns>
    private static Task RunWithoutCallerReferences(Func<Task> execute) => Task.Run(execute);

    /// <summary>Opens a non-pooled connection to <paramref name="server"/>.</summary>
    /// <param name="server">The server that resets the connection on the first batch.</param>
    /// <returns>An open connection owned by the caller.</returns>
    private static SqlConnection OpenResetConnection(TdsServer server)
    {
        SqlConnection connection = new(new SqlConnectionStringBuilder
        {
            DataSource = $"localhost,{server.EndPoint.Port}",
            Encrypt = SqlConnectionEncryptOption.Optional,
            Pooling = false,
            ConnectRetryCount = 0
        }.ConnectionString);
        connection.Open();
        return connection;
    }

    /// <summary>
    /// A simulated server that resets the TCP connection when a SQL batch arrives, as a server
    /// or network failure would after the client has sent its command.
    /// </summary>
    private sealed class ResetOnBatchTdsServer : TdsServer
    {
        /// <summary>Set once the connection carrying the batch has been reset.</summary>
        public ManualResetEventSlim ConnectionReset { get; } = new();

        public override TDSMessageCollection OnSQLBatchRequest(
            ITDSServerSession session,
            TDSMessage message)
        {
            AbortConnection(session);
            ConnectionReset.Set();
            return new TDSMessageCollection();
        }

        public override void Dispose()
        {
            base.Dispose();
            ConnectionReset.Dispose();
        }
    }

    /// <summary>
    /// Holds the executing thread between sending a command and starting to read its reply,
    /// until the server has reset the connection. The driver traces
    /// <c>SetActiveConnectionAndResult</c> on that thread just before the read, so the read
    /// starts with the reset already delivered, which a real failure hits only occasionally.
    /// Only events for one client connection are held.
    /// </summary>
    private sealed class ReadStageGate : EventListener
    {
        private const string ProviderName = "Microsoft.Data.SqlClient.EventSource";
        private const EventKeywords TraceKeyword = (EventKeywords)2;
        private static readonly TimeSpan s_resetTimeout = TimeSpan.FromSeconds(30);

        // Field initializers run before the base constructor enables events for existing sources.
        private readonly string _clientConnectionId;
        private readonly ManualResetEventSlim _connectionReset;
        private int _holdCount;

        /// <param name="clientConnectionId">The connection whose read stage is held.</param>
        /// <param name="connectionReset">Set when the server has reset the connection.</param>
        public ReadStageGate(Guid clientConnectionId, ManualResetEventSlim connectionReset)
        {
            _clientConnectionId = clientConnectionId.ToString();
            _connectionReset = connectionReset;
        }

        /// <summary>Number of read stages that were held until the connection was reset.</summary>
        public int HoldCount => Volatile.Read(ref _holdCount);

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == ProviderName)
            {
                EnableEvents(eventSource, EventLevel.Informational, TraceKeyword);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            // Events may arrive before the constructor body has assigned the fields.
            if (_clientConnectionId is null || eventData.Payload is null)
            {
                return;
            }

            foreach (object? payload in eventData.Payload)
            {
                if (payload is string message &&
                    message.Contains("SqlCommand.SetActiveConnectionAndResult") &&
                    message.Contains(_clientConnectionId))
                {
                    if (_connectionReset.Wait(s_resetTimeout))
                    {
                        Interlocked.Increment(ref _holdCount);
                    }

                    // Lets the reset reach the client socket before the read is attempted.
                    Thread.Sleep(100);
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Counts unobserved task exceptions that are SQL exceptions raised for one client
    /// connection, and marks them observed so they cannot affect other tests.
    /// </summary>
    private sealed class UnobservedSqlExceptionMonitor : IDisposable
    {
        private readonly Guid _clientConnectionId;
        private readonly EventHandler<UnobservedTaskExceptionEventArgs> _handler;
        private int _count;

        /// <param name="clientConnectionId">The connection whose exceptions are counted.</param>
        public UnobservedSqlExceptionMonitor(Guid clientConnectionId)
        {
            _clientConnectionId = clientConnectionId;
            _handler = (_, args) =>
            {
                foreach (Exception exception in args.Exception.Flatten().InnerExceptions)
                {
                    if (exception is SqlException sqlException &&
                        sqlException.ClientConnectionId == _clientConnectionId)
                    {
                        args.SetObserved();
                        Interlocked.Increment(ref _count);
                        return;
                    }
                }
            };
            TaskScheduler.UnobservedTaskException += _handler;
        }

        /// <summary>
        /// Collects garbage repeatedly so that finalizers raise events for unreachable faulted
        /// tasks, then returns the number of matching unobserved exceptions.
        /// </summary>
        /// <returns>The number of unobserved SQL exceptions for the connection.</returns>
        public async Task<int> CollectAsync()
        {
            for (int i = 0; i < 5; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(20);
            }

            return Volatile.Read(ref _count);
        }

        /// <inheritdoc/>
        public void Dispose() => TaskScheduler.UnobservedTaskException -= _handler;
    }

    /// <summary>Errors after the final DONEPROC have no remaining command to attribute.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void GetBatchCommand_AfterLastDoneProc_ReturnsNull(int count)
    {
        // Arrange
        using SqlCommand command = CreateBatchCommand(count);
        TdsParser parser = new(false, false);
        for (int i = 0; i < count; i++)
        {
            command.OnDoneProc(parser._physicalStateObj);
        }

        // Act
        SqlBatchCommand? batchCommand = command.GetBatchCommand(command.GetCurrentBatchIndex());

        // Assert
        Assert.Equal(count, command.GetCurrentBatchIndex());
        Assert.Null(batchCommand);
    }

    /// <summary>Info messages after the final DONEPROC have no current command.</summary>
    [Fact]
    public void GetCurrentBatchCommand_AfterLastDoneProc_ReturnsNull()
    {
        // Arrange
        using SqlCommand command = CreateBatchCommand(1);
        command.OnDoneProc(new TdsParser(false, false)._physicalStateObj);

        // Act
        SqlBatchCommand? batchCommand = command.GetCurrentBatchCommand();

        // Assert
        Assert.Null(batchCommand);
    }

    /// <summary>Info messages during execution identify the executing command.</summary>
    [Fact]
    public void GetCurrentBatchCommand_DuringExecution_ReturnsBatchCommand()
    {
        // Arrange
        using SqlCommand command = CreateBatchCommand(2);
        SqlBatchCommand expected = GetBatchEntries(command)[1].batchCommand;
        command.OnDoneProc(new TdsParser(false, false)._physicalStateObj);

        // Act
        SqlBatchCommand batchCommand = command.GetCurrentBatchCommand();

        // Assert
        Assert.Same(expected, batchCommand);
    }

    /// <summary>Invalid error indexes must not hide the original error with a lookup failure.</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public void GetBatchCommand_IndexOutsideBatch_ReturnsNull(int index)
    {
        // Arrange
        using SqlCommand command = CreateBatchCommand(2);

        // Act
        SqlBatchCommand? batchCommand = command.GetBatchCommand(index);

        // Assert
        Assert.Null(batchCommand);
    }

    /// <summary>Ordinary commands do not have a batch entry, including for errors with a cause.</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void GetBatchCommand_NonBatchCommand_ReturnsNull(int index)
    {
        // Arrange
        using SqlCommand command = new();

        // Act
        SqlBatchCommand? batchCommand = command.GetBatchCommand(index);

        // Assert
        Assert.Null(batchCommand);
    }

    /// <summary>Cleared batch state cannot supply a command for a later error.</summary>
    [Fact]
    public void GetBatchCommand_ClearedBatch_ReturnsNull()
    {
        // Arrange
        using SqlCommand command = CreateBatchCommand(1);
        command.SetBatchRPCMode(false);

        // Act
        SqlBatchCommand? batchCommand = command.GetBatchCommand(0);

        // Assert
        Assert.Null(batchCommand);
    }

    /// <summary>Valid error indexes still identify the exact command that failed.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void GetBatchCommand_IndexWithinBatch_ReturnsBatchCommand(int index)
    {
        // Arrange
        using SqlCommand command = CreateBatchCommand(2);
        List<_SqlRPC> entries = GetBatchEntries(command);
        SqlBatchCommand expected = entries[index].batchCommand;

        // Act
        SqlBatchCommand batchCommand = command.GetBatchCommand(index);

        // Assert
        Assert.Same(expected, batchCommand);
    }

    /// <summary>
    /// Key store cancellation after the describe phase releases the parser state must surface as
    /// cancellation, not as a null-lock failure, when the reader execution ends.
    /// </summary>
    [Fact]
    public void EndExecuteReaderAsync_CanceledTask_ThrowsOperationCanceled()
    {
        // Arrange
        using SqlConnection connection = new(CanceledExecutionConnectionString);
        using SqlCommand command = new("SELECT 1", connection);
        Task canceled = CreateCanceledTask();

        // Act
        Exception exception = Record.Exception(() => command.EndExecuteReaderAsync(canceled));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
    }

    /// <summary>
    /// Key store cancellation after the describe phase releases the parser state must surface as
    /// cancellation, not as a null-lock failure, when the non-query execution ends.
    /// </summary>
    [Fact]
    public void EndExecuteNonQueryAsync_CanceledTask_ThrowsOperationCanceled()
    {
        // Arrange
        using SqlConnection connection = new(CanceledExecutionConnectionString);
        using SqlCommand command = new("SELECT 1", connection);
        Task canceled = CreateCanceledTask();

        // Act
        Exception exception = Record.Exception(() => command.EndExecuteNonQueryAsync(canceled));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
    }

    /// <summary>
    /// Key store cancellation after the describe phase releases the parser state must surface as
    /// cancellation, not as a null-lock failure, when the XML reader execution ends.
    /// </summary>
    [Fact]
    public void EndExecuteXmlReaderAsync_CanceledTask_ThrowsOperationCanceled()
    {
        // Arrange
        using SqlConnection connection = new(CanceledExecutionConnectionString);
        using SqlCommand command = new("SELECT 1", connection);
        Task canceled = CreateCanceledTask();

        // Act
        Exception exception = Record.Exception(() => command.EndExecuteXmlReaderAsync(canceled));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
    }

    /// <summary>
    /// The shared preparation loads cached keys through the async provider even when the
    /// provider completes immediately.
    /// </summary>
    [Fact]
    public async Task PrepareForTransparentEncryption_AsyncCacheHit_UsesAsyncProvider()
    {
        // Arrange
        TestKeyStoreProvider provider = new()
        {
            DecryptAsyncCallback = _ =>
                Task.FromResult(QueryMetadataCacheTestCommands.NewPlaintextKey(seed: 53)),
        };
        using SqlCommand command = QueryMetadataCacheTestCommands.NewCachedCommand(provider);
        using SqlConnection connection = command.Connection;

        // Act
        await InvokePrepareForTransparentEncryption(command, isAsync: true);

        // Assert
        Assert.Equal(1, provider.DecryptAsyncCallCount);
        Assert.Equal(0, provider.DecryptCallCount);
        Assert.True(command.Parameters[0].CipherMetadata.IsAlgorithmInitialized());
    }

    /// <summary>
    /// Synchronous execution uses the same preparation sequence without calling async providers.
    /// </summary>
    [Fact]
    public void PrepareForTransparentEncryption_SyncCacheHit_UsesSyncProvider()
    {
        // Arrange
        TestKeyStoreProvider provider = new()
        {
            PlaintextKey = QueryMetadataCacheTestCommands.NewPlaintextKey(seed: 59),
        };
        using SqlCommand command = QueryMetadataCacheTestCommands.NewCachedCommand(provider);
        using SqlConnection connection = command.Connection;

        // Act
        InvokePrepareForTransparentEncryption(command, isAsync: false).GetAwaiter().GetResult();

        // Assert
        Assert.Equal(1, provider.DecryptCallCount);
        Assert.Equal(0, provider.DecryptAsyncCallCount);
        Assert.True(command.Parameters[0].CipherMetadata.IsAlgorithmInitialized());
    }

    /// <summary>
    /// A stale async cache entry falls through to discovery after clearing its cached metadata.
    /// </summary>
    [Fact]
    public async Task PrepareForTransparentEncryption_AsyncCacheHitWithStaleKey_FallsBackToDiscovery()
    {
        // Arrange
        TestKeyStoreProvider provider = new()
        {
            DecryptAsyncCallback = _ =>
                Task.FromException<byte[]>(new ArgumentException("stale key")),
        };
        using SqlCommand command = QueryMetadataCacheTestCommands.NewCachedCommand(provider);
        using SqlConnection connection = command.Connection;

        // Act
        Task preparation = InvokePrepareForTransparentEncryption(command, isAsync: true);

        // Assert
        // The closed connection stops the describe fallback before any network I/O.
        await Assert.ThrowsAsync<InvalidOperationException>(() => preparation);
        Assert.Equal(1, provider.DecryptAsyncCallCount);
        Assert.Null(command.Parameters[0].CipherMetadata);
        Assert.False(SqlQueryMetadataCache.GetInstance().TryGetCachedQueryMetadata(command, out _));
    }

    /// <summary>
    /// Plaintext cached parameters complete without key store calls through the shared path.
    /// </summary>
    [Fact]
    public async Task PrepareForTransparentEncryption_AsyncCacheHitPlaintextOnly_SkipsKeyStore()
    {
        // Arrange
        // Cache the query with a plaintext parameter.
        TestKeyStoreProvider provider = new();
        using SqlCommand command =
            QueryMetadataCacheTestCommands.NewCommandWithCipherMetadata(provider);
        using SqlConnection connection = command.Connection;
        command.Parameters[0].CipherMetadata = null;
        SqlQueryMetadataCache.GetInstance().AddQueryMetadata(
            command, ignoreQueriesWithReturnValueParams: true);

        // Act
        await InvokePrepareForTransparentEncryption(command, isAsync: true);

        // Assert
        Assert.Equal(0, provider.DecryptAsyncCallCount);
        Assert.Equal(0, provider.DecryptCallCount);
        Assert.Null(command.Parameters[0].CipherMetadata);
    }

    /// <summary>
    /// Cached enclave keys are published even when the parameters require no key store calls.
    /// </summary>
    [Fact]
    public async Task PrepareForTransparentEncryption_AsyncCacheHitEnclaveKeys_PublishesKeys()
    {
        // Arrange
        // Cache the query with a plaintext parameter and one enclave key.
        TestKeyStoreProvider provider = new();
        using SqlCommand command =
            QueryMetadataCacheTestCommands.NewCommandWithCipherMetadata(provider);
        using SqlConnection connection = command.Connection;
        command.Parameters[0].CipherMetadata = null;
        command.requiresEnclaveComputations = true;
        command.keysToBeSentToEnclave = new ConcurrentDictionary<int, SqlTceCipherInfoEntry>();
        command.keysToBeSentToEnclave[0] = new SqlTceCipherInfoEntry(0);
        SqlQueryMetadataCache.GetInstance().AddQueryMetadata(
            command, ignoreQueriesWithReturnValueParams: true);
        command.keysToBeSentToEnclave = null;

        // Act
        await InvokePrepareForTransparentEncryption(command, isAsync: true);

        // Assert
        Assert.Equal(0, provider.DecryptAsyncCallCount);
        Assert.Equal(0, provider.DecryptCallCount);
        Assert.NotNull(command.keysToBeSentToEnclave);
        Assert.Single(command.keysToBeSentToEnclave);
    }

    /// <summary>Creates RPC entries without requiring a network connection.</summary>
    /// <param name="count">The number of entries to add.</param>
    /// <returns>A command owned by the test.</returns>
    private static SqlCommand CreateBatchCommand(int count)
    {
        SqlCommand command = new();
        command.SetBatchRPCMode(true, count);
        List<_SqlRPC> entries = GetBatchEntries(command);
        for (int i = 0; i < count; i++)
        {
            entries.Add(new _SqlRPC { batchCommand = new SqlBatchCommand("SELECT 1") });
        }
        command.SetBatchRPCModeReadyToExecute();
        return command;
    }

    /// <summary>Accesses the private RPC list to set up batch state without executing SQL.</summary>
    /// <param name="command">The command initialized in batch mode.</param>
    /// <returns>The command's RPC entries.</returns>
    private static List<_SqlRPC> GetBatchEntries(SqlCommand command) =>
        Assert.IsType<List<_SqlRPC>>(typeof(SqlCommand)
            .GetField("_RPCList", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(command));

    /// <summary>
    /// Creates an already canceled task, as happens when a key store operation is canceled after
    /// the parser state was released.
    /// </summary>
    /// <returns>A canceled task.</returns>
    private static Task CreateCanceledTask()
    {
        TaskCompletionSource<object> completion = new();
        completion.SetCanceled();
        return completion.Task;
    }

    /// <summary>
    /// Probes the query metadata cache and invokes shared preparation without opening a connection.
    /// </summary>
    /// <param name="command">The command whose parameters hit the query metadata cache.</param>
    /// <param name="isAsync">Whether preparation uses async provider calls.</param>
    /// <returns>The completion of encryption preparation.</returns>
    private static Task InvokePrepareForTransparentEncryption(SqlCommand command, bool isAsync)
    {
        MethodInfo probe = typeof(SqlCommand).GetMethod(
            "TryGetCachedQueryMetadata", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Cache probe method not found.");
        object?[] probeArguments = { false, null };
        Assert.True((bool)probe.Invoke(command, probeArguments)!);

        MethodInfo prepare = typeof(SqlCommand).GetMethod(
            "PrepareForTransparentEncryption", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Encryption preparation method not found.");
        return (Task)prepare.Invoke(
            command,
            new object?[]
            {
                probeArguments[1], null, 30, isAsync, false, "ExecuteReader", isAsync,
                CancellationToken.None,
            })!;
    }
}

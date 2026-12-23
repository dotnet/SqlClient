// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.UnitTests.Utilities;
using Microsoft.SqlServer.TDS;
using Microsoft.SqlServer.TDS.Done;
using Microsoft.SqlServer.TDS.EndPoint;
using Microsoft.SqlServer.TDS.Error;
using Microsoft.SqlServer.TDS.Servers;
using Microsoft.SqlServer.TDS.SQLBatch;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests
{
    /// <summary>
    /// Exercises command dispatch while enclave provider operations are genuinely incomplete.
    /// </summary>
    [Collection(SimulatedServerTestCollection.Name)]
    public sealed class SqlCommandEnclaveAsyncTests
    {
        /// <summary>A reader opened during provider I/O prevents resumed preparation from sharing its session.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Prepare_PendingProvider_RevalidatesConnection(bool attestation)
        {
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            fixture.Provider.Attestation = attestation;
            command.SetBatchRPCMode(true, 1);
            command.AddBatchCommand(new SqlBatchCommand("SELECT 1",
                columnEncryptionSetting: SqlCommandColumnEncryptionSetting.Enabled));
            command.SetBatchRPCModeReadyToExecute();
            using ECDiffieHellman key = ECDiffieHellman.Create();
            key.KeySize = 384;
            var parameters = new SqlEnclaveAttestationParameters(1, Array.Empty<byte>(), key);
            Task preparation = PrepareAsync(command, false, CancellationToken.None);
            Assert.False(preparation.IsCompleted);
            using SqlCommand other = new SqlCommand("/* competing reader */", fixture.Connection);
            using (SqlDataReader reader = other.ExecuteReader())
            {
                fixture.Provider.CompleteParameters(parameters);
                await Assert.ThrowsAsync<InvalidOperationException>(() => preparation);
                Assert.False(reader.IsClosed);
            }
            Assert.Equal(0, GetAsyncCount((SqlConnectionInternal)fixture.Connection.InnerConnection));
            Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
            fixture.Provider.CacheHit = true;
            await PrepareAsync(command, false, CancellationToken.None);
            Assert.Equal(-1, await other.ExecuteNonQueryAsync());
        }

        /// <summary>Execution rechecks readers opened while enclave preparation is pending.</summary>
        [Fact]
        public async Task Execute_QueuedPreparation_RevalidatesConnection()
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            fixture.Provider.Attestation = true;

            // Act
            Task execution = command.ExecuteReaderAsync();
            await fixture.Provider.PreparationEntered.Task;
            using SqlCommand other = new SqlCommand("/* competing reader */", fixture.Connection);
            using (SqlDataReader reader = other.ExecuteReader())
            {
                using ECDiffieHellman key = ECDiffieHellman.Create();
                key.KeySize = 384;
                fixture.Provider.CompleteParameters(
                    new SqlEnclaveAttestationParameters(1, Array.Empty<byte>(), key));

                // Assert
                await Assert.ThrowsAsync<InvalidOperationException>(() => execution);
                Assert.False(reader.IsClosed);
            }
            Assert.Equal(0, GetAsyncCount((SqlConnectionInternal)fixture.Connection.InnerConnection));
            Assert.Equal(-1, await other.ExecuteNonQueryAsync());
        }

        /// <summary>Revalidation must not mistake an internal retry's own reservation for a competing command.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Prepare_InternalRetry_PreservesOriginalReservation(bool pending)
        {
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            fixture.Provider.CacheHit = !pending;
            fixture.Provider.Attestation = pending;
            command.SetBatchRPCMode(true, 1);
            command.AddBatchCommand(new SqlBatchCommand("SELECT 1",
                columnEncryptionSetting: SqlCommandColumnEncryptionSetting.Enabled));
            command.SetBatchRPCModeReadyToExecute();
            SqlConnectionInternal inner = (SqlConnectionInternal)fixture.Connection.InnerConnection;
            inner.IncrementAsyncCount();
            SetField(command, "_enclaveRetryConnection", inner);
            try
            {
                Task preparation = PrepareAsync(command, true, CancellationToken.None);
                SetField(command, "_enclaveRetryConnection", null);
                if (pending)
                {
                    Assert.False(preparation.IsCompleted);
                    using ECDiffieHellman key = ECDiffieHellman.Create();
                    key.KeySize = 384;
                    fixture.Provider.CompleteParameters(new SqlEnclaveAttestationParameters(1, Array.Empty<byte>(), key));
                    await preparation;
                }
                else
                {
                    await preparation;
                }
                Assert.Equal(1, GetAsyncCount(inner));
            }
            finally
            {
                SetField(command, "_enclaveRetryConnection", null);
                inner.DecrementAsyncCount();
            }
        }

        /// <summary>A warm, parameterless enclave batch needs no describe round trip.</summary>
        [Fact]
        public async Task Prepare_ParameterlessEnclaveBatch_WarmSessionSkipsDescribe()
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            fixture.Provider.CacheHit = true;
            command.SetBatchRPCMode(true, 2);
            command.AddBatchCommand(new SqlBatchCommand("SELECT 1",
                columnEncryptionSetting: SqlCommandColumnEncryptionSetting.Enabled));
            command.AddBatchCommand(new SqlBatchCommand("SELECT 2",
                columnEncryptionSetting: SqlCommandColumnEncryptionSetting.Enabled));
            command.SetBatchRPCModeReadyToExecute();

            // Act
            await InvokePrepare(command, false, CancellationToken.None);

            // Assert
            Assert.Equal(0, GetAsyncCount((SqlConnectionInternal)fixture.Connection.InnerConnection));
            Assert.Equal(1, fixture.Provider.AsyncCalls);
            Assert.Equal(0, fixture.Provider.SyncCalls);
        }

        /// <summary>
        /// Completed preparation with pending enclave keys must still use the asynchronous reader
        /// continuation, so package keys load through the asynchronous provider API instead of
        /// the caller's thread.
        /// </summary>
        [Fact]
        public async Task ExecuteReaderAsync_PendingEnclaveKeys_LoadsKeysAsync()
        {
            // Arrange
            // A warm session completes preparation inline and seeds a package key that the
            // provider holds pending; its synchronous API throws.
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            command.SetBatchRPCMode(true, 1);
            command.AddBatchCommand(new SqlBatchCommand("SELECT 1",
                columnEncryptionSetting: SqlCommandColumnEncryptionSetting.Enabled));
            command.SetBatchRPCModeReadyToExecute();
            PendingKeyStoreProvider keyProvider = new PendingKeyStoreProvider();
            fixture.Connection.RegisterColumnEncryptionKeyStoreProvidersOnConnection(
                new Dictionary<string, SqlColumnEncryptionKeyStoreProvider>
                {
                    ["PENDING_PACKAGE_KEY"] = keyProvider
                });
            SqlTceCipherInfoEntry entry = new SqlTceCipherInfoEntry(0);
            entry.Add(Guid.NewGuid().ToByteArray(), 42, 7, 1, 3,
                "pending-package-key", "PENDING_PACKAGE_KEY", "RSA_OAEP");
            fixture.Provider.CacheHit = true;
            fixture.Provider.SyncCacheHit = true;
            fixture.Provider.OnCacheHit = () =>
            {
                command.keysToBeSentToEnclave =
                    new ConcurrentDictionary<int, SqlTceCipherInfoEntry>();
                Assert.True(command.keysToBeSentToEnclave.TryAdd(0, entry));
            };
            SqlConnectionInternal inner = (SqlConnectionInternal)fixture.Connection.InnerConnection;

            try
            {
                // Act
                Task<SqlDataReader> operation = command.ExecuteReaderAsync(cancellation.Token);
                await await Task.WhenAny(keyProvider.Entered.Task, operation);

                // Assert
                // The key load reached the asynchronous API and holds the execution pending.
                Assert.False(operation.IsCompleted);
                Assert.Equal(cancellation.Token, keyProvider.Token);

                // Canceling the pending key load releases the execution.
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            }
            finally
            {
                // Cleanup
                keyProvider.Completion.TrySetResult(new byte[32]);
            }

            Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
            Assert.Equal(0, GetAsyncCount(inner));
        }

        /// <summary>
        /// Changing the connection while package keys load must be rejected, and the command must
        /// complete and accept a connection once the key load is released.
        /// </summary>
        [Fact]
        public async Task Execute_PendingPackageKey_ConnectionSetterThrows()
        {
            // Arrange
            // The released execution sends its batch as an RPC.
            using TdsServer server = StartRpcServer();
            using Fixture fixture = new Fixture(server);
            using SqlCommand command = fixture.CreateCommand();
            PendingKeyStoreProvider keyProvider = new PendingKeyStoreProvider();
            Task execution = StartPendingPackageExecution(fixture, command, keyProvider);
            try
            {
                await Bounded(Task.WhenAny(keyProvider.Entered.Task, execution).Unwrap());

                // Act
                Exception error = Record.Exception(() => command.Connection = null);

                // Assert
                // The guard holds while the key store call is pending.
                Assert.IsType<InvalidOperationException>(error);
                Assert.Same(fixture.Connection, command.Connection);
                Assert.True((bool)GetField(command, "_enclaveAttestationInProgress"));

                // Releasing the key lets the original execution finish and clears the guard.
                keyProvider.Completion.SetResult(new byte[32]);
                await Bounded(execution);
                Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
            }
            finally
            {
                // Cleanup
                keyProvider.Completion.TrySetResult(new byte[32]);
            }

            // The completed execution released its reservation, and the command can be rebound
            // once the guard is released.
            Assert.Equal(
                0, GetAsyncCount((SqlConnectionInternal)fixture.Connection.InnerConnection));
            command.Connection = fixture.Connection;
            Assert.Same(fixture.Connection, command.Connection);
        }

        /// <summary>
        /// An overlapping execution of the same command while package keys load must be rejected,
        /// and the original execution must still complete.
        /// </summary>
        [Fact]
        public async Task Execute_PendingPackageKey_SecondExecutionThrows()
        {
            // Arrange
            // The released execution sends its batch as an RPC.
            using TdsServer server = StartRpcServer();
            using Fixture fixture = new Fixture(server);
            using SqlCommand command = fixture.CreateCommand();
            PendingKeyStoreProvider keyProvider = new PendingKeyStoreProvider();
            Task execution = StartPendingPackageExecution(fixture, command, keyProvider);
            try
            {
                await Bounded(Task.WhenAny(keyProvider.Entered.Task, execution).Unwrap());

                // Act
                Task<SqlDataReader> second = command.ExecuteReaderAsync();

                // Assert
                // The overlapping execution fails without disturbing the pending one. Bound the
                // wait so an unguarded second execution blocked on the key fails instead of hanging.
                Assert.Same(
                    second, await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(30))));
                await Assert.ThrowsAsync<InvalidOperationException>(() => second);
                Assert.False(execution.IsCompleted);

                // Releasing the key lets the original execution finish.
                keyProvider.Completion.SetResult(new byte[32]);
                await Bounded(execution);
                Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
            }
            finally
            {
                // Cleanup
                keyProvider.Completion.TrySetResult(new byte[32]);
            }

            // The completed execution released its reservation, and the rejected one took none.
            Assert.Equal(
                0, GetAsyncCount((SqlConnectionInternal)fixture.Connection.InnerConnection));
        }

        /// <summary>
        /// Switching the connection's database while package keys load must stop the execution,
        /// because the keys and metadata were prepared for the original database.
        /// </summary>
        [Fact]
        public async Task Execute_PendingPackageKey_DatabaseChangeThrows()
        {
            // Arrange
            // The server answers USE batches so ChangeDatabase moves the client.
            TdsServerArguments arguments = new TdsServerArguments();
            using TdsServer server =
                new TdsServer(new UseDatabaseQueryEngine(arguments), arguments);
            server.Start();
            using Fixture fixture = new Fixture(server);
            using SqlCommand command = fixture.CreateCommand();
            PendingKeyStoreProvider keyProvider = new PendingKeyStoreProvider();
            Task execution = StartPendingPackageExecution(fixture, command, keyProvider);
            try
            {
                await Bounded(Task.WhenAny(keyProvider.Entered.Task, execution).Unwrap());
                fixture.Connection.ChangeDatabase("OtherDatabase");
                Assert.Equal("OtherDatabase", fixture.Connection.Database);

                // Act
                keyProvider.Completion.SetResult(new byte[32]);

                // Assert
                InvalidOperationException error =
                    await Assert.ThrowsAsync<InvalidOperationException>(() => execution);
                Assert.Equal(
                    SQL.CannotModifyPropertyAsyncOperationInProgress(
                        nameof(SqlConnection.Database)).Message,
                    error.Message);
                Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
                Assert.Equal(
                    0, GetAsyncCount((SqlConnectionInternal)fixture.Connection.InnerConnection));
            }
            finally
            {
                // Cleanup
                keyProvider.Completion.TrySetResult(new byte[32]);
            }
        }

        /// <summary>
        /// A transaction begun on the connection while package keys load must stop execution of
        /// a command that is not bound to it, and leave the command reusable.
        /// </summary>
        [Fact]
        public async Task Execute_PendingPackageKey_BeginTransactionThrows()
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            PendingKeyStoreProvider keyProvider = new PendingKeyStoreProvider();
            Task execution = StartPendingPackageExecution(fixture, command, keyProvider);
            SqlConnectionInternal inner = (SqlConnectionInternal)fixture.Connection.InnerConnection;
            try
            {
                await Bounded(Task.WhenAny(keyProvider.Entered.Task, execution).Unwrap());

                // The simulated server has no transaction manager, so record the API
                // transaction directly on the idle session.
                SqlTransaction transaction = new SqlTransaction(
                    inner, fixture.Connection, IsolationLevel.ReadCommitted, null);
                inner.Parser.CurrentTransaction = transaction.InternalTransaction;

                // Act
                keyProvider.Completion.SetResult(new byte[32]);

                // Assert
                InvalidOperationException error =
                    await Assert.ThrowsAsync<InvalidOperationException>(() => execution);
                Assert.Equal(
                    ADP.TransactionRequired(nameof(SqlCommand.BeginExecuteReader)).Message,
                    error.Message);
                Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
                Assert.Equal(0, GetAsyncCount(inner));

                // The command accepts the transaction once the failed execution released it.
                command.Transaction = transaction;
                Assert.Same(transaction, command.Transaction);
            }
            finally
            {
                // Cleanup
                // Detach the recorded transaction so closing the connection sends no rollback.
                keyProvider.Completion.TrySetResult(new byte[32]);
                inner.Parser.CurrentTransaction = null;
            }
        }

        /// <summary>
        /// Starts asynchronous execution of a parameterless enclave batch whose warm session needs
        /// a package key that the given provider holds pending, and returns the execution task.
        /// </summary>
        private static Task<SqlDataReader> StartPendingPackageExecution(
            Fixture fixture, SqlCommand command, PendingKeyStoreProvider keyProvider)
        {
            command.SetBatchRPCMode(true, 1);
            command.AddBatchCommand(new SqlBatchCommand("SELECT 1",
                columnEncryptionSetting: SqlCommandColumnEncryptionSetting.Enabled));
            command.SetBatchRPCModeReadyToExecute();
            fixture.Connection.RegisterColumnEncryptionKeyStoreProvidersOnConnection(
                new Dictionary<string, SqlColumnEncryptionKeyStoreProvider>
                {
                    ["PENDING_PACKAGE_KEY"] = keyProvider
                });
            SqlTceCipherInfoEntry entry = new SqlTceCipherInfoEntry(0);
            entry.Add(Guid.NewGuid().ToByteArray(), 42, 7, 1, 3,
                "pending-package-key", "PENDING_PACKAGE_KEY", "RSA_OAEP");
            fixture.Provider.CacheHit = true;
            fixture.Provider.SyncCacheHit = true;
            fixture.Provider.OnCacheHit = () =>
            {
                command.keysToBeSentToEnclave = new ConcurrentDictionary<int, SqlTceCipherInfoEntry>();
                Assert.True(command.keysToBeSentToEnclave.TryAdd(0, entry));
            };
            return command.ExecuteReaderAsync();
        }

        /// <summary>Starts a server that answers RPC batches with an empty result.</summary>
        private static TdsServer StartRpcServer()
        {
            TdsServerArguments arguments = new TdsServerArguments();
            TdsServer server = new TdsServer(new RpcQueryEngine(arguments), arguments);
            server.Start();
            return server;
        }

        /// <summary>Waits for a task, failing instead of hanging if it does not complete.</summary>
        private static async Task Bounded(Task task)
        {
            Assert.Same(task, await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30))));
            await task;
        }

        /// <summary>Independent fixtures must not share mutated options even when their server endpoint matches.</summary>
        [Fact]
        public void Fixture_SharedEndpoint_IsolatesConnectionOptions()
        {
            using TdsServer server = new TdsServer();
            server.Start();
            using Fixture first = new Fixture(server);
            using Fixture second = new Fixture(server);
            Assert.NotSame(first.Connection.ConnectionOptions, second.Connection.ConnectionOptions);
            Assert.Equal(ConnectionState.Open, second.Connection.State);
        }

        /// <summary>No-work preparation reserves the connection before waiting for its response.</summary>
        [Fact]
        public async Task ExecuteReaderAsync_NonEnclaveWithoutParameters_ReservesConnection()
        {
            // Arrange
            using ManualResetEventSlim responseGate = new ManualResetEventSlim(false);
            TdsServerArguments arguments = new TdsServerArguments();
            GatedQueryEngine engine = new GatedQueryEngine(arguments, responseGate);
            using TdsServer server = new TdsServer(engine, arguments);
            server.Start();
            using Fixture fixture = new Fixture(server);
            using SqlCommand command = fixture.CreateCommand();
            typeof(SqlConnectionOptions).GetField("_enclaveAttestationUrl", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(fixture.Connection.ConnectionOptions, null);
            typeof(SqlConnectionOptions).GetField("_attestationProtocol", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(fixture.Connection.ConnectionOptions, SqlConnectionAttestationProtocol.NotSpecified);
            Task<SqlDataReader> operation;
            try
            {
                // Act
                operation = command.ExecuteReaderAsync();
                Assert.False(operation.IsCompleted);
                await engine.RequestEntered.Task;

                // Assert
                Assert.Equal(1, GetAsyncCount((SqlConnectionInternal)fixture.Connection.InnerConnection));
                using SqlCommand other = new SqlCommand("SELECT 1", fixture.Connection);
                Assert.Throws<InvalidOperationException>(() => other.ExecuteNonQuery());
            }
            finally
            {
                // Cleanup
                responseGate.Set();
            }
            using SqlDataReader reader = await operation;
            Assert.Equal(0, reader.FieldCount);
            Assert.False(await reader.ReadAsync());
            Assert.Equal(0, fixture.Provider.AsyncCalls);
            Assert.Equal(0, fixture.Provider.SyncCalls);
        }

        /// <summary>Write and pre-write reconnect failures release only a reservation they actually acquired.</summary>
        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, false)]
        [InlineData(false, false, true)]
        [InlineData(false, true, true)]
        [InlineData(true, false, true)]
        [InlineData(true, true, true)]
        public async Task DescribeSetup_Failure_ReleasesReservation(bool cancel, bool closeConnection, bool writeStarted)
        {
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            SqlConnectionInternal inner = (SqlConnectionInternal)fixture.Connection.InnerConnection;
            if (writeStarted)
            {
                inner.IncrementAsyncCount();
                SetField(command, "_describeParameterEncryptionConnection", inner);
            }
            var write = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task setup = writeStarted
                ? Invoke(command, "RunExecuteReaderTdsSetupContinuation",
                    RunBehavior.ReturnImmediately, null, null, write.Task, true)
                : write.Task;
            Task completion = Invoke(command, "CompleteParameterEncryptionAsync",
                setup, null, null, true, false, CancellationToken.None);
            Assert.Equal(writeStarted ? 1 : 0, GetAsyncCount(inner));
            if (closeConnection)
            {
                fixture.Connection.Close();
            }
            if (cancel)
            {
                write.SetCanceled();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
                Assert.True(completion.IsCanceled);
            }
            else
            {
                write.SetException(fixture.Provider.Error);
                Assert.Same(fixture.Provider.Error,
                    await Assert.ThrowsAsync<InvalidOperationException>(() => completion));
            }
            Assert.Equal(0, GetAsyncCount(inner));
        }

        /// <summary>A delayed reader registration must not expose the connection to another command.</summary>
        [Fact]
        public async Task DescribeCompletion_DelayedRegistration_KeepsConnectionReserved()
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlCommand command = new SqlCommand("/* empty describe response */", fixture.Connection);
            SqlConnectionInternal inner = (SqlConnectionInternal)fixture.Connection.InnerConnection;
            object[] arguments =
            {
                CommandBehavior.Default, RunBehavior.ReturnImmediately, true, true, 30, null,
                true, false, null, false
            };
            SqlDataReader reader = (SqlDataReader)typeof(SqlCommand)
                .GetMethod("RunExecuteReaderTds", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(command, arguments);
            if (arguments[5] is Task write)
            {
                await write;
            }
            SetField(command, "_describeParameterEncryptionConnection", inner);
            SetField(command, "_rpcArrayOf1", new[] { new _SqlRPC() });
            Assert.NotNull(GetField(command, "_stateObj"));
            object gate = typeof(DbReferenceCollection)
                .GetField("_itemLock", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(inner.ReferenceCollection);
            Task completion;
            Exception reservationFailure;
            // Act
            lock (gate)
            {
                completion = Invoke(command, "CompleteParameterEncryptionAsync",
                    null, reader, null, true, false, CancellationToken.None);
                reservationFailure = Record.Exception(() =>
                {
                    Assert.True(SpinWait.SpinUntil(
                        () => reader.IsInitialized || completion.IsCompleted,
                        TimeSpan.FromSeconds(10)), "The completion worker did not reach reader registration.");
                    // Assert
                    Assert.False(completion.IsCompleted);
                    Assert.Equal(1, GetAsyncCount(inner));
                    using SqlCommand other = new SqlCommand("SELECT 1", fixture.Connection);
                    Assert.Throws<InvalidOperationException>(() => other.ExecuteNonQuery());
                });
            }
            await completion;
            Assert.Null(reservationFailure);
            Assert.Equal(0, GetAsyncCount(inner));
            using SqlCommand reusable = new SqlCommand("/* reuse empty batch */", fixture.Connection);
            Assert.Equal(-1, await reusable.ExecuteNonQueryAsync());
        }

        /// <summary>Reads the connection reservation count without affecting production ownership.</summary>
        private static int GetAsyncCount(SqlConnectionInternal inner) =>
            (int)typeof(SqlConnectionInternal).GetField("_asyncCommandCount",
                BindingFlags.NonPublic | BindingFlags.Instance).GetValue(inner);

        /// <summary>
        /// Every task-based execution API forwards cancellation and provider failures without blocking.
        /// </summary>
        [Theory]
        [InlineData(0, false, false)]
        [InlineData(1, false, false)]
        [InlineData(2, false, false)]
        [InlineData(3, false, false)]
        [InlineData(0, true, false)]
        [InlineData(1, true, false)]
        [InlineData(2, true, false)]
        [InlineData(3, true, false)]
        [InlineData(0, false, true)]
        [InlineData(1, false, true)]
        [InlineData(2, false, true)]
        [InlineData(3, false, true)]
        [InlineData(0, true, true)]
        [InlineData(1, true, true)]
        [InlineData(2, true, true)]
        [InlineData(3, true, true)]
        public async Task ExecuteAsync_PendingProvider_PropagatesCompletion(int api, bool attestation, bool cancel)
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            fixture.Provider.Attestation = attestation;

            // Act
            Task operation = ExecuteAsync(command, api, cancellation.Token);

            await fixture.Provider.PreparationEntered.Task;

            // Assert
            Assert.False(operation.IsCompleted);
            Assert.Equal(cancellation.Token, fixture.Provider.Token);
            Assert.Throws<InvalidOperationException>(() => command.Connection = null);
            await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteNonQueryAsync());
            Assert.Equal(0, fixture.Provider.SyncCalls);
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
                Assert.True(operation.IsCanceled);
            }
            else
            {
                fixture.Provider.Fail();
                Assert.Same(fixture.Provider.Error, await Assert.ThrowsAsync<InvalidOperationException>(() => operation));
            }

            // The same command must be reusable after provider failure or cancellation.
            fixture.Provider.Reset();
            Task retry = ExecuteAsync(command, api, CancellationToken.None);
            await fixture.Provider.PreparationEntered.Task;
            Assert.False(retry.IsCompleted);
            fixture.Provider.Fail();
            Assert.Same(fixture.Provider.Error, await Assert.ThrowsAsync<InvalidOperationException>(() => retry));
        }

        /// <summary>
        /// APM entry points also use provider async overrides, even without a caller token.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task BeginExecute_PendingLookup_UsesAsyncProvider(int api)
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();

            // Act
            IAsyncResult result = api switch
            {
                0 => command.BeginExecuteReader(),
                1 => command.BeginExecuteNonQuery(),
                _ => command.BeginExecuteXmlReader()
            };
            await fixture.Provider.PreparationEntered.Task;

            // Assert
            Assert.False(result.IsCompleted);
            fixture.Provider.Fail();
            Assert.Same(fixture.Provider.Error,
                await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)result));
            Assert.Same(fixture.Provider.Error, Assert.Throws<InvalidOperationException>(() =>
            {
                switch (api)
                {
                    case 0:
                        command.EndExecuteReader(result);
                        break;
                    case 1:
                        command.EndExecuteNonQuery(result);
                        break;
                    default:
                        command.EndExecuteXmlReader(result);
                        break;
                }
            }));
            Assert.Equal(0, fixture.Provider.SyncCalls);
        }

        /// <summary>
        /// A failed async setup must release its cancellation registration before command reuse.
        /// </summary>
        [Theory]
        [InlineData(0, false)]
        [InlineData(0, true)]
        [InlineData(1, false)]
        [InlineData(1, true)]
        [InlineData(2, false)]
        [InlineData(2, true)]
        [InlineData(3, false)]
        [InlineData(3, true)]
        public async Task ExecuteAsync_SetupFailure_DoesNotRetainCancellation(int api, bool closedConnection)
        {
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            using SqlConnection unopenedConnection = new SqlConnection();
            using CancellationTokenSource firstCancellation = new CancellationTokenSource();
            command.Connection = closedConnection ? unopenedConnection : null;
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => ExecuteAsync(command, api, firstCancellation.Token));
            command.Connection = fixture.Connection;
            Task operation = ExecuteAsync(command, api, CancellationToken.None);
            Assert.False(operation.IsCompleted);
            firstCancellation.Cancel();
            Assert.False((bool)GetField(command, "_pendingCancel"));
            fixture.Provider.Fail();
            Assert.Same(fixture.Provider.Error,
                await Assert.ThrowsAsync<InvalidOperationException>(() => operation));
        }

        /// <summary>
        /// Batched execution shares enclave lookup and caller cancellation with standalone commands.
        /// </summary>
        [Theory]
        [InlineData(0, false)]
        [InlineData(1, false)]
        [InlineData(2, false)]
        [InlineData(0, true)]
        [InlineData(1, true)]
        [InlineData(2, true)]
        public async Task ExecuteBatchAsync_PendingLookup_PropagatesCompletion(int api, bool cancel)
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlBatch batch = new SqlBatch { Connection = fixture.Connection };
            batch.BatchCommands.Add(new SqlBatchCommand("SELECT 1",
                columnEncryptionSetting: SqlCommandColumnEncryptionSetting.Enabled));
            batch.BatchCommands.Add(new SqlBatchCommand("SELECT 2",
                columnEncryptionSetting: SqlCommandColumnEncryptionSetting.Enabled));
            using CancellationTokenSource cancellation = new CancellationTokenSource();

            // Act
            Task operation = api switch
            {
                0 => batch.ExecuteReaderAsync(cancellation.Token),
                1 => batch.ExecuteNonQueryAsync(cancellation.Token),
                _ => batch.ExecuteScalarAsync(cancellation.Token)
            };
            await fixture.Provider.PreparationEntered.Task;

            // Assert
            Assert.False(operation.IsCompleted);
            Assert.Equal(cancellation.Token, fixture.Provider.Token);
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            }
            else
            {
                fixture.Provider.Fail();
                Assert.Same(fixture.Provider.Error,
                    await Assert.ThrowsAsync<InvalidOperationException>(() => operation));
            }
            Assert.Equal(0, fixture.Provider.SyncCalls);
        }

        /// <summary>
        /// Synchronous commands retain synchronous enclave lookup and its original exception.
        /// </summary>
        [Fact]
        public void ExecuteScalar_UsesSynchronousProvider()
        {
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            Assert.Same(fixture.Provider.Error, Assert.Throws<InvalidOperationException>(() => command.ExecuteScalar()));
            Assert.Equal(1, fixture.Provider.SyncCalls);
            Assert.Equal(0, fixture.Provider.AsyncCalls);
        }

        /// <summary>
        /// Session creation and invalidation await provider completion and preserve cancellation and failures.
        /// </summary>
        [Theory]
        [InlineData(true, 0)]
        [InlineData(true, 1)]
        [InlineData(true, 2)]
        [InlineData(false, 0)]
        [InlineData(false, 1)]
        [InlineData(false, 2)]
        public async Task SessionOperation_AwaitsProvider(bool create, int outcome)
        {
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            using ECDiffieHellman key = ECDiffieHellman.Create();
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            fixture.Provider.SessionOperation = true;
            SqlEnclaveAttestationParameters parameters = new SqlEnclaveAttestationParameters(1, Array.Empty<byte>(), key);
            SetField(command, "enclaveAttestationParameters", parameters);
            SetField(command, "enclavePackage", new EnclavePackage(Array.Empty<byte>(), fixture.Provider.Session));
            Task operation = create
                ? command.CreateEnclaveSession(new byte[] { 1 }, isRetry: true, isAsync: true, cancellation.Token).AsTask()
                : Invoke(command, "InvalidateEnclaveSessionAsync", cancellation.Token);

            Assert.False(operation.IsCompleted);
            Assert.Equal(cancellation.Token, fixture.Provider.Token);
            Assert.Equal(0, fixture.Provider.SyncCalls);
            if (outcome == 0)
            {
                fixture.Provider.CompleteSessionOperation();
                await operation;
                if (create)
                {
                    Assert.Null(GetField(command, "enclaveAttestationParameters"));
                }
            }
            else if (outcome == 1)
            {
                fixture.Provider.FailSessionOperation();
                Assert.Same(fixture.Provider.Error,
                    await Assert.ThrowsAsync<InvalidOperationException>(() => operation));
                Assert.Same(parameters, GetField(command, "enclaveAttestationParameters"));
            }
            else
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
                Assert.Same(parameters, GetField(command, "enclaveAttestationParameters"));
            }
        }

        /// <summary>
        /// A warm lookup skips attestation preparation and does not lose provider custom data.
        /// </summary>
        [Fact]
        public async Task PrepareEnclaveAttestation_AsyncCacheHit_PreservesCustomData()
        {
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            fixture.Provider.CacheHit = true;
            Task<byte[]> operation = PrepareAttestationAsync(command, true, cancellation.Token);
            Assert.Null(await operation);
            Assert.Same(fixture.Provider.CustomData, GetField(command, "customData"));
            Assert.Equal(fixture.Provider.CustomData.Length, GetField(command, "customDataLength"));
            Assert.Equal(cancellation.Token, fixture.Provider.Token);
            Assert.Equal(0, fixture.Provider.SyncCalls);
        }

        /// <summary>
        /// Dispatched package failures await invalidation before retrying and release command state on failure.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ExecuteReaderAsync_DispatchedEnclaveRetry_AbortsCleanly(bool retryPreparation, bool cancel)
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommandWithExpiredEnclaveSession();
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            SqlConnectionInternal inner = (SqlConnectionInternal)fixture.Connection.InnerConnection;

            // Act
            Task<SqlDataReader> operation = command.ExecuteReaderAsync(cancellation.Token);

            await Task.WhenAny(fixture.Provider.Entered.Task, operation);

            // Assert
            Assert.True(fixture.Provider.Entered.Task.IsCompleted);
            Assert.False(operation.IsCompleted);
            Assert.True((bool)GetField(command, "_enclaveAttestationInProgress"));
            Assert.Throws<InvalidOperationException>(() => command.Connection = null);
            // Record an API transaction locally; the simulated server has no transaction manager.
            using (SqlTransaction transaction = new SqlTransaction(
                inner, fixture.Connection, IsolationLevel.ReadCommitted, null))
            {
                inner.Parser.CurrentTransaction = transaction.InternalTransaction;
                try
                {
                    Assert.Throws<InvalidOperationException>(() => command.Transaction = transaction);
                }
                finally
                {
                    transaction.InternalTransaction.Completed(TransactionState.Committed);
                }
            }
            Assert.Throws<InvalidOperationException>(() => command.ExecuteReader());
            await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteReaderAsync());
            Assert.Equal(1, fixture.Provider.AsyncCalls);
            Assert.Equal(1, fixture.Provider.SyncCalls);
            Assert.Equal(cancellation.Token, fixture.Provider.Token);
            Assert.False(fixture.Provider.RetryLookupEntered.Task.IsCompleted);
            Assert.Null(GetField(command, "_stateObj"));
            Assert.Equal(0, GetAsyncCount(inner));

            if (retryPreparation)
            {
                fixture.Provider.CacheHit = false;
                fixture.Provider.CompleteSessionOperation();
                await await Task.WhenAny(fixture.Provider.RetryLookupEntered.Task, operation);
                Assert.False(operation.IsCompleted);
                Assert.True((bool)GetField(command, "_enclaveAttestationInProgress"));
                Assert.Throws<InvalidOperationException>(() => command.Connection = null);
                Assert.Equal(2, fixture.Provider.AsyncCalls);
                Assert.Equal(cancellation.Token, fixture.Provider.Token);
            }

            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            }
            else
            {
                if (retryPreparation)
                {
                    fixture.Provider.Fail();
                }
                else
                {
                    fixture.Provider.FailSessionOperation();
                }
                Assert.Same(fixture.Provider.Error,
                    await Assert.ThrowsAsync<InvalidOperationException>(() => operation));
            }

            Assert.Equal(retryPreparation ? 2 : 1, fixture.Provider.AsyncCalls);
            Assert.Equal(1, fixture.Provider.SyncCalls);
            Assert.Null(GetField(command, "_stateObj"));
            Assert.Null(GetField(command, "_enclaveRetryConnection"));
            Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
            Assert.False((bool)GetField(command, "_internalEndExecuteInitiated"));
            Assert.Equal(0, GetAsyncCount(inner));
            using SqlCommand reusable = new SqlCommand("/* reuse after dispatched enclave retry */", fixture.Connection);
            Assert.Equal(-1, await reusable.ExecuteNonQueryAsync());
            Assert.Equal(0, GetAsyncCount(inner));
        }

        /// <summary>
        /// Async execution moves the remaining synchronous package provider call off the caller,
        /// without dispatching the preceding async preparation.
        /// </summary>
        [Fact]
        public async Task ExecuteReaderAsync_SynchronousPackageProvider_RunsOffCaller()
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommandWithExpiredEnclaveSession();
            int callerThread = Environment.CurrentManagedThreadId;
            bool invoking = true;
            bool ranInline = false;
            fixture.Provider.OnSyncLookup = () =>
                ranInline = invoking && Environment.CurrentManagedThreadId == callerThread;

            // Act
            Task<SqlDataReader> operation;
            try
            {
                operation = command.ExecuteReaderAsync();
            }
            finally
            {
                invoking = false;
            }
            await Task.WhenAny(fixture.Provider.Entered.Task, operation);
            Assert.True(fixture.Provider.Entered.Task.IsCompleted);
            fixture.Provider.FailSessionOperation();

            // Assert
            Assert.Same(fixture.Provider.Error,
                await Assert.ThrowsAsync<InvalidOperationException>(() => operation));
            Assert.Equal(1, fixture.Provider.SyncCalls);
            Assert.False(ranInline);
            Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
        }

        /// <summary>
        /// A package failure during the setup retry ends the operation instead of being retried
        /// again by the separate read-stage completion handler.
        /// </summary>
        [Fact]
        public async Task ExecuteReaderAsync_RetryPackageFailure_DoesNotRetryAgain()
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommandWithExpiredEnclaveSession();

            // Act
            Task<SqlDataReader> operation = command.ExecuteReaderAsync();
            await Task.WhenAny(fixture.Provider.Entered.Task, operation);
            Assert.True(fixture.Provider.Entered.Task.IsCompleted);
            fixture.Provider.CompleteSessionOperation();

            // Assert
            await Assert.ThrowsAsync<EnclaveDelegate.RetryableEnclaveQueryExecutionException>(
                () => operation);
            Assert.Equal(2, fixture.Provider.AsyncCalls);
            Assert.Equal(2, fixture.Provider.SyncCalls);
            Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
            Assert.Equal(0, GetAsyncCount((SqlConnectionInternal)fixture.Connection.InnerConnection));
            command.Connection = null;
        }

        /// <summary>
        /// XML Begin/End observes the retry's outcome when dispatched package generation fails,
        /// rather than ending the failed first attempt while the retry is still preparing.
        /// </summary>
        [Fact]
        public async Task BeginExecuteXmlReader_PackageFailure_ReturnsRetryOutcome()
        {
            // Arrange
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommandWithExpiredEnclaveSession();

            // Act
            IAsyncResult operation = command.BeginExecuteXmlReader();
            await Task.WhenAny(fixture.Provider.Entered.Task, (Task)operation);
            Assert.True(fixture.Provider.Entered.Task.IsCompleted);
            fixture.Provider.CacheHit = false;
            fixture.Provider.CompleteSessionOperation();
            await fixture.Provider.PreparationEntered.Task;
            fixture.Provider.Fail();

            // Assert
            Assert.Same(fixture.Provider.Error,
                await Assert.ThrowsAsync<InvalidOperationException>(() => (Task)operation));
            Assert.Same(fixture.Provider.Error,
                Assert.Throws<InvalidOperationException>(() => command.EndExecuteXmlReader(operation)));
            Assert.Equal(2, fixture.Provider.AsyncCalls);
            Assert.Equal(0, GetAsyncCount((SqlConnectionInternal)fixture.Connection.InnerConnection));
            Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
        }

        /// <summary>
        /// An XML execution whose first response reports an invalid enclave session stays
        /// pending until the internal retry finishes, and then reports the retry's outcome.
        /// </summary>
        [Fact]
        public async Task BeginExecuteXmlReader_InvalidEnclaveSession_CompletesWithRetry()
        {
            // Arrange
            // The first query reports an invalid enclave session, which the internal End retries.
            // The retried query waits on a gate, then fails with a distinct error.
            using ManualResetEventSlim retryGate = new ManualResetEventSlim(false);
            TdsServerArguments arguments = new TdsServerArguments();
            RetryQueryEngine engine = new RetryQueryEngine(arguments, retryGate);
            using TdsServer server = new TdsServer(engine, arguments);
            server.Start();
            using Fixture fixture = new Fixture(server);
            using SqlCommand command = fixture.CreateCommand();
            fixture.Provider.CacheHit = true;
            SqlConnectionInternal inner = (SqlConnectionInternal)fixture.Connection.InnerConnection;

            // Act
            IAsyncResult result;
            bool completedDuringRetry;
            try
            {
                result = command.BeginExecuteXmlReader();
                Assert.True(engine.RetryEntered.Wait(TimeSpan.FromSeconds(30)));
                completedDuringRetry = result.IsCompleted;
            }
            finally
            {
                retryGate.Set();
            }

            // Assert
            // The caller observes only the retry's outcome. The retry skips the internal End,
            // so its task completes when the response arrives and End reports the error.
            Assert.False(completedDuringRetry);
            await (Task)result;
            Assert.Equal(
                RetryQueryEngine.RetryErrorNumber,
                Assert.Throws<SqlException>(() => command.EndExecuteXmlReader(result)).Number);

            // Command and connection state are released, so both remain usable.
            Assert.Null(GetField(command, "_stateObj"));
            Assert.Null(GetField(command, "_enclaveRetryConnection"));
            Assert.False((bool)GetField(command, "_internalEndExecuteInitiated"));
            Assert.Equal(0, GetAsyncCount(inner));
            using SqlCommand reusable =
                new SqlCommand("/* reuse after XML enclave retry */", fixture.Connection);
            Assert.Equal(-1, await reusable.ExecuteNonQueryAsync());
            Assert.Equal(0, GetAsyncCount(inner));
        }

        /// <summary>
        /// The command retry cannot start before invalidation completes, and must not start after failure or cancellation.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task Retry_AwaitsInvalidationBeforeRestarting(int outcome)
        {
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            SetField(command, "enclavePackage", new EnclavePackage(Array.Empty<byte>(), fixture.Provider.Session));
            typeof(SqlCommand).GetMethod("GetStateObject", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(command, new object[] { null });
            SqlConnectionInternal inner = (SqlConnectionInternal)fixture.Connection.InnerConnection;
            inner.IncrementAsyncCount();
            var local = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var global = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            int retries = 0;
            Func<SqlCommand, IAsyncResult, bool, string, object> end =
                (cmd, result, internalEnd, name) =>
                    throw new EnclaveDelegate.RetryableEnclaveQueryExecutionException("Retry", null);
            Func<SqlCommand, CommandBehavior, AsyncCallback, object, int, bool, bool, IAsyncResult> retry =
                (cmd, behavior, callback, state, timeout, isRetry, asyncWrite) =>
                {
                    // Like a real retry, take a reservation for End.
                    retries++;
                    inner.IncrementAsyncCount();
                    return Task.FromResult<object>(null);
                };
            typeof(SqlCommand).GetMethod("CreateLocalCompletionTask", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(command, new object[]
                {
                    CommandBehavior.Default, null, 30, false, true, global, local, end, retry,
                    nameof(SqlCommand.EndExecuteReader), ADP.TimerCurrent(), cancellation.Token
                });
            local.SetResult(null);
            await await Task.WhenAny(fixture.Provider.Entered.Task, global.Task);
            Assert.False(global.Task.IsCompleted);
            Assert.Equal(0, retries);
            Assert.Equal(cancellation.Token, fixture.Provider.Token);
            if (outcome == 0)
            {
                fixture.Provider.CompleteSessionOperation();
                await global.Task;
                Assert.Equal(1, retries);
                // Only the retry's reservation remains for End.
                Assert.Equal(1, GetAsyncCount(inner));
                inner.DecrementAsyncCount();
            }
            else if (outcome == 1)
            {
                fixture.Provider.FailSessionOperation();
                Assert.Same(fixture.Provider.Error,
                    await Assert.ThrowsAsync<InvalidOperationException>(() => global.Task));
                Assert.Equal(0, retries);
            }
            else
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => global.Task);
                Assert.Equal(0, retries);
            }
            Assert.Equal(0, fixture.Provider.SyncCalls);
            Assert.Equal(0, typeof(SqlConnectionInternal).GetField("_asyncCommandCount", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(inner));
        }

        /// <summary>Retry preparation failures release the retained reservation after successful invalidation.</summary>
        [Theory]
        [InlineData(0, false)]
        [InlineData(0, true)]
        [InlineData(1, false)]
        [InlineData(1, true)]
        [InlineData(2, false)]
        [InlineData(2, true)]
        public async Task Retry_PreparationAborts_ReleasesOriginalReservation(int stage, bool cancel)
        {
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            using ECDiffieHellman key = ECDiffieHellman.Create();
            SetField(command, "enclaveAttestationParameters",
                new SqlEnclaveAttestationParameters(1, Array.Empty<byte>(), key));
            SetField(command, "enclavePackage", new EnclavePackage(Array.Empty<byte>(), fixture.Provider.Session));
            typeof(SqlCommand).GetMethod("GetStateObject", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(command, new object[] { null });
            SqlConnectionInternal inner = (SqlConnectionInternal)fixture.Connection.InnerConnection;
            inner.IncrementAsyncCount();
            var local = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var global = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var retryEntered = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<SqlCommand, IAsyncResult, bool, string, object> end =
                (cmd, result, internalEnd, name) =>
                    throw new EnclaveDelegate.RetryableEnclaveQueryExecutionException("Retry", null);
            Func<SqlCommand, CommandBehavior, AsyncCallback, object, int, bool, bool, IAsyncResult> retry =
                (cmd, behavior, callback, state, timeout, isRetry, asyncWrite) => RetryPreparationAsync();
            typeof(SqlCommand).GetMethod("CreateLocalCompletionTask", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(command, new object[]
                {
                    CommandBehavior.Default, null, 30, false, true, global, local, end, retry,
                    nameof(SqlCommand.EndExecuteReader), ADP.TimerCurrent(), cancellation.Token
                });
            local.SetResult(null);
            await await Task.WhenAny(fixture.Provider.Entered.Task, global.Task);
            Assert.False(global.Task.IsCompleted);
            fixture.Provider.CompleteSessionOperation();
            await await Task.WhenAny(retryEntered.Task, global.Task);
            Assert.False(global.Task.IsCompleted);
            Assert.Equal(1, GetAsyncCount(inner));
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => global.Task);
                Assert.Throws<TaskCanceledException>(() => command.EndExecuteReaderAsync(global.Task));
            }
            else
            {
                if (stage == 2)
                {
                    fixture.Provider.FailSessionOperation();
                }
                else
                {
                    fixture.Provider.Fail();
                }
                Assert.Same(fixture.Provider.Error,
                    await Assert.ThrowsAsync<InvalidOperationException>(() => global.Task));
            }
            Assert.Equal(0, GetAsyncCount(inner));
            Assert.False((bool)GetField(command, "_internalEndExecuteInitiated"));
            Assert.Null(GetField(command, "_enclaveRetryConnection"));
            Assert.False((bool)GetField(command, "_enclaveAttestationInProgress"));
            using SqlCommand reusable = new SqlCommand("/* reuse after retry preparation */", fixture.Connection);
            Assert.Equal(-1, await reusable.ExecuteNonQueryAsync());
            Assert.Equal(0, GetAsyncCount(inner));

            async Task<object> RetryPreparationAsync()
            {
                fixture.Provider.ResetSessionOperation();
                fixture.Provider.SessionOperation = stage == 2;
                fixture.Provider.Attestation = stage == 1;
                Task preparation = stage == 2
                    ? command.CreateEnclaveSession(new byte[] { 1 }, isRetry: true, isAsync: true, cancellation.Token).AsTask()
                    : PrepareAsync(command, true, cancellation.Token);
                retryEntered.SetResult(null);
                await preparation;
                return null;
            }
        }

        /// <summary>Invokes command-owned session logic without requiring a real attestation service.</summary>
        private static Task Invoke(SqlCommand command, string method, params object[] args) =>
            (Task)typeof(SqlCommand).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, args);

        /// <summary>Starts asynchronous enclave attestation preparation.</summary>
        private static Task<byte[]> PrepareAttestationAsync(
            SqlCommand command, bool isRetry, CancellationToken token) =>
            ((ValueTask<byte[]>)typeof(SqlCommand)
                .GetMethod("PrepareEnclaveAttestation", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(command, new object[] { isRetry, true, token })).AsTask();

        /// <summary>Starts uncached asynchronous encryption preparation, as execution does.
        /// </summary>
        private static Task PrepareAsync(
            SqlCommand command, bool isRetry, CancellationToken token) =>
            InvokePrepare(command, isRetry, token);

        /// <summary>Invokes uncached asynchronous encryption preparation once.</summary>
        private static Task InvokePrepare(
            SqlCommand command, bool isRetry, CancellationToken token) =>
            (Task)typeof(SqlCommand)
                .GetMethod(
                    "PrepareForTransparentEncryption",
                    BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(command, new object[]
                {
                    null, GetField(command, "_enclaveRetryConnection"), 30, true, isRetry,
                    nameof(SqlCommand.ExecuteReader), true, token
                });

        /// <summary>Cold preparation serializes awaited parameters and preserves provider custom data.</summary>
        [Fact]
        public async Task PrepareEnclaveAttestation_AsyncCacheMiss_SerializesParameters()
        {
            using Fixture fixture = new Fixture();
            using SqlCommand command = fixture.CreateCommand();
            using ECDiffieHellman key = ECDiffieHellman.Create();
            key.KeySize = 384;
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            fixture.Provider.Attestation = true;
            var parameters = new SqlEnclaveAttestationParameters(1, new byte[] { 4, 5 }, key);
            Task<byte[]> preparation = PrepareAttestationAsync(command, false, cancellation.Token);
            Assert.False(preparation.IsCompleted);
            fixture.Provider.CompleteParameters(parameters);
            byte[] serialized = await preparation;
            Assert.Equal(EnclaveDelegate.Instance.GetSerializedAttestationParameters(parameters, "VBS"), serialized);
            Assert.Same(parameters, GetField(command, "enclaveAttestationParameters"));
            Assert.Same(fixture.Provider.CustomData, GetField(command, "customData"));
            Assert.Equal(fixture.Provider.CustomData.Length, GetField(command, "customDataLength"));
            Assert.Equal(cancellation.Token, fixture.Provider.Token);
            Assert.Equal(0, fixture.Provider.SyncCalls);
        }

        /// <summary>Reads command enclave state for success-only cleanup assertions.</summary>
        private static object GetField(SqlCommand command, string name) =>
            typeof(SqlCommand).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(command);

        /// <summary>Seeds command state normally obtained from the describe-encryption response.</summary>
        private static void SetField(SqlCommand command, string name, object value) =>
            typeof(SqlCommand).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(command, value);

        /// <summary>
        /// Selects a public execution API without introducing a worker thread around provider I/O.
        /// </summary>
        private static Task ExecuteAsync(SqlCommand command, int api, CancellationToken token) => api switch
        {
            0 => command.ExecuteReaderAsync(token),
            1 => command.ExecuteNonQueryAsync(token),
            2 => command.ExecuteScalarAsync(token),
            _ => command.ExecuteXmlReaderAsync(token)
        };

        /// <summary>Answers RPC requests with an empty result.</summary>
        private sealed class RpcQueryEngine : QueryEngine
        {
            internal RpcQueryEngine(TdsServerArguments arguments)
                : base(arguments)
            {
            }

            /// <summary>Returns DONE for any RPC request.</summary>
            /// <param name="session">The connected test session.</param>
            /// <param name="request">The RPC request.</param>
            /// <returns>An empty response.</returns>
            public override TDSMessageCollection ExecuteRPC(ITDSServerSession session, TDSMessage request)
            {
                TDSMessage response = new TDSMessage(TDSMessageType.Response);
                response.Add(new TDSDoneToken(TDSDoneTokenStatusType.Final));
                return new TDSMessageCollection { response };
            }
        }

        /// <summary>Withholds query responses so reservation assertions cannot race reader completion.</summary>
        private sealed class GatedQueryEngine : QueryEngine
        {
            private readonly ManualResetEventSlim _responseGate;
            internal readonly TaskCompletionSource<bool> RequestEntered =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal GatedQueryEngine(TdsServerArguments arguments, ManualResetEventSlim responseGate)
                : base(arguments)
            {
                _responseGate = responseGate;
            }

            /// <summary>Waits for the reservation assertion, then returns DONE without unsupported encryption metadata.</summary>
            /// <param name="session">The connected test session.</param>
            /// <param name="batchRequest">The batch to execute.</param>
            /// <returns>A metadata-free response valid for the fixture's negotiated encryption capabilities.</returns>
            protected override TDSMessageCollection CreateQueryResponse(
                ITDSServerSession session, TDSSQLBatchToken batchRequest)
            {
                RequestEntered.TrySetResult(true);
                _responseGate.Wait();
                TDSMessage response = new TDSMessage(TDSMessageType.Response);
                response.Add(new TDSDoneToken(TDSDoneTokenStatusType.Final));
                return new TDSMessageCollection { response };
            }
        }

        /// <summary>Fails the first query with a retryable enclave error and gates the retry.</summary>
        private sealed class RetryQueryEngine : QueryEngine
        {
            internal const int RetryErrorNumber = 50000;
            private readonly ManualResetEventSlim _retryGate;
            private int _queries;

            internal RetryQueryEngine(TdsServerArguments arguments, ManualResetEventSlim retryGate)
                : base(arguments)
            {
                _retryGate = retryGate;
            }

            /// <summary>Signaled when the retried query reaches the server.</summary>
            internal ManualResetEventSlim RetryEntered { get; } = new ManualResetEventSlim(false);

            /// <summary>
            /// Answers sp_describe_parameter_encryption with no result sets, so the command needs no enclave computations.
            /// </summary>
            /// <param name="session">The connected test session.</param>
            /// <param name="request">The RPC request.</param>
            /// <returns>An empty response.</returns>
            public override TDSMessageCollection ExecuteRPC(ITDSServerSession session, TDSMessage request)
            {
                TDSMessage response = new TDSMessage(TDSMessageType.Response);
                response.Add(new TDSDoneToken(TDSDoneTokenStatusType.Final));
                return new TDSMessageCollection { response };
            }

            /// <summary>Returns an invalid enclave session error, then a gated distinct error.</summary>
            /// <param name="session">The connected test session.</param>
            /// <param name="batchRequest">The batch to execute.</param>
            /// <returns>An error response.</returns>
            protected override TDSMessageCollection CreateQueryResponse(
                ITDSServerSession session, TDSSQLBatchToken batchRequest)
            {
                uint number = (uint)TdsEnums.TCE_ENCLAVE_INVALID_SESSION_HANDLE;
                int query = Interlocked.Increment(ref _queries);
                if (query == 2)
                {
                    RetryEntered.Set();
                    _retryGate.Wait();
                    number = RetryErrorNumber;
                }
                else if (query > 2)
                {
                    return base.CreateQueryResponse(session, batchRequest);
                }

                TDSMessage response = new TDSMessage(TDSMessageType.Response);
                response.Add(new TDSErrorToken(number, 1, 16, "Query failure", ServerArguments.ServerName));
                response.Add(new TDSDoneToken(TDSDoneTokenStatusType.Final | TDSDoneTokenStatusType.Error));
                return new TDSMessageCollection { response };
            }
        }

        /// <summary>
        /// Uses an in-process SQL connection with isolated provider registration and negotiated capabilities.
        /// </summary>
        private sealed class Fixture : IDisposable
        {
            private static int s_protocol = int.MinValue;
            private readonly TdsServer _server;
            private readonly bool _ownsServer;
            private readonly ConcurrentDictionary<SqlConnectionAttestationProtocol, SqlColumnEncryptionEnclaveProvider> _providers =
                (ConcurrentDictionary<SqlConnectionAttestationProtocol, SqlColumnEncryptionEnclaveProvider>)
                typeof(EnclaveDelegate).GetField("s_enclaveProviders", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            private readonly SqlConnectionAttestationProtocol _protocol =
                (SqlConnectionAttestationProtocol)Interlocked.Increment(ref s_protocol);
            private readonly SqlConnection _connection;
            internal readonly PendingProvider Provider = new PendingProvider();
            internal SqlConnection Connection => _connection;

            internal Fixture(TdsServer server = null)
            {
                _ownsServer = server is null;
                _server = server ?? new TdsServer(new TdsServerArguments());
                if (_ownsServer)
                {
                    _server.Start();
                }
                _connection = new SqlConnection(new SqlConnectionStringBuilder
                {
                    DataSource = $"localhost,{_server.EndPoint.Port}",
                    ApplicationName = $"{nameof(SqlCommandEnclaveAsyncTests)}:{(int)_protocol}",
                    Encrypt = SqlConnectionEncryptOption.Optional,
                    Pooling = false
                }.ConnectionString);
                _connection.Open();
                SqlConnectionInternal inner = (SqlConnectionInternal)_connection.InnerConnection;
                inner.Capabilities.ColumnEncryptionVersion = 3;
                inner.Capabilities.ColumnEncryptionEnclaveType = "VBS";
                typeof(SqlConnectionOptions).GetField("_enclaveAttestationUrl", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(_connection.ConnectionOptions, "https://unit.test.invalid");
                typeof(SqlConnectionOptions).GetField("_attestationProtocol", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(_connection.ConnectionOptions, _protocol);
                Assert.True(_providers.TryAdd(_protocol, Provider));
            }

            /// <summary>
            /// Enables encryption only on the command so the server need not implement enclave negotiation.
            /// </summary>
            internal SqlCommand CreateCommand() =>
                new SqlCommand("SELECT 1", _connection, null, SqlCommandColumnEncryptionSetting.Enabled);

            /// <summary>
            /// Seeds a parameterless batch whose cached enclave session fails at package generation,
            /// so retries can be exercised without sending unsupported RPCs to the simulated server.
            /// </summary>
            /// <returns>A command that fails when its enclave package is generated.</returns>
            internal SqlCommand CreateCommandWithExpiredEnclaveSession()
            {
                SqlCommand command = CreateCommand();
                command.SetBatchRPCMode(true, 1);
                command.AddBatchCommand(new SqlBatchCommand("SELECT 1",
                    columnEncryptionSetting: SqlCommandColumnEncryptionSetting.Enabled));
                command.SetBatchRPCModeReadyToExecute();
                Provider.CacheHit = true;
                Provider.OnCacheHit = () =>
                {
                    command.keysToBeSentToEnclave = new ConcurrentDictionary<int, SqlTceCipherInfoEntry>();
                    command.keysToBeSentToEnclave[0] = new SqlTceCipherInfoEntry();
                    SetField(command, "enclavePackage",
                        new EnclavePackage(Array.Empty<byte>(), Provider.Session));
                };
                return command;
            }

            public void Dispose()
            {
                _connection.Dispose();
                if (_ownsServer)
                {
                    _server.Dispose();
                }
                Assert.True(_providers.TryRemove(_protocol, out _));
            }
        }

        /// <summary>Suspends enclave-package key loading without blocking the command caller.</summary>
        private sealed class PendingKeyStoreProvider : SqlColumnEncryptionKeyStoreProvider
        {
            internal readonly TaskCompletionSource<bool> Entered =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<byte[]> Completion =
                new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal CancellationToken Token;

            /// <summary>
            /// Signals that package generation reached asynchronous key loading, and cancels the
            /// pending load when the caller's token is canceled.
            /// </summary>
            public override Task<byte[]> DecryptColumnEncryptionKeyAsync(
                string path, string algorithm, byte[] key, CancellationToken cancellationToken = default)
            {
                Token = cancellationToken;
                cancellationToken.Register(() => Completion.TrySetCanceled(cancellationToken));
                Entered.SetResult(true);
                return Completion.Task;
            }

            public override byte[] DecryptColumnEncryptionKey(string path, string algorithm, byte[] key) =>
                throw new InvalidOperationException("Package key loading must use the asynchronous provider API.");

            public override byte[] EncryptColumnEncryptionKey(string path, string algorithm, byte[] key) =>
                throw new NotSupportedException();
        }

        /// <summary>
        /// Suspends one provider operation until explicitly faulted or canceled by its caller.
        /// </summary>
        private sealed class PendingProvider : SqlColumnEncryptionEnclaveProvider
        {
            internal readonly InvalidOperationException Error = new InvalidOperationException("Provider failure");
            internal bool Attestation;
            internal bool SessionOperation;
            internal bool CacheHit;
            internal Action OnCacheHit;
            internal Action OnSyncLookup;
            internal bool SyncCacheHit;
            internal readonly SqlEnclaveSession Session = new SqlEnclaveSession(new byte[32], 42);
            internal readonly byte[] CustomData = { 2, 3 };
            internal CancellationToken Token;
            internal int SyncCalls;
            internal int AsyncCalls;
            internal readonly TaskCompletionSource<bool> Entered =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<bool> RetryLookupEntered =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<bool> PreparationEntered =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private TaskCompletionSource<SqlEnclaveAttestationParameters> _pending =
                new TaskCompletionSource<SqlEnclaveAttestationParameters>(TaskCreationOptions.RunContinuationsAsynchronously);
            private TaskCompletionSource<bool> _sessionOperation =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>Starts a distinct session-creation operation after invalidation succeeds.</summary>
            internal void ResetSessionOperation() => _sessionOperation =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>Releases a pending session operation successfully.</summary>
            internal void CompleteSessionOperation() => _sessionOperation.SetResult(true);

            /// <summary>Fails a pending session operation with the provider's original error.</summary>
            internal void FailSessionOperation() => _sessionOperation.SetException(Error);

            /// <summary>Fails only the currently pending operation.</summary>
            internal void Fail() => _pending.SetException(Error);

            /// <summary>Completes a pending attestation-parameter request.</summary>
            internal void CompleteParameters(SqlEnclaveAttestationParameters parameters) => _pending.SetResult(parameters);

            /// <summary>Creates an independent operation for command reuse checks.</summary>
            internal void Reset()
            {
                _pending = new TaskCompletionSource<SqlEnclaveAttestationParameters>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                PreparationEntered = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }

            internal override async Task<(SqlEnclaveSession SqlEnclaveSession, long Counter, byte[] CustomData, int CustomDataLength)>
                GetEnclaveSessionAsync(EnclaveSessionParameters parameters, bool generateCustomData, bool isRetry,
                    CancellationToken cancellationToken = default)
            {
                AsyncCalls++;
                Token = cancellationToken;
                if (isRetry)
                {
                    RetryLookupEntered.TrySetResult(true);
                }
                if (CacheHit)
                {
                    OnCacheHit?.Invoke();
                    return (Session, 42, CustomData, CustomData.Length);
                }
                if (!Attestation && !SessionOperation)
                {
                    await GetAttestationParametersAsync(null, null, 0, cancellationToken).ConfigureAwait(false);
                }
                return (null, 0, CustomData, CustomData.Length);
            }

            internal override async Task<(SqlEnclaveSession SqlEnclaveSession, long Counter)> CreateEnclaveSessionAsync(
                byte[] info, ECDiffieHellman key, EnclaveSessionParameters parameters, byte[] data, int length,
                CancellationToken cancellationToken = default)
            {
                await AwaitSessionOperation(cancellationToken).ConfigureAwait(false);
                return (Session, 42);
            }

            internal override Task InvalidateEnclaveSessionAsync(EnclaveSessionParameters parameters,
                SqlEnclaveSession session, CancellationToken cancellationToken = default)
            {
                Assert.Same(Session, session);
                return AwaitSessionOperation(cancellationToken);
            }

            /// <summary>Waits deterministically for a provider-owned completion or caller cancellation.</summary>
            private async Task AwaitSessionOperation(CancellationToken cancellationToken)
            {
                Token = cancellationToken;
                Entered.TrySetResult(true);
                using (cancellationToken.Register(() => _sessionOperation.TrySetCanceled()))
                {
                    await _sessionOperation.Task.ConfigureAwait(false);
                }
            }

            internal override async Task<SqlEnclaveAttestationParameters> GetAttestationParametersAsync(
                string url, byte[] customData, int customDataLength, CancellationToken cancellationToken = default)
            {
                Token = cancellationToken;
                using (cancellationToken.Register(() => _pending.TrySetCanceled()))
                {
                    PreparationEntered.TrySetResult(true);
                    return await _pending.Task.ConfigureAwait(false);
                }
            }

            internal override void GetEnclaveSession(EnclaveSessionParameters parameters, bool generateCustomData,
                bool isRetry, out SqlEnclaveSession session, out long counter, out byte[] customData, out int customDataLength)
            {
                SyncCalls++;
                OnSyncLookup?.Invoke();
                if (SyncCacheHit)
                {
                    session = Session;
                    counter = 42;
                    customData = CustomData;
                    customDataLength = CustomData.Length;
                    return;
                }
                throw Error;
            }

            internal override SqlEnclaveAttestationParameters GetAttestationParameters(string url, byte[] data, int length) =>
                throw Error;

            internal override void CreateEnclaveSession(byte[] info, ECDiffieHellman key, EnclaveSessionParameters parameters,
                byte[] data, int length, out SqlEnclaveSession session, out long counter) => throw Error;

            internal override void InvalidateEnclaveSession(EnclaveSessionParameters parameters, SqlEnclaveSession session) =>
                throw Error;
        }
    }
}

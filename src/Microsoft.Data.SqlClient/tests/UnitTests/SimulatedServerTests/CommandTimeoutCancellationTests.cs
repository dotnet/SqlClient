// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.SqlServer.TDS;
using Microsoft.SqlServer.TDS.Done;
using Microsoft.SqlServer.TDS.EndPoint;
using Microsoft.SqlServer.TDS.Servers;
using Microsoft.SqlServer.TDS.SQLBatch;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests;

/// <summary>
/// Verifies which error a command reports when it is cancelled and its timeout expires as well.
/// The server aborts the batch in either case, so a normal completion would present partially
/// executed work as success.
/// </summary>
/// <remarks>
/// The asynchronous tests take the session lock, which cancellation and timeout handling also
/// take, to fix the order of the two instead of relying on their timing.
/// </remarks>
[Collection(SimulatedServerTestCollection.Name)]
public sealed class CommandTimeoutCancellationTests
{
    /// <summary>Timeout of the commands whose timeout is expected to expire.</summary>
    private const int CommandTimeoutSeconds = 1;

    /// <summary>
    /// Timeout of the commands which must make progress before their timeout expires, where the
    /// session lock cannot fix the order.
    /// </summary>
    private const int ExtendedCommandTimeoutSeconds = 3;

    /// <summary>Limits how long a test waits for progress before it fails.</summary>
    private static readonly TimeSpan s_watchdog = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A synchronous execution whose cancel is acknowledged after the timeout must report one
    /// error. Its blocked read times out by itself, so it does not depend on the timeout timer.
    /// </summary>
    [Fact]
    public async Task ExecuteNonQuery_CancelAcknowledgedAfterTimeout_ThrowsSingleError()
    {
        // Arrange
        using UnresponsiveTdsServer server = new();
        server.Start();
        using SqlConnection connection = OpenConnection(server);
        using SqlCommand command = CreateCommand(connection, UnresponsiveTdsServer.SilentBatch);
        command.CommandTimeout = ExtendedCommandTimeoutSeconds;

        // Act
        // Cancel the running batch.
        Task execution = RunOnDedicatedThread(() => command.ExecuteNonQuery());
        server.WaitForBatch();
        command.Cancel();
        server.WaitForAttention();

        // Let the timeout expire before the server acknowledges the cancel.
        WaitForTimeout(GetSession(connection), command.CommandTimeout);
        server.AcknowledgeAttention();

        // Assert
        SqlException exception =
            await Assert.ThrowsAsync<SqlException>(() => CompleteAsync(execution));
        Assert.Single(exception.Errors);
        AssertConnectionReusable(server, connection);
    }

    /// <summary>
    /// A cancel sent before the timeout must be reported when the server only acknowledges it
    /// after the timeout, for example because it had to roll back first.
    /// </summary>
    [Fact]
    public async Task ExecuteNonQueryAsync_CancelAcknowledgedAfterTimeout_ThrowsCancelled()
    {
        // Arrange
        using UnresponsiveTdsServer server = new();
        server.Start();
        using SqlConnection connection = OpenConnection(server);
        using SqlCommand command = CreateCommand(connection, UnresponsiveTdsServer.SilentBatch);
        using CancellationTokenSource cancellation = new();
        TdsParserStateObject session = GetSession(connection);
        Task execution;

        // Act
        // Cancel the running batch. The timeout cannot be handled before the lock is released.
        lock (session)
        {
            execution = command.ExecuteNonQueryAsync(cancellation.Token);
            server.WaitForBatch();
            cancellation.Cancel();
        }
        server.WaitForAttention();

        // Let the timeout expire before the server acknowledges the cancel.
        WaitForTimeout(session, command.CommandTimeout);
        server.AcknowledgeAttention();

        // Assert
        await AssertCancelledAsync(execution);
        AssertConnectionReusable(server, connection);
    }

    /// <summary>A cancel acknowledged before the timeout must be reported as one error.</summary>
    [Fact]
    public async Task ExecuteNonQueryAsync_CancelAcknowledgedBeforeTimeout_ThrowsCancelled()
    {
        // Arrange
        using UnresponsiveTdsServer server = new();
        server.Start();
        server.AcknowledgeAttention();
        using SqlConnection connection = OpenConnection(server);
        using SqlCommand command = new(UnresponsiveTdsServer.SilentBatch, connection);
        using CancellationTokenSource cancellation = new();

        // Act
        Task execution = command.ExecuteNonQueryAsync(cancellation.Token);
        server.WaitForBatch();
        cancellation.Cancel();

        // Assert
        await AssertCancelledAsync(execution);
        AssertConnectionReusable(server, connection);
    }

    /// <summary>
    /// A cancel requested while the attention of the timeout is unacknowledged must not send
    /// another attention or replace the timeout error.
    /// </summary>
    [Fact]
    public async Task ExecuteNonQueryAsync_CancelRequestedAfterTimeout_ThrowsTimeoutExpired()
    {
        // Arrange
        using UnresponsiveTdsServer server = new();
        server.Start();
        using SqlConnection connection = OpenConnection(server);
        using SqlCommand command = CreateCommand(connection, UnresponsiveTdsServer.SilentBatch);
        using CancellationTokenSource cancellation = new();

        // Act
        Task execution = command.ExecuteNonQueryAsync(cancellation.Token);
        server.WaitForAttention();
        cancellation.Cancel();
        server.AcknowledgeAttention();

        // Assert
        SqlException exception =
            await Assert.ThrowsAsync<SqlException>(() => CompleteAsync(execution));
        SqlError error = Assert.IsType<SqlError>(Assert.Single(exception.Errors));
        Assert.Equal(TdsEnums.TIMEOUT_EXPIRED, error.Number);
        AssertConnectionReusable(server, connection);
    }

    /// <summary>
    /// The error must not be lost on a pooled connection either, and the physical connection must
    /// serve the next user of the pool.
    /// </summary>
    [Fact]
    public async Task ExecuteNonQueryAsync_PooledCancelAcknowledgedAfterTimeout_ThrowsCancelled()
    {
        // Arrange
        using UnresponsiveTdsServer server = new();
        server.Start();
        using SqlConnection connection = OpenConnection(server, pooling: true);
        try
        {
            using SqlCommand command =
                CreateCommand(connection, UnresponsiveTdsServer.SilentBatch);
            using CancellationTokenSource cancellation = new();
            TdsParserStateObject session = GetSession(connection);
            Task execution;

            // Act
            // Cancel the running batch. The timeout cannot be handled before the lock is released.
            lock (session)
            {
                execution = command.ExecuteNonQueryAsync(cancellation.Token);
                server.WaitForBatch();
                cancellation.Cancel();
            }
            server.WaitForAttention();

            // Let the timeout expire before the server acknowledges the cancel.
            WaitForTimeout(session, command.CommandTimeout);
            server.AcknowledgeAttention();

            // Assert
            await AssertCancelledAsync(execution);

            // The next user of the pool gets the same physical connection.
            connection.Close();
            connection.Open();
            Assert.Same(session, GetSession(connection));
            AssertConnectionReusable(server, connection);
        }
        finally
        {
            // Cleanup
            SqlConnection.ClearPool(connection);
        }
    }

    /// <summary>
    /// A timeout which is still waiting for the session lock when the response arrives must fail
    /// neither that command nor the next command on the session.
    /// </summary>
    [Fact]
    public async Task ExecuteNonQueryAsync_PreviousTimeoutHandledLate_ReturnsRowCount()
    {
        // Arrange
        using UnresponsiveTdsServer server = new();
        server.Start();
        using SqlConnection connection = OpenConnection(server);
        using SqlCommand previous = CreateCommand(connection, UnresponsiveTdsServer.HeldBatch);
        using SqlCommand command = new(UnresponsiveTdsServer.HeldBatch, connection);
        TdsParserStateObject session = GetSession(connection);
        int previousRowCount;
        Task<int> execution;

        // Act
        lock (session)
        {
            // The timeout of the previous command expires but has to wait for the lock.
            IAsyncResult previousExecution = BeginExecuteNonQueryAsync(previous);
            server.WaitForBatch();
            WaitForTimeout(session, previous.CommandTimeout);

            // Complete the previous command, on this thread because it owns the lock.
            server.CompleteBatch();
            WaitForResponse(previousExecution);
            previousRowCount = previous.EndExecuteNonQueryAsync(previousExecution);

            // Start the next command before the lock is released.
            execution = command.ExecuteNonQueryAsync();
            server.WaitForBatch();
        }

        // The late timeout now gets the lock while the next command is executing.
        WaitForTimeout(session, 0);
        server.CompleteBatch();

        // Assert
        Assert.Equal(UnresponsiveTdsServer.HeldBatchRowCount, previousRowCount);
        await CompleteAsync(execution);
        Assert.Equal(UnresponsiveTdsServer.HeldBatchRowCount, await execution);
        Assert.Equal(0, server.AttentionCount);
    }

    /// <summary>
    /// A cancel must be reported when both the timeout expires and the response arrives while the
    /// cancel holds the session lock and has yet to send the attention.
    /// </summary>
    [Fact]
    public void ExecuteNonQueryAsync_ResponseReceivedWhileCancelHoldsLock_ThrowsCancelled()
    {
        // Arrange
        using UnresponsiveTdsServer server = new();
        server.Start();
        server.AcknowledgeAttention();
        using SqlConnection connection = OpenConnection(server);
        using SqlCommand command = CreateCommand(connection, UnresponsiveTdsServer.HeldBatch);
        TdsParserStateObject session = GetSession(connection);
        IAsyncResult execution;

        // Act
        lock (session)
        {
            execution = BeginExecuteNonQueryAsync(command);
            server.WaitForBatch();
            WaitForTimeout(session, command.CommandTimeout);
            server.CompleteBatch();
            WaitForResponse(execution);
            command.Cancel();
        }

        // Assert
        AssertCancelled(
            Assert.Throws<SqlException>(() => command.EndExecuteNonQueryAsync(execution)));
        AssertConnectionReusable(server, connection);
    }

    /// <summary>
    /// A cancel must be reported when the timeout expires while the cancel holds the session lock
    /// to send the attention.
    /// </summary>
    [Fact]
    public async Task ExecuteNonQueryAsync_TimeoutExpiresWhileCancelHoldsLock_ThrowsCancelled()
    {
        // Arrange
        using UnresponsiveTdsServer server = new();
        server.Start();
        server.AcknowledgeAttention();
        using SqlConnection connection = OpenConnection(server);
        using SqlCommand command = CreateCommand(connection, UnresponsiveTdsServer.SilentBatch);
        TdsParserStateObject session = GetSession(connection);
        Task execution;

        // Act
        lock (session)
        {
            execution = command.ExecuteNonQueryAsync();
            server.WaitForBatch();
            WaitForTimeout(session, command.CommandTimeout);
            command.Cancel();
        }

        // Assert
        await AssertCancelledAsync(execution);
        AssertConnectionReusable(server, connection);
    }

    /// <summary>
    /// An empty reader must not be returned when the cancel is acknowledged after the timeout.
    /// </summary>
    [Fact]
    public async Task ExecuteReaderAsync_CancelAcknowledgedAfterTimeout_ThrowsCancelled()
    {
        // Arrange
        using UnresponsiveTdsServer server = new();
        server.Start();
        using SqlConnection connection = OpenConnection(server);
        using SqlCommand command = CreateCommand(connection, UnresponsiveTdsServer.SilentBatch);
        using CancellationTokenSource cancellation = new();
        TdsParserStateObject session = GetSession(connection);
        Task execution;

        // Act
        // Cancel the running batch. The timeout cannot be handled before the lock is released.
        lock (session)
        {
            execution = command.ExecuteReaderAsync(cancellation.Token);
            server.WaitForBatch();
            cancellation.Cancel();
        }
        server.WaitForAttention();

        // Let the timeout expire before the server acknowledges the cancel.
        WaitForTimeout(session, command.CommandTimeout);
        server.AcknowledgeAttention();

        // Assert
        await AssertCancelledAsync(execution);
        AssertConnectionReusable(server, connection);
    }

    /// <summary>
    /// Reading the next row must not report the end of the results when the cancel is acknowledged
    /// after the timeout, because the caller would take the rows read so far as complete.
    /// </summary>
    [Fact]
    public async Task ReadAsync_CancelAcknowledgedAfterTimeout_ThrowsCancelled()
    {
        // Arrange
        using UnresponsiveTdsServer server = new();
        server.Start();
        using SqlConnection connection = OpenConnection(server);
        using SqlCommand command =
            CreateCommand(connection, UnresponsiveTdsServer.UnfinishedRowBatch);
        command.CommandTimeout = ExtendedCommandTimeoutSeconds;
        using CancellationTokenSource cancellation = new();
        TdsParserStateObject session = GetSession(connection);
        using (SqlDataReader reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Task read;

            // Act
            // Cancel the pending read. The timeout cannot be handled before the lock is released.
            lock (session)
            {
                read = reader.ReadAsync(cancellation.Token);
                cancellation.Cancel();
            }
            server.WaitForAttention();

            // Let the timeout expire before the server acknowledges the cancel.
            WaitForTimeout(session, command.CommandTimeout);
            server.AcknowledgeAttention();

            // Assert
            await AssertCancelledAsync(read);
        }
        AssertConnectionReusable(server, connection);
    }

    /// <summary>Verifies that cancellation is the only error in an exception.</summary>
    /// <param name="exception">The exception thrown by the cancelled command.</param>
    private static void AssertCancelled(SqlException exception)
    {
        SqlError error = Assert.IsType<SqlError>(Assert.Single(exception.Errors));
        Assert.Equal(SQLMessage.OperationCancelled(), error.Message);
    }

    /// <summary>Verifies that cancellation is the only error reported by an operation.</summary>
    /// <param name="operation">The pending operation of the cancelled command.</param>
    private static async Task AssertCancelledAsync(Task operation) => AssertCancelled(
        await Assert.ThrowsAsync<SqlException>(() => CompleteAsync(operation)));

    /// <summary>
    /// Verifies that a single attention was sent and that the session has no leftover error or
    /// acknowledgement which would affect the next command.
    /// </summary>
    /// <param name="server">The server which received the attention.</param>
    /// <param name="connection">The connection of the failed command.</param>
    private static void AssertConnectionReusable(
        UnresponsiveTdsServer server,
        SqlConnection connection)
    {
        Assert.Equal(ConnectionState.Open, connection.State);
        using SqlCommand followUp = new("SELECT 1", connection);
        Assert.Equal(1, followUp.ExecuteScalar());
        Assert.Equal(1, server.AttentionCount);
    }

    /// <summary>
    /// Starts a command as <see cref="SqlCommand.ExecuteNonQueryAsync(CancellationToken)"/> does,
    /// so that the caller chooses the thread which ends it. The public
    /// <see cref="SqlCommand.BeginExecuteNonQuery()"/> does not apply the command timeout.
    /// </summary>
    /// <param name="command">The command to start.</param>
    /// <returns>The pending execution.</returns>
    private static IAsyncResult BeginExecuteNonQueryAsync(SqlCommand command) =>
        Assert.IsAssignableFrom<IAsyncResult>(typeof(SqlCommand)
            .GetMethod(
                nameof(BeginExecuteNonQueryAsync),
                BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(command, [null, null, CancellationToken.None]));

    /// <summary>Observes an operation, which fails the test if it does not complete.</summary>
    /// <param name="operation">The operation to observe.</param>
    private static async Task CompleteAsync(Task operation)
    {
        Assert.Same(operation, await Task.WhenAny(operation, Task.Delay(s_watchdog)));
        await operation;
    }

    /// <summary>Creates a command with the short timeout used by these tests.</summary>
    /// <param name="connection">The connection to execute on.</param>
    /// <param name="commandText">The batch recognized by the simulated server.</param>
    /// <returns>The command.</returns>
    private static SqlCommand CreateCommand(SqlConnection connection, string commandText) =>
        new(commandText, connection) { CommandTimeout = CommandTimeoutSeconds };

    /// <summary>Gets the parser session which executes the commands of a connection.</summary>
    /// <param name="connection">An open connection without MARS.</param>
    /// <returns>The physical session.</returns>
    private static TdsParserStateObject GetSession(SqlConnection connection) =>
        connection.GetOpenTdsConnection().Parser._physicalStateObj;

    /// <summary>Opens a connection to the simulated server.</summary>
    /// <param name="server">The running server.</param>
    /// <param name="pooling">Whether the connection is returned to a pool when closed.</param>
    /// <returns>The open connection.</returns>
    private static SqlConnection OpenConnection(TdsServer server, bool pooling = false)
    {
        SqlConnectionStringBuilder builder = new()
        {
            DataSource = $"localhost,{server.EndPoint.Port}",
            Encrypt = SqlConnectionEncryptOption.Optional,
            Pooling = pooling,
            ConnectRetryCount = 0
        };
        SqlConnection connection = new(builder.ConnectionString);
        connection.Open();
        return connection;
    }

    /// <summary>Runs a blocking call without occupying a thread pool worker.</summary>
    /// <param name="action">The blocking call.</param>
    /// <returns>A task which completes with the call.</returns>
    private static Task RunOnDedicatedThread(Action action) => Task.Factory.StartNew(
        action,
        CancellationToken.None,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default);

    /// <summary>
    /// Waits until the response to an execution has been received. The caller holds the session
    /// lock. The receive callback must not wait for that lock: a transport can own locks while it
    /// runs the callback, and the owner of the session lock may need them to send an attention.
    /// </summary>
    /// <param name="execution">The pending execution.</param>
    private static void WaitForResponse(IAsyncResult execution) =>
        Assert.True(execution.AsyncWaitHandle.WaitOne(s_watchdog));

    /// <summary>
    /// Waits until the timeout of the executing command has been handled. A timeout which comes
    /// too late must leave the session unchanged. There is nothing to observe then, so the wait
    /// ends shortly after the timeout was due.
    /// </summary>
    /// <param name="session">The session which executes the command.</param>
    /// <param name="dueSeconds">The number of seconds until the timeout is due.</param>
    private static void WaitForTimeout(TdsParserStateObject session, int dueSeconds) =>
        SpinWait.SpinUntil(
            () => session.IsTimeoutStateExpired,
            TimeSpan.FromSeconds(dueSeconds + 0.25));

    /// <summary>
    /// A simulated server which leaves batches unfinished and holds back the acknowledgement of an
    /// attention until the test allows it.
    /// </summary>
    private sealed class UnresponsiveTdsServer : TdsServer
    {
        /// <summary>A batch which completes when the test allows it.</summary>
        internal const string HeldBatch = "UPDATE held";

        /// <summary>The number of rows affected by <see cref="HeldBatch"/>.</summary>
        internal const int HeldBatchRowCount = 7;

        /// <summary>A batch which is received but never answered.</summary>
        internal const string SilentBatch = "WAITFOR DELAY '01:00:00'";

        /// <summary>A batch which returns a row but never completes.</summary>
        internal const string UnfinishedRowBatch = "SELECT 1; WAITFOR DELAY '01:00:00'";

        private readonly ManualResetEventSlim _acknowledge = new();
        private readonly SemaphoreSlim _attentionReceived = new(0);
        private readonly SemaphoreSlim _batchReceived = new(0);
        private readonly SemaphoreSlim _completeBatch = new(0);
        private int _attentionCount;

        internal UnresponsiveTdsServer() : base(new TdsServerArguments())
        {
        }

        /// <summary>Number of attention messages received.</summary>
        internal int AttentionCount => Volatile.Read(ref _attentionCount);

        /// <summary>Releases everything held back so that the connection worker can stop.</summary>
        public override void Dispose()
        {
            _acknowledge.Set();
            _completeBatch.Release();
            base.Dispose();
        }

        public override TDSMessageCollection OnAttention(
            ITDSServerSession session,
            TDSMessage message)
        {
            Interlocked.Increment(ref _attentionCount);
            _attentionReceived.Release();
            _acknowledge.Wait();
            return base.OnAttention(session, message);
        }

        public override TDSMessageCollection OnSQLBatchRequest(
            ITDSServerSession session,
            TDSMessage message)
        {
            switch (((TDSSQLBatchToken)message[0]).Text)
            {
                case HeldBatch:
                    _batchReceived.Release();
                    _completeBatch.Wait();
                    return new TDSMessageCollection(new TDSMessage(
                        TDSMessageType.Response,
                        new TDSDoneToken(
                            TDSDoneTokenStatusType.Final | TDSDoneTokenStatusType.Count,
                            TDSDoneTokenCommandType.Update,
                            HeldBatchRowCount)));

                case SilentBatch:
                    _batchReceived.Release();
                    return new TDSMessageCollection();

                case UnfinishedRowBatch:
                    // Without DONE the client keeps waiting for the rest of the response.
                    TDSMessageCollection response = base.OnSQLBatchRequest(session, message);
                    response[0].RemoveAll(token => token is TDSDoneToken);
                    return response;

                default:
                    return base.OnSQLBatchRequest(session, message);
            }
        }

        /// <summary>Allows the current and later attentions to be acknowledged.</summary>
        internal void AcknowledgeAttention() => _acknowledge.Set();

        /// <summary>Allows one <see cref="HeldBatch"/> to complete.</summary>
        internal void CompleteBatch() => _completeBatch.Release();

        /// <summary>Waits until an attention has reached the server.</summary>
        internal void WaitForAttention() => Assert.True(_attentionReceived.Wait(s_watchdog));

        /// <summary>Waits until the next unfinished batch has reached the server.</summary>
        internal void WaitForBatch() => Assert.True(_batchReceived.Wait(s_watchdog));
    }
}

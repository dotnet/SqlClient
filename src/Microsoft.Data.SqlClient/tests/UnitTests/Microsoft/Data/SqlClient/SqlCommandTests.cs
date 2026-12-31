// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.Data.SqlClient.UnitTests.Utilities;
using Microsoft.SqlServer.TDS.Servers;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies ANSI declarations, preparation responses, execution guards, batch lookup, cancellation,
/// and asynchronous query metadata cache dispatch.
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
    /// Uses UTF-8 bytes to select bounded or MAX declarations while preserving character-based Size.
    /// </summary>
    [Theory]
    [InlineData("\u00e9", 4000, 8000, false)]
    [InlineData("\u00e9", 4001, 8000, true)]
    [InlineData("\u00e9", 4001, 0, true)]
    [InlineData("\u20ac", 2666, 8000, false)]
    [InlineData("\u20ac", 2667, 8000, true)]
    [InlineData("\U0001f600", 2001, 8000, true)]
    [InlineData("a", 8000, 8000, false)]
    [InlineData("\u00e9", 4001, 4000, false)]
    [InlineData("\u00e9", 4001, -1, true)]
    public void BuildParamList_Utf8Value_UsesEncodedByteCount(
        string character, int count, int size, bool expectMax)
    {
        // Arrange
        string text = string.Concat(System.Linq.Enumerable.Repeat(character, count));
        SqlParameter parameter = new("@p", SqlDbType.VarChar, size) { Value = text };
        int expectedCharacters = size > 0 ? Math.Min(size, text.Length) : text.Length;
        int expectedBytes = Encoding.UTF8.GetByteCount(text.Substring(0, expectedCharacters));
        string expectedDeclaration = expectMax ? "@p varchar(max)" :
            $"@p varchar({Math.Max(size, expectedBytes)})";

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Contains(expectedDeclaration, declaration);
        Assert.Equal(expectMax, parameter.InternalMetaType.IsPlp);
        Assert.Equal(expectedCharacters, parameter.GetActualSize());
    }

    /// <summary>SqlString values exceeding the UTF-8 byte limit also require MAX declarations.</summary>
    [Fact]
    public void BuildParamList_SqlStringUtf8Value_PromotesToMax()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, 8000)
        {
            Value = new SqlString(new string('\u00e9', 4001))
        };

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Contains("@p varchar(max)", declaration);
        Assert.True(parameter.InternalMetaType.IsPlp);
        Assert.Equal(4001, parameter.GetActualSize());
    }

    /// <summary>Uses the negotiated single-byte encoding instead of assuming every ANSI value is UTF-8.</summary>
    [Fact]
    public void BuildParamList_SingleByteEncoding_DoesNotPromote()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, 8000)
        {
            Value = new string('\u00e9', 4001)
        };

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.GetEncoding(28591));

        // Assert
        Assert.Contains("@p varchar(8000)", declaration);
        Assert.False(parameter.InternalMetaType.IsPlp);
    }

    /// <summary>Counts only the transmitted slice when an offset skips a single-byte prefix.</summary>
    [Fact]
    public void BuildParamList_Offset_UsesTransmittedSlice()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, 4001)
        {
            Value = new string('a', 4001) + new string('\u00e9', 4001),
            Offset = 4001
        };

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Contains("@p varchar(max)", declaration);
    }

    /// <summary>Combines offsets and explicit truncation before selecting the declaration's byte capacity.</summary>
    [Theory]
    [InlineData(4000, 0, false)]
    [InlineData(4001, 0, true)]
    [InlineData(4000, 8000, false)]
    [InlineData(4001, 8000, true)]
    [InlineData(4001, 4000, false)]
    public void BuildParamList_OffsetNearEnd_UsesRemainingCharacters(
        int count, int size, bool expectMax)
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, size)
        {
            Value = "a" + new string('\u00e9', count),
            Offset = 1
        };
        int expectedCharacters = size > 0 ? Math.Min(size, count) : count;
        string expectedDeclaration = expectMax ? "@p varchar(max)" :
            $"@p varchar({Math.Max(size, expectedCharacters * 2)})";

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Equal(expectMax, parameter.InternalMetaType.IsPlp);
        Assert.Equal(expectedCharacters, parameter.GetActualSize());
        Assert.Contains(expectedDeclaration, declaration);
    }

    /// <summary>Changing Offset invalidates the cached payload length before the next declaration is built.</summary>
    [Fact]
    public void BuildParamList_OffsetChanged_RecalculatesTransmittedLength()
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar)
        {
            Value = new string('\u00e9', 4000)
        };
        BuildDeclaration(parameter, Encoding.UTF8);
        int initialLength = parameter.GetActualSize();

        // Act
        parameter.Offset = 1;
        int lengthAfterOffset = parameter.GetActualSize();
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Equal(4000, initialLength);
        Assert.Equal(3999, lengthAfterOffset);
        Assert.Equal(3999, parameter.GetActualSize());
        Assert.Contains("@p varchar(7998)", declaration);
    }

    /// <summary>Supplies CLR and SQL nulls without requiring string conversion for byte sizing.</summary>
    public static TheoryData<object> NullAnsiValues => new()
    {
        DBNull.Value,
        SqlString.Null
    };

    /// <summary>Null input values keep their bounded declaration without string conversion.</summary>
    [Theory]
    [MemberData(nameof(NullAnsiValues))]
    public void BuildParamList_NullValue_DoesNotPromote(object value)
    {
        // Arrange
        SqlParameter parameter = new("@p", SqlDbType.VarChar, 8000) { Value = value };

        // Act
        string declaration = BuildDeclaration(parameter, Encoding.UTF8);

        // Assert
        Assert.Contains("@p varchar(8000)", declaration);
        Assert.False(parameter.InternalMetaType.IsPlp);
    }

    /// <summary>A returned handle commits the capacities belonging to that preparation.</summary>
    [Fact]
    public void OnReturnValue_PrepareHandle_CommitsPreparedCapacity()
    {
        // Arrange
        using SqlCommand command = new();
        int[] pendingCapacities = { 8000 };
        typeof(SqlCommand).GetField("_pendingParameterByteCapacities",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, pendingCapacities);
        typeof(SqlCommand).GetField("_inPrepare",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, true);
        TdsReturnValueToken token = new();
        token.Value.Int32 = 123;

        // Act
        command.OnReturnValue(token, null!);

        // Assert
        Assert.False(command.InPrepare);
        Assert.Same(pendingCapacities, typeof(SqlCommand).GetField(
            "_preparedParameterByteCapacities", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(command));
        Assert.Equal(123, typeof(SqlCommand).GetField("_prepareHandle",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(command));
    }

    /// <summary>
    /// A null handle leaves no committed preparation capacity after a failed prepare.
    /// </summary>
    [Fact]
    public void OnReturnValue_NullPrepareHandle_DoesNotCommitPreparedCapacity()
    {
        // Arrange
        using SqlCommand command = new();
        typeof(SqlCommand).GetField("_pendingParameterByteCapacities",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, new[] { 8000 });
        typeof(SqlCommand).GetField("_inPrepare",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(command, true);
        TdsReturnValueToken token = new();
        token.Value.SetToNullOfType(SqlBuffer.StorageType.Int32);

        // Act
        command.OnReturnValue(token, null!);

        // Assert
        Assert.False(command.InPrepare);
        Assert.Null(typeof(SqlCommand).GetField("_preparedParameterByteCapacities",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(command));
    }

    /// <summary>
    /// Builds a declaration using a parser with the negotiated encoding and releases parameter ownership afterward.
    /// </summary>
    /// <param name="parameter">The parameter to validate and declare.</param>
    /// <param name="encoding">The encoding negotiated by the connection.</param>
    /// <returns>The SQL declaration emitted for the parameter.</returns>
    private static string BuildDeclaration(SqlParameter parameter, Encoding encoding)
    {
        TdsParser parser = new(false, false);
        typeof(TdsParser).GetField("_defaultEncoding", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(parser, encoding);
        using SqlCommand command = new();
        command.Parameters.Add(parameter);
        try
        {
            MethodInfo buildParamList = typeof(SqlCommand).GetMethod(
                "BuildParamList", BindingFlags.Instance | BindingFlags.NonPublic)!;
            string declaration = (string)buildParamList.Invoke(
                command, new object[] { parser, command.Parameters, false })!;

            return declaration;
        }
        finally
        {
            // Disposing a command does not release its parameters for the next declaration.
            command.Parameters.Clear();
        }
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

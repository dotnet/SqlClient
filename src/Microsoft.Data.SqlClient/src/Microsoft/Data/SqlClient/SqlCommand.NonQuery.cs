// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Utilities;

#if NETFRAMEWORK
using System.Security.Permissions;
#endif

namespace Microsoft.Data.SqlClient
{
    /// <content>
    /// This partial contains the methods related to ExecuteNonQuery public API.
    /// </content>
    public sealed partial class SqlCommand
    {
        #region Public/Internal Methods

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/BeginExecuteNonQuery[@name="default"]/*'/>
        #if NETFRAMEWORK
        [HostProtection(ExternalThreading = true)]
        #endif
        public IAsyncResult BeginExecuteNonQuery() =>
            BeginExecuteNonQuery(callback: null, stateObject: null);

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/BeginExecuteNonQuery[@name="AsyncCallbackAndStateObject"]/*'/>
        #if NETFRAMEWORK
        [HostProtection(ExternalThreading = true)]
        #endif
        public IAsyncResult BeginExecuteNonQuery(AsyncCallback callback, object stateObject)
        {
            #if NETFRAMEWORK
            SqlConnection.ExecutePermission.Demand();
            #endif

            SqlClientEventSource.Log.TryCorrelationTraceEvent(
                "SqlCommand.BeginExecuteNonQuery | API | Correlation | " +
                "Object Id {0}, " +
                "Activity Id {1}, " +
                "Client Connection Id {2}, " +
                "Command Text '{3}'",
                ObjectID,
                ActivityCorrelator.Current,
                _activeConnection?.ClientConnectionId,
                CommandText);

            return BeginExecuteNonQueryInternal(
                CommandBehavior.Default,
                callback,
                stateObject,
                timeout: 0,
                isRetry: false);
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/EndExecuteNonQuery[@name="IAsyncResult"]/*'/>
        public int EndExecuteNonQuery(IAsyncResult asyncResult)
        {
            try
            {
                return EndExecuteNonQueryInternal(asyncResult);
            }
            finally
            {
                SqlClientEventSource.Log.TryCorrelationTraceEvent(
                    "SqlCommand.EndExecuteNonQuery | API | Correlation | " +
                    "Object Id {0}, " +
                    "Activity Id {1}, " +
                    "Client Connection Id {2}, " +
                    "Command Text '{3}'",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId,
                    CommandText);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteNonQuery[@name="default"]/*'/>
        public override int ExecuteNonQuery()
        {
            #if NETFRAMEWORK
            SqlConnection.ExecutePermission.Demand();
            #endif

            // Reset _pendingCancel upon entry into any Execute - used to synchronize state
            // between entry into Execute* API and the thread obtaining the stateObject.
            _pendingCancel = false;

            using var diagnosticScope = s_diagnosticListener.CreateCommandScope(this, _transaction);

            using var eventScope = SqlClientEventScope.Create($"SqlCommand.ExecuteNonQuery | API | Object Id {ObjectID}");
            SqlClientEventSource.Log.TryCorrelationTraceEvent(
                "SqlCommand.ExecuteNonQuery | API | Correlation | " +
                "Object Id {0}, " +
                "Activity Id {1}, " +
                "Client Connection Id {2}, " +
                "Command Text '{3}'",
                ObjectID,
                ActivityCorrelator.Current,
                _activeConnection?.ClientConnectionId,
                CommandText);

            SqlStatistics statistics = null;
            bool success = false;
            int? sqlExceptionNumber = null;
            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);
                WriteBeginExecuteEvent();

                if (IsProviderRetriable)
                {
                    InternalExecuteNonQueryWithRetry(
                        sendToPipe: false,
                        timeout: CommandTimeout,
                        usedCache: out _,
                        asyncWrite: false,
                        isRetry: false);
                }
                else
                {
                    InternalExecuteNonQuery(
                        completion: null,
                        sendToPipe: false,
                        timeout: CommandTimeout,
                        usedCache: out _);
                }

                success = true;

                return _rowsAffected;
            }
            catch (Exception ex)
            {
                diagnosticScope.SetException(ex);

                if (ex is SqlException sqlException)
                {
                    sqlExceptionNumber = sqlException.Number;
                }

                throw;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
                WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: true);
            }
        }

        /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlClient/SqlCommand.xml' path='docs/members[@name="SqlCommand"]/ExecuteNonQueryAsync[@name="CancellationToken"]/*'/>
        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) =>
            IsProviderRetriable
                ? InternalExecuteNonQueryWithRetryAsync(cancellationToken)
                : InternalExecuteNonQueryAsync(cancellationToken);

        #endregion

        #region Private Methods

        // @TODO: This can be inlined into InternalExecuteNonQueryAsync before restructuring into async pathway
        private IAsyncResult BeginExecuteNonQueryAsync(AsyncCallback callback, object stateObject, CancellationToken cancellationToken)
        {
            SqlClientEventSource.Log.TryCorrelationTraceEvent(
                "SqlCommand.BeginExecuteNonQueryAsync | API | Correlation | " +
                "Object Id {0}, " +
                "Activity Id {1}, " +
                "Client Connection Id {2}, " +
                "Command Text '{3}'",
                ObjectID,
                ActivityCorrelator.Current,
                _activeConnection?.ClientConnectionId,
                CommandText);

            return BeginExecuteNonQueryInternal(
                CommandBehavior.Default,
                callback,
                stateObject,
                CommandTimeout,
                isRetry: false,
                asyncWrite: true,
                cancellationToken);
        }

        private IAsyncResult BeginExecuteNonQueryInternal(
            CommandBehavior behavior,
            AsyncCallback callback,
            object stateObject,
            int timeout,
            bool isRetry,
            bool asyncWrite = false,
            CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<object> globalCompletion = new TaskCompletionSource<object>(stateObject);
            TaskCompletionSource<object> localCompletion = new TaskCompletionSource<object>(stateObject);

            if (!isRetry)
            {
                // Reset _pendingCancel upon entry into any Execute - used to synchronize state
                // between entry into Execute* API and the thread obtaining the stateObject.
                _pendingCancel = false;

                // Special case - done outside of try/catches to prevent putting a stateObj back
                // into pool when we should not.
                ValidateAsyncCommand();
            }

            SqlStatistics statistics = null;
            try
            {
                if (!isRetry)
                {
                    statistics = SqlStatistics.StartTimer(Statistics);
                    WriteBeginExecuteEvent();
                }

                bool usedCache;
                try
                {
                    // InternalExecuteNonQuery already has reliability block, but if it fails, it
                    // will not put stateObj back into pool.
                    Task execNonQuery = InternalExecuteNonQuery(
                        localCompletion,
                        sendToPipe: false,
                        timeout,
                        out usedCache,
                        asyncWrite,
                        isRetry,
                        methodName: nameof(BeginExecuteNonQuery),
                        cancellationToken);

                    if (execNonQuery is not null)
                    {
                        AsyncHelper.ContinueTaskWithState(
                            taskToContinue: execNonQuery,
                            taskCompletionSource: localCompletion,
                            state1: this,
                            state2: localCompletion,
                            onSuccess: static (sqlCommand, localCompletion) =>
                            {
                                sqlCommand.BeginExecuteNonQueryInternalReadStage(localCompletion);
                            });
                    }
                    else
                    {
                        BeginExecuteNonQueryInternalReadStage(localCompletion);
                    }
                }
                catch (Exception e) when (ADP.IsCatchableOrSecurityExceptionType(e))
                {
                    // For async, RunExecuteReader will never put the stateObj back into the pool,
                    // so, do so now.
                    ReliablePutStateObject();
                    throw;
                }
                // Allow other exceptions to bubble up as-is.

                // When we use query caching for parameter encryption we need to retry on specific errors.
                // In these cases finalize the call internally and trigger a retry when needed.
                // @TODO: store this method call in a variable, it's faaaaar too big to be used in an if statement
                if (
                    !TriggerInternalEndAndRetryIfNecessary(
                        behavior,
                        stateObject,
                        timeout,
                        usedCache,
                        isRetry,
                        asyncWrite,
                        globalCompletion,
                        localCompletion,
                        endFunc: static (SqlCommand command, IAsyncResult asyncResult, bool isInternal, string endMethod) =>
                        {
                            return command.InternalEndExecuteNonQuery(asyncResult, isInternal, endMethod);
                        },
                        retryFunc: (SqlCommand command, CommandBehavior behavior, AsyncCallback callback, object stateObject, int timeout, bool isRetry, bool asyncWrite) =>
                        {
                            return command.BeginExecuteNonQueryInternal(behavior, callback, stateObject, timeout, isRetry, asyncWrite, cancellationToken);
                        },
                        endMethod: nameof(EndExecuteNonQuery),
                        cancellationToken))
                {
                    globalCompletion = localCompletion;
                }

                // Add callback after work is done to avoid overlapping Begin/End methods
                if (callback is not null)
                {
                    globalCompletion.Task.ContinueWith(
                        static (task, state) => ((AsyncCallback)state)(task),
                        state: callback);
                }

                return globalCompletion.Task;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
            }
        }

        private void BeginExecuteNonQueryInternalReadStage(TaskCompletionSource<object> completion)
        {
            // Read SNI does not have catches for async exceptions, handle here.

            try
            {
                // Must finish caching information before ReadSni which can activate the callback
                // before returning.
                CachedAsyncState.SetActiveConnectionAndResult(
                    completion,
                    nameof(EndExecuteNonQuery),
                    _activeConnection);
                _stateObj.ReadSni(completion);
            }
            // @TODO: CER Exception Handling was removed here (see GH#3581)
            catch (Exception)
            {
                // Similarly, if an exception occurs put the stateObj back into the pool.
                // and reset async cache information to allow a second async execute
                CachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();

                // ReadSni may fault the completion before throwing, or a connection close may
                // fault it later. The caller receives the rethrown exception and may never be
                // given the completion's task, so observe any fault to prevent a
                // TaskScheduler.UnobservedTaskException for an error already reported.
                completion.Task.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted |
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw;
            }
        }

        private void CleanupAfterExecuteNonQueryAsync(Task<int> task, TaskCompletionSource<int> source, Guid operationId)
        {
            if (task.IsFaulted)
            {
                Exception e = task.Exception?.InnerException;

                s_diagnosticListener.WriteCommandError(operationId, this, _transaction, e);

                source.SetException(e);
            }
            else if (task.IsCanceled)
            {
                s_diagnosticListener.WriteCommandAfter(operationId, this, _transaction);

                source.SetCanceled();
            }
            else
            {
                // Task successful
                s_diagnosticListener.WriteCommandAfter(operationId, this, _transaction);

                source.SetResult(task.Result);
            }
        }

        // @TODO: This can be inlined into InternalExecuteNonQueryAsync before restructuring into async pathway
        internal int EndExecuteNonQueryAsync(IAsyncResult asyncResult)
        {
            Debug.Assert(!_internalEndExecuteInitiated || _stateObj == null);

            SqlClientEventSource.Log.TryCorrelationTraceEvent(
                "SqlCommand.EndExecuteNonQueryAsync | Info | Correlation | " +
                "Object Id {0}, " +
                "Activity Id {1}, " +
                "Client Connection Id {2}, " +
                "Command Text '{3}'",
                ObjectID,
                ActivityCorrelator.Current,
                _activeConnection?.ClientConnectionId,
                CommandText);

            Exception asyncException = ((Task)asyncResult).Exception;
            if (asyncException is not null)
            {
                // Leftover exception from the Begin...InternalReadStage
                CachedAsyncState?.ResetAsyncState();
                ReliablePutStateObject();
                throw asyncException.InnerException;
            }

            ThrowIfReconnectionHasBeenCanceled();
            if (((Task)asyncResult).IsCanceled && _stateObj is null)
            {
                throw new TaskCanceledException((Task)asyncResult);
            }

            // lock on _stateObj prevents races with close/cancel.
            // If we have already initiated the End call internally, we have already done that, so
            // no point doing it again.
            if (!_internalEndExecuteInitiated)
            {
                lock (_stateObj)
                {
                    return EndExecuteNonQueryInternal(asyncResult);
                }
            }

            return EndExecuteNonQueryInternal(asyncResult);
        }

        private int EndExecuteNonQueryInternal(IAsyncResult asyncResult)
        {
            SqlStatistics statistics = null;
            int? sqlExceptionNumber = null;
            bool success = false;

            try
            {
                statistics = SqlStatistics.StartTimer(Statistics);

                int result = (int)InternalEndExecuteNonQuery(
                    asyncResult,
                    isInternal: false,
                    endMethod: nameof(EndExecuteNonQuery));
                success = true;

                return result;
            }
            catch (Exception e)
            {
                if (e is SqlException sqlException)
                {
                    sqlExceptionNumber = sqlException.Number;
                }

                CachedAsyncState?.ResetAsyncState();

                if (ADP.IsCatchableExceptionType(e))
                {
                    ReliablePutStateObject();
                }

                throw;
            }
            finally
            {
                SqlStatistics.StopTimer(statistics);
                WriteEndExecuteEvent(success, sqlExceptionNumber, isSynchronous: false);
            }
        }

        // @TODO: Return int?
        private object InternalEndExecuteNonQuery(
            IAsyncResult asyncResult,
            bool isInternal, // @TODO: is this ever true?
            [CallerMemberName] string endMethod = "")
        {
            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.InternalEndExecuteNonQuery | INFO | " +
                "Object Id {0}, " +
                "Client Connection Id {1}, " +
                "MARS={2}, " +
                "AsyncCommandInProgress={3}",
                ObjectID,
                _activeConnection?.ClientConnectionId,
                _activeConnection?.Parser.MARSOn,
                _activeConnection?.AsyncCommandInProgress);

            VerifyEndExecuteState((Task)asyncResult, endMethod);
            WaitForAsyncResults(asyncResult, isInternal);

            // If column encryption is enabled, also check the state after waiting for the task.
            // It would be better to do this for all cases, but avoiding for compatibility reasons.
            if (IsColumnEncryptionEnabled)
            {
                VerifyEndExecuteState((Task)asyncResult, endMethod, fullCheckForColumnEncryption: true);
            }

            bool processFinallyBlock = true;
            try
            {
                // If this is not for internal usage, notify the dependency.
                // If we have already initiated the end internally, the reader should be ready, so
                // just return the rows affected.
                if (!isInternal)
                {
                    NotifyDependency();

                    if (_internalEndExecuteInitiated)
                    {
                        Debug.Assert(_stateObj is null);

                        // Reset the state since we exit early.
                        CachedAsyncState.ResetAsyncState();

                        return _rowsAffected;
                    }
                }

                CheckThrowSNIException();

                // @TODO: I swear I've seen this code before in this file.......
                // Only send over SQL Batch command if we are not a stored proc and have no parameters
                if (CommandType is CommandType.Text && GetParameterCount(_parameters) == 0)
                {
                    try
                    {
                        Debug.Assert(_stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
                        TdsOperationStatus result = _stateObj.Parser.TryRun(
                            RunBehavior.UntilDone,
                            cmdHandler: this,
                            dataStream: null,
                            bulkCopyHandler: null,
                            _stateObj,
                            out _);

                        if (result is not TdsOperationStatus.Done)
                        {
                            throw SQL.SynchronousCallMayNotPend();
                        }
                    }
                    finally
                    {
                        // Don't reset the state for internal end. The user end will do that eventually.
                        if (!isInternal)
                        {
                            CachedAsyncState.ResetAsyncState();
                        }
                    }
                }
                else
                {
                    // Otherwise, use a full-fledged execute that can handle params and stored sprocs
                    SqlDataReader reader = CompleteAsyncExecutionSynchronously(isInternal, forDescribeParameterEncryption: false);
                    reader?.Close();
                }
            }
            catch (Exception e)
            {
                processFinallyBlock = ADP.IsCatchableExceptionType(e);
                throw;
            }
            finally
            {
                if (processFinallyBlock)
                {
                    PutStateObject();
                }
            }

            Debug.Assert(_stateObj == null, "non-null state object in EndExecuteNonQuery");

            return _rowsAffected;
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        // @TODO: Restructure to make this a sync-only method
        private Task InternalExecuteNonQuery(
            TaskCompletionSource<object> completion,
            bool sendToPipe, // @TODO: Must always be false!
            int timeout,
            out bool usedCache,
            bool asyncWrite = false,
            bool isRetry = false,
            [CallerMemberName] string methodName = "",
            CancellationToken cancellationToken = default)
        {
            SqlClientEventSource.Log.TryTraceEvent(
                "SqlCommand.InternalExecuteNonQuery | INFO | " +
                "Object Id {0}, " +
                "Client Connection Id {1}, " +
                "AsyncCommandInProgress={2}",
                ObjectID,
                _activeConnection?.ClientConnectionId,
                _activeConnection?.AsyncCommandInProgress);

            bool isAsync = completion is not null;
            usedCache = false;

            SqlStatistics statistics = Statistics;
            _rowsAffected = -1;

            // @TODO: Break into smaller methods ("full" and "simple")

            // This function may throw for an invalid connection
            if (!isRetry)
            {
                ValidateCommand(isAsync, methodName);
            }

            // Only call after validate - requires non-null connection!
            CheckNotificationStateAndAutoEnlist();

            Task task = null;

            Debug.Assert(!sendToPipe, "Trying to send non-context command to pipe");

            // Always Encrypted generally operates only on parameterized queries. However,
            // enclave-based Always encrypted also supports unparameterized queries. We skip
            // this block for enclave-based always encrypted so that we can make a call to SQL
            // Server to get the encryption information
            if (!ShouldUseEnclaveBasedWorkflow && !_batchRPCMode &&
                CommandType is CommandType.Text && GetParameterCount(_parameters) == 0)
            {
                if (statistics is not null)
                {
                    // @TODO: IsDirty contains IsPrepared - this is confusing!
                    if (!IsDirty && IsPrepared)
                    {
                        statistics.SafeIncrement(ref statistics._preparedExecs);
                    }
                    else
                    {
                        statistics.SafeIncrement(ref statistics._unpreparedExecs);
                    }
                }

                // We should never get here for a retry since we only have retries for parameters.
                Debug.Assert(!isRetry);
                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.InternalExecuteNonQuery | INFO | " +
                    "Object Id {0}," +
                    " RPC execute method name {1}, " +
                    "isAsync {2}, " +
                    "isRetry {3}",
                    ObjectID,
                    methodName,
                    isAsync,
                    isRetry);

                task = RunExecuteNonQueryTds(methodName, isAsync, timeout, asyncWrite);
            }
            else
            {
                // Otherwise, use a full-fledged execute that can handle parameters and sprocs
                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.InternalExecuteNonQuery | INFO | " +
                    "Object Id {0}, " +
                    "RPC execute method name {1}, " +
                    "isAsync {2}, " +
                    "isRetry {3}",
                    ObjectID,
                    methodName,
                    isAsync,
                    isRetry);

                SqlDataReader reader = RunExecuteReader(
                    CommandBehavior.Default,
                    RunBehavior.UntilDone,
                    returnStream: false,
                    completion,
                    timeout,
                    out task,
                    out usedCache,
                    asyncWrite,
                    isRetry,
                    methodName,
                    cancellationToken);

                if (reader is not null)
                {
                    if (task is not null)
                    {
                        task = AsyncHelper.CreateContinuationTaskWithState(
                            task,
                            state: reader,
                            onSuccess: static state => ((SqlDataReader)state).Close());
                    }
                    else
                    {
                        reader.Close();
                    }
                }
            }

            return task;
            // @TODO: CER Exception Handling was removed here (see GH#3581)
        }

        private Task<int> InternalExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            #if NETFRAMEWORK
            SqlConnection.ExecutePermission.Demand();
            #endif

            SqlClientEventSource.Log.TryCorrelationTraceEvent(
                "SqlCommand.InternalExecuteNonQueryAsync | API | Correlation | " +
                "Object Id {0}, " +
                "Activity Id {1}, " +
                "Client Connection Id {2}, " +
                "Command Text '{3}'",
                ObjectID,
                ActivityCorrelator.Current,
                _activeConnection?.ClientConnectionId,
                CommandText);

            Guid operationId = s_diagnosticListener.WriteCommandBefore(this, _transaction);

            // Connection can be used as state in RegisterForConnectionCloseNotification continuation
            // to avoid an allocation so use it as the state value if possible but it can be changed if
            // you need it for a more important piece of data that justifies the tuple allocation later
            TaskCompletionSource<int> source = new TaskCompletionSource<int>(_activeConnection);

            CancellationTokenRegistration registration = new CancellationTokenRegistration();
            if (cancellationToken.CanBeCanceled)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    source.SetCanceled();
                    return source.Task;
                }

                registration = cancellationToken.Register(callback: s_cancelIgnoreFailure, state: this);
            }

            Task<int> returnedTask = source.Task;
            ExecuteNonQueryAsyncCallContext context = null;
            try
            {
                returnedTask = RegisterForConnectionCloseNotification(returnedTask);
                context = new ExecuteNonQueryAsyncCallContext();
                context.Set(this, source, registration, operationId);
                context.CancellationToken = cancellationToken;

                // @TODO: Replace with native async implementation, make Begin/End implementation rely on async implementation
                Task<int>.Factory.FromAsync(
                    beginMethod: static (callback, stateObject) =>
                    {
                        // @TODO: With C# 10/net6 add [StackTraceHidden]
                        return ((ExecuteNonQueryAsyncCallContext)stateObject).Command.BeginExecuteNonQueryAsync(
                            callback,
                            stateObject,
                            ((ExecuteNonQueryAsyncCallContext)stateObject).CancellationToken);
                    },
                    endMethod: static asyncResult =>
                    {
                        // @TODO: With C# 10/net6 add [StackTraceHidden]
                        return ((ExecuteNonQueryAsyncCallContext)asyncResult.AsyncState).Command.EndExecuteNonQueryAsync(
                                asyncResult);
                    },
                    state: context
                ).ContinueWith(
                    static task =>
                    {
                        // @TODO: With C#/net6 add [StackTraceHidden]
                        ExecuteNonQueryAsyncCallContext context = (ExecuteNonQueryAsyncCallContext)task.AsyncState;
                        SqlCommand command = context.Command;
                        Guid operationId = context.OperationId;
                        TaskCompletionSource<int> source = context.TaskCompletionSource;

                        context.Dispose();

                        command.CleanupAfterExecuteNonQueryAsync(task, source, operationId);
                    },
                    scheduler: TaskScheduler.Default);
            }
            catch (Exception e)
            {
                s_diagnosticListener.WriteCommandError(operationId, this, _transaction, e);

                if (context is not null)
                {
                    context.Dispose();
                }
                else
                {
                    registration.Dispose();
                }
                source.SetException(e);
            }

            return returnedTask;
        }

        private Task InternalExecuteNonQueryWithRetry( // @TODO: Task is ignored
            bool sendToPipe,
            int timeout,
            out bool usedCache, // @TODO: Always discarded!
            bool asyncWrite,
            bool isRetry,
            [CallerMemberName] string methodName = "")
        {
            bool innerUsedCache = false;
            Task result = RetryLogicProvider.Execute(
                sender: this,
                function: () => InternalExecuteNonQuery(
                    completion: null,
                    sendToPipe,
                    timeout,
                    out innerUsedCache,
                    asyncWrite,
                    isRetry,
                    methodName));

            usedCache = innerUsedCache;
            return result;
        }

        private Task<int> InternalExecuteNonQueryWithRetryAsync(CancellationToken cancellationToken) =>
            RetryLogicProvider.ExecuteAsync(
                sender: this,
                function: () => InternalExecuteNonQueryAsync(cancellationToken),
                cancellationToken);

        // @TODO: Sort args, drop TDS from name
        // @TODO: Restructure to make this the common method for sync and async methods (not InternalExecuteNonQuery)
        private Task RunExecuteNonQueryTds(string methodName, bool isAsync, int timeout, bool asyncWrite)
        {
            Debug.Assert(!asyncWrite || isAsync, "AsyncWrite should be always accompanied by Async");

            bool processFinallyBlock = true;
            try
            {
                // @TODO: I suspect the reconnect and re-run process is used extensively through the code. We can likely factor this out.
                Task reconnectTask = _activeConnection.ValidateAndReconnect(beforeDisconnect: null, timeout);
                if (reconnectTask is not null)
                {
                    long reconnectionStart = ADP.TimerCurrent();
                    if (isAsync)
                    {
                        TaskCompletionSource<object> completion = new TaskCompletionSource<object>();
                        _activeConnection.RegisterWaitingForReconnect(completion.Task);
                        _reconnectionCompletionSource = completion;

                        // Basically, this RunExecuteNonQueryTds onto the end of the reconnection
                        RunExecuteNonQueryTdsSetupReconnnectContinuation(
                            methodName,
                            isAsync,
                            timeout,
                            asyncWrite,
                            reconnectTask,
                            reconnectionStart,
                            completion);
                        return completion.Task;
                    }
                    else
                    {
                        AsyncHelper.WaitForCompletion(
                            reconnectTask,
                            timeout,
                            static () => throw SQL.CR_ReconnectTimeout());
                        timeout = TdsParserStaticMethods.GetRemainingTimeout(timeout, reconnectionStart);
                    }
                }

                if (asyncWrite)
                {
                    _activeConnection.AddWeakReference(this, SqlReferenceCollection.CommandTag);
                }

                GetStateObject();

                // Reset the encryption state in case it has been set by a previous command.
                ResetEncryptionState();

                // We just send over the raw text with no annotation - no parameters are sent over,
                // no data reader is returned.
                SqlClientEventSource.Log.TryTraceEvent(
                    "SqlCommand.RunExecuteNonQueryTds | Info | " +
                    "Object Id {0}, " +
                    "Activity Id {1}, " +
                    "Client Connection Id {2}, " +
                    "Command executed as SQLBATCH, Command Text '{3}'",
                    ObjectID,
                    ActivityCorrelator.Current,
                    _activeConnection?.ClientConnectionId,
                    CommandText);

                Task executeTask = _stateObj.Parser.TdsExecuteSQLBatch(
                    CommandText,
                    timeout,
                    Notification,
                    _stateObj,
                    sync: true);
                Debug.Assert(executeTask is null, "Shouldn't get a task when doing sync writes");

                NotifyDependency();
                if (isAsync)
                {
                    _activeConnection.GetOpenTdsConnection(methodName).IncrementAsyncCount();
                }
                else
                {
                    Debug.Assert(_stateObj._syncOverAsync, "Should not attempt pends in a synchronous call");
                    TdsOperationStatus result = _stateObj.Parser.TryRun(
                        RunBehavior.UntilDone,
                        cmdHandler: this,
                        dataStream: null,
                        bulkCopyHandler: null,
                        _stateObj,
                        out _);

                    if (result is not TdsOperationStatus.Done)
                    {
                        throw SQL.SynchronousCallMayNotPend();
                    }
                }
            }
            catch (Exception e)
            {
                processFinallyBlock = ADP.IsCatchableExceptionType(e);
                throw;
            }
            finally
            {
                if (processFinallyBlock && !isAsync)
                {
                    // When executing Async, we need to keep the _stateObj alive...
                    PutStateObject();
                }
            }

            return null;
        }

        /// <remarks>
        /// Since we use CompareExchange, we cannot make the reconnect success continuation static.
        /// Thus, we cannot use the "WithState" continuation helper. If this was part of
        /// RunExecuteNonQueryTds, we would be allocating the lambda each time. So, we make this a
        /// separate method.
        /// </remarks>
        // @TODO: Sort args, fix name
        private void RunExecuteNonQueryTdsSetupReconnnectContinuation(
            string methodName,
            bool isAsync,
            int timeout,
            bool asyncWrite,
            Task reconnectTask,
            long reconnectionStart,
            TaskCompletionSource<object> completion)
        {
            CancellationTokenSource timeoutCts = new CancellationTokenSource();
            AsyncHelper.SetTimeoutException(
                completion,
                timeout,
                static () => SQL.CR_ReconnectTimeout(),
                timeoutCts.Token);

            AsyncHelper.ContinueTask(
                reconnectTask,
                completion,
                onSuccess: () =>
                {
                    if (completion.Task.IsCompleted)
                    {
                        timeoutCts.Cancel();
                        timeoutCts.Dispose();
                        return;
                    }

                    Interlocked.CompareExchange(ref _reconnectionCompletionSource, null, completion);
                    timeoutCts.Cancel();
                    timeoutCts.Dispose();

                    Task subTask = RunExecuteNonQueryTds(
                        methodName,
                        isAsync,
                        TdsParserStaticMethods.GetRemainingTimeout(timeout, reconnectionStart),
                        asyncWrite);

                    if (subTask is null)
                    {
                        completion.SetResult(null);
                    }
                    else
                    {
                        AsyncHelper.ContinueTaskWithState(
                            subTask,
                            completion,
                            state: completion,
                            onSuccess: static state => ((TaskCompletionSource<object>)state).SetResult(null));
                    }
                },
                onFailure: _ =>
                {
                    timeoutCts.Cancel();
                    timeoutCts.Dispose();
                },
                onCancellation: () =>
                {
                    timeoutCts.Cancel();
                    timeoutCts.Dispose();
                });
        }

        #endregion

        internal sealed class ExecuteNonQueryAsyncCallContext
            : AAsyncCallContext<SqlCommand, int, CancellationTokenRegistration>
        {
            public CancellationToken CancellationToken { get; set; }

            public SqlCommand Command => _owner;

            public Guid OperationId { get; set; }

            public TaskCompletionSource<int> TaskCompletionSource => _source;

            public void Set(
                SqlCommand command,
                TaskCompletionSource<int> source,
                CancellationTokenRegistration disposable,
                Guid operationId)
            {
                base.Set(command, source, disposable);
                OperationId = operationId;
            }

            protected override void AfterCleared(SqlCommand owner)
            {
                DbConnectionInternal internalConnection = owner?._activeConnection?.InnerConnection;
                if (internalConnection is SqlConnectionInternal sqlInternalConnection)
                {
                    sqlInternalConnection.CachedContexts.TrySetCommandExecuteNonQueryAsyncContext(this);
                }
            }

            protected override void Clear()
            {
                OperationId = Guid.Empty;
                CancellationToken = default;
            }
        }
    }
}

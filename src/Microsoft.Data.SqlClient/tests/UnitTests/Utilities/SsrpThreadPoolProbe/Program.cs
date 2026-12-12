// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace Microsoft.Data.SqlClient.UnitTests.Utilities
{
    /// <summary>
    /// Exercises SSRP with its completion worker occupied in a disposable process.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            try
            {
                VerifyResponse(args[0]);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void VerifyResponse(string driverPath)
        {
            // Arrange
            using ManualResetEventSlim workerStarted = new();
            using ManualResetEventSlim releaseWorker = new();
            using ReceiveListener listener = new();
            int workerFinished = 0;
            Assembly driver = Assembly.LoadFrom(driverPath);
            Console.WriteLine("Driver under test: " + driver.Location);
            if (!string.Equals(driver.Location, Path.GetFullPath(driverPath),
                StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The requested driver binary was not loaded.");
            }

            Type type = driver.GetType("Microsoft.Data.SqlClient.ManagedSni.SsrpClient", true)!;
            MethodInfo method = type.GetMethod("SendUDPRequest",
                BindingFlags.Static | BindingFlags.NonPublic, null,
                [typeof(IPEndPoint), typeof(byte[])], null)
                ?? throw new MissingMethodException(type.FullName, "SendUDPRequest");

            // Restrict only this child process, never the test runner's shared pool.
            ThreadPool.GetMinThreads(out _, out int minIo);
            ThreadPool.GetMaxThreads(out _, out int maxIo);
            if (!ThreadPool.SetMinThreads(1, minIo) || !ThreadPool.SetMaxThreads(1, maxIo))
            {
                throw new InvalidOperationException("Could not constrain the child ThreadPool.");
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                workerStarted.Set();
                releaseWorker.Wait();
                Volatile.Write(ref workerFinished, 1);
            });
            if (!workerStarted.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("The child ThreadPool worker did not start.");
            }

            using UdpClient server = new(new IPEndPoint(IPAddress.Loopback, 0));
            server.Client.ReceiveTimeout = 10000;
            IPEndPoint endPoint = (IPEndPoint)server.Client.LocalEndPoint!;
            byte[] expected = [5, 1, 0, 66];
            Exception? responderError = null;
            int transportFinished = 0;
            Thread responder = new(() =>
            {
                try
                {
                    IPEndPoint peer = new(IPAddress.Any, 0);
                    server.Receive(ref peer);
                    using Process process = Process.GetCurrentProcess();
                    if (!SpinWait.SpinUntil(() =>
                        Volatile.Read(ref transportFinished) != 0 ||
                        IsWaiting(process, listener.CallerThreadId), TimeSpan.FromSeconds(10)) ||
                        Volatile.Read(ref transportFinished) != 0)
                    {
                        throw new TimeoutException(
                            "The transport finished before its receive wait could be observed.");
                    }

                    // The trace alone precedes ReceiveAsync; wait for its caller to block too.
                    server.Send(expected, expected.Length, peer);
                    Console.WriteLine("Peer sent four bytes with the completion worker occupied.");
                }
                catch (Exception error)
                {
                    responderError = error;
                }
            });
            responder.Start();

            object result;
            try
            {
                // Act
                // The caller and peer have dedicated threads; only I/O completion needs the pool.
                result = method.Invoke(null, [endPoint, new byte[] { 4, 0 }])
                    ?? throw new InvalidOperationException("SSRP returned no result.");
            }
            finally
            {
                // Cleanup
                Volatile.Write(ref transportFinished, 1);
                releaseWorker.Set();
                if (!SpinWait.SpinUntil(() => Volatile.Read(ref workerFinished) != 0,
                    TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The child ThreadPool worker did not finish.");
                }

                if (!responder.Join(TimeSpan.FromSeconds(15)))
                {
                    throw new TimeoutException("The loopback peer did not finish.");
                }
            }

            // Assert
            if (responderError is not null)
            {
                throw new InvalidOperationException("The loopback peer failed.", responderError);
            }

            FieldInfo responseField = result.GetType().GetField("ResponsePacket")
                ?? throw new MissingFieldException(result.GetType().FullName, "ResponsePacket");
            FieldInfo errorField = result.GetType().GetField("Error")
                ?? throw new MissingFieldException(result.GetType().FullName, "Error");
            byte[]? response = (byte[]?)responseField.GetValue(result);
            if (errorField.GetValue(result) is Exception transportError)
            {
                throw new InvalidOperationException("The SSRP transport failed.", transportError);
            }

            if (response is null || !response.SequenceEqual(expected))
            {
                throw new InvalidOperationException(
                    "SSRP missed the response while its completion worker was occupied.");
            }
        }

        private static bool IsWaiting(Process process, long threadId)
        {
            if (threadId == 0)
            {
                return false;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                // THREAD_BASIC_INFO contains ten integers; run_state is the seventh.
                const uint ThreadBasicInfo = 3;
                const int ThreadBasicInfoCount = 10;
                const int ThreadWaiting = 3;
                int[] info = new int[ThreadBasicInfoCount];
                uint count = ThreadBasicInfoCount;
                int error = GetMachThreadInfo(checked((uint)threadId), ThreadBasicInfo,
                    info, ref count);
                if (error != 0 || count != ThreadBasicInfoCount)
                {
                    throw new InvalidOperationException(
                        $"Could not query Mach thread {threadId}: error {error}, count {count}.");
                }

                return info[6] == ThreadWaiting;
            }

            int processThreadId = unchecked((int)threadId);
            process.Refresh();
            foreach (ProcessThread thread in process.Threads)
            {
                if (thread.Id == processThreadId)
                {
                    return thread.ThreadState == System.Diagnostics.ThreadState.Wait;
                }
            }

            throw new InvalidOperationException(
                $"The transport's OS thread {threadId} (ProcessThread.Id {processThreadId}) " +
                "was not found.");
        }

        /// <summary>
        /// Gets the calling macOS thread's pthread handle.
        /// </summary>
        /// <returns>The current pthread handle.</returns>
        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "pthread_self")]
        private static extern IntPtr GetCurrentPthread();

        /// <summary>
        /// Gets a borrowed Mach port identifying a live pthread in this process.
        /// </summary>
        /// <param name="thread">The pthread handle.</param>
        /// <returns>The existing thread port; the caller must not deallocate it.</returns>
        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "pthread_mach_thread_np")]
        private static extern uint GetPthreadMachThread(IntPtr thread);

        /// <summary>
        /// Queries a Mach thread's state without translating libproc or EventSource identifiers.
        /// </summary>
        /// <param name="thread">The borrowed port for the live caller thread.</param>
        /// <param name="flavor">The native thread information flavor.</param>
        /// <param name="info">The output buffer of 32-bit native integers.</param>
        /// <param name="count">The buffer capacity, then returned length, in integers.</param>
        /// <returns>Zero on success, otherwise a Mach error code.</returns>
        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "thread_info")]
        private static extern int GetMachThreadInfo(uint thread, uint flavor,
            [Out] int[] info, ref uint count);

        private sealed class ReceiveListener : EventListener
        {
            private static readonly PropertyInfo s_osThreadIdProperty =
                typeof(EventWrittenEventArgs).GetProperty("OSThreadId")
                ?? throw new MissingMemberException(typeof(EventWrittenEventArgs).FullName,
                    "OSThreadId");

            private long _callerThreadId;

            internal long CallerThreadId => Interlocked.Read(ref _callerThreadId);

            protected override void OnEventSourceCreated(EventSource eventSource)
            {
                if (eventSource.Name == "Microsoft.Data.SqlClient.EventSource")
                {
                    EnableEvents(eventSource, EventLevel.Informational, (EventKeywords)2048);
                }
            }

            protected override void OnEventWritten(EventWrittenEventArgs eventData)
            {
                if (eventData.EventId == 19 && eventData.Payload is { Count: > 0 } payload &&
                    payload[0] is string message &&
                    message.Contains("SsrpClient.SendUDPRequest") &&
                    message.EndsWith("Waiting for UDP Client to fetch Port info.",
                        StringComparison.Ordinal))
                {
                    // Mach ports avoid macOS libproc/EventSource identifier translation.
                    long callerThreadId = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                        ? GetPthreadMachThread(GetCurrentPthread())
                        : (long)s_osThreadIdProperty.GetValue(eventData)!;
                    Interlocked.Exchange(ref _callerThreadId, callerThreadId);
                }
            }
        }
    }
}

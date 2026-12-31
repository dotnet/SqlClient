// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.ManagedSni;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.ManagedSni
{
    public class ConcurrentQueueSemaphoreTest
    {
        [Fact]
        public async Task WaitAsync_CanceledFirstWaiter_CancelsPromptlyAndDoesNotStrandNextWaiterOrLeakPermit()
        {
            var semaphore = new ConcurrentQueueSemaphore(1);
            await semaphore.WaitAsync(CancellationToken.None);

            using var cts1 = new CancellationTokenSource();
            Task waiter1 = semaphore.WaitAsync(cts1.Token);
            Task waiter2 = semaphore.WaitAsync(CancellationToken.None);

            cts1.Cancel();

            Task w1Completed = await Task.WhenAny(waiter1, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(waiter1, w1Completed);
            Assert.True(waiter1.IsCanceled, $"Expected waiter1 to be canceled, but status was {waiter1.Status}.");

            semaphore.Release();

            Task w2Completed = await Task.WhenAny(waiter2, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(waiter2, w2Completed);
            Assert.True(waiter2.IsCompletedSuccessfully, $"Expected waiter2 to acquire permit, but status was {waiter2.Status}.");

            // Release waiter2's permit and verify the permit was not leaked (next WaitAsync completes immediately).
            semaphore.Release();
            Task waiter3 = semaphore.WaitAsync(CancellationToken.None);
            Assert.True(waiter3.IsCompletedSuccessfully);
        }

        [Fact]
        public async Task WaitAsync_MaintainsFifoOrdering()
        {
            var semaphore = new ConcurrentQueueSemaphore(1);
            await semaphore.WaitAsync(CancellationToken.None);

            var order = new List<int>();
            Task w1 = semaphore.WaitAsync(CancellationToken.None).ContinueWith(_ => { lock (order) order.Add(1); }, TaskScheduler.Default);
            Task w2 = semaphore.WaitAsync(CancellationToken.None).ContinueWith(_ => { lock (order) order.Add(2); }, TaskScheduler.Default);
            Task w3 = semaphore.WaitAsync(CancellationToken.None).ContinueWith(_ => { lock (order) order.Add(3); }, TaskScheduler.Default);

            semaphore.Release();
            await w1;
            semaphore.Release();
            await w2;
            semaphore.Release();
            await w3;

            Assert.Equal(new[] { 1, 2, 3 }, order);
        }
    }
}

#endif

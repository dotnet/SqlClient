// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    /// <summary>
    /// This class implements a FIFO Queue with semaphore semantics for ordered execution of parallel tasks.
    /// Currently used in Managed SNI (SNISslStream / SNINetworkStream) to serialize async read/write operations.
    /// </summary>
    internal sealed partial class ConcurrentQueueSemaphore
    {
        private readonly object _lock = new();
        private readonly LinkedList<Waiter> _waiters = new();
        private int _currentCount;

        public ConcurrentQueueSemaphore(int initialCount)
        {
            if (initialCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(initialCount));
            }

            _currentCount = initialCount;
        }

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            Waiter waiter;
            lock (_lock)
            {
                if (_currentCount > 0 && _waiters.Count == 0)
                {
                    _currentCount--;
                    return Task.CompletedTask;
                }

                waiter = new Waiter(this, cancellationToken);
                waiter.Node = _waiters.AddLast(waiter);
            }

            if (cancellationToken.CanBeCanceled)
            {
                CancellationTokenRegistration registration = cancellationToken.Register(
                    static state => ((Waiter)state).Cancel(),
                    waiter,
                    useSynchronizationContext: false);

                bool shouldDispose;
                lock (_lock)
                {
                    if (waiter.Node is null)
                    {
                        shouldDispose = true;
                    }
                    else
                    {
                        waiter.Registration = registration;
                        shouldDispose = false;
                    }
                }

                if (shouldDispose)
                {
                    registration.Dispose();
                }
            }

            return waiter.Task;
        }

        public void Release()
        {
            Waiter toWake = null;
            CancellationTokenRegistration registration = default;

            lock (_lock)
            {
                if (_waiters.First is { } first)
                {
                    toWake = first.Value;
                    _waiters.RemoveFirst();
                    toWake.Node = null;
                    registration = toWake.Registration;
                    toWake.Registration = default;
                }
                else
                {
                    _currentCount++;
                }
            }

            if (toWake is not null)
            {
                registration.Dispose();
                toWake.TrySetResult(true);
            }
        }

        private sealed class Waiter : TaskCompletionSource<bool>
        {
            private readonly ConcurrentQueueSemaphore _owner;
            private readonly CancellationToken _cancellationToken;

            internal LinkedListNode<Waiter> Node;
            internal CancellationTokenRegistration Registration;

            internal Waiter(ConcurrentQueueSemaphore owner, CancellationToken cancellationToken)
                : base(TaskCreationOptions.RunContinuationsAsynchronously)
            {
                _owner = owner;
                _cancellationToken = cancellationToken;
            }

            internal void Cancel()
            {
                bool removed = false;
                CancellationTokenRegistration registration = default;

                lock (_owner._lock)
                {
                    if (Node is not null)
                    {
                        _owner._waiters.Remove(Node);
                        Node = null;
                        removed = true;
                        registration = Registration;
                        Registration = default;
                    }
                }

                if (removed)
                {
                    registration.Dispose();
                    TrySetCanceled(_cancellationToken);
                }
            }
        }
    }
}

#endif

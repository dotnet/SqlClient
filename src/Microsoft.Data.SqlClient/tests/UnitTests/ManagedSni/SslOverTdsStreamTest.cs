// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.ManagedSni;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.ManagedSni
{
    public class SslOverTdsStreamTest
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WriteAsync_ForwardsCancellationTokenToFlushAsync(bool encapsulate)
        {
            using var inner = new TokenCapturingStream();
            using var stream = new SslOverTdsStream(inner);
            if (!encapsulate)
            {
                stream.FinishHandshake();
            }

            using var cts = new CancellationTokenSource();

            await stream.WriteAsync(new ReadOnlyMemory<byte>(new byte[] { 1, 2, 3, 4 }), cts.Token);

            Assert.Equal(cts.Token, inner.ObservedFlushToken);
        }

        [Fact]
        public async Task WriteAsync_Passthrough_AwaitsIncompleteFlushAsync()
        {
            var flushCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var inner = new TokenCapturingStream(flushCompletion.Task);
            using var stream = new SslOverTdsStream(inner);
            stream.FinishHandshake();

            using var cts = new CancellationTokenSource();
            ValueTask writeTask = stream.WriteAsync(new ReadOnlyMemory<byte>(new byte[] { 1, 2, 3, 4 }), cts.Token);

            Assert.False(writeTask.IsCompleted);
            Assert.Equal(cts.Token, inner.ObservedFlushToken);

            flushCompletion.SetResult();
            await writeTask;
        }

        private sealed class TokenCapturingStream : Stream
        {
            private readonly Task _flushTask;

            public TokenCapturingStream(Task? flushTask = null)
            {
                _flushTask = flushTask ?? Task.CompletedTask;
            }

            public CancellationToken ObservedFlushToken { get; private set; }
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;
            public override long Position { get; set; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => 0;
            public override long Seek(long offset, SeekOrigin origin) => 0;
            public override void SetLength(long value) { }
            public override void Write(byte[] buffer, int offset, int count) { }
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
                => ValueTask.CompletedTask;
            public override Task FlushAsync(CancellationToken cancellationToken)
            {
                ObservedFlushToken = cancellationToken;
                return _flushTask;
            }
        }
    }
}

#endif

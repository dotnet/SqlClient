// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using Microsoft.Data.SqlClient.NativeSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    /// <summary>
    /// Tests <see cref="TdsParser"/> in-process, on received bytes that the tests provide.
    /// </summary>
    public sealed class TdsParserTests
    {
        /// <summary>
        /// Number of characters in the value. The pool rounds the rented buffer up to 1,048,576
        /// characters, a size that no other test is likely to rent at the same time.
        /// </summary>
        private const int ValueLength = 600_000;

        /// <summary>
        /// Number of characters in each PLP chunk of the value.
        /// </summary>
        private const int ChunkLength = 1_000;

        /// <summary>
        /// Ensures that a replayed read that must wait for more data returns its rented buffer to
        /// the pool, without any characters of the value in it. With the compatibility async
        /// behaviour the read is replayed with a new rental for every packet, so a buffer that is
        /// not returned is a new allocation of the full value size per packet
        /// (https://github.com/dotnet/SqlClient/issues/5165).
        /// </summary>
        /// <param name="receivedChars">
        /// Number of characters received before the data runs out: exactly one chunk, one and a
        /// half chunks, or half a chunk.
        /// </param>
        [Theory]
        [InlineData(ChunkLength)]
        [InlineData(ChunkLength + ChunkLength / 2)]
        [InlineData(ChunkLength / 2)]
        public void TryReadPlpUnicodeCharsWithContinue_NeedMoreData_ReturnsClearedBuffer(
            int receivedChars)
        {
            // Arrange
            // The compatibility behaviour replays the value from its start and rents its buffer.
            using LocalAppContextSwitchesHelper switches = new()
            {
                UseCompatibilityProcessSni = true,
                UseCompatibilityAsyncBehaviour = true,
            };
            TdsParser parser = new(MARS: false, fAsynchronous: true);
            PendingStateObject stateObj = new(parser);
            try
            {
                parser._state = TdsParserState.OpenLoggedIn;
                stateObj.Receive(receivedChars);
                // Start a replay, as happens when a packet arrives for a read that was waiting.
                stateObj.PrepareReplaySnapshot();

                // The pool hands out the buffer that was returned last, so the read rents this one.
                // The read writes the value from index 0, so the marker shows that it used it.
                char[] pooled = ArrayPool<char>.Shared.Rent(ValueLength);
                Array.Clear(pooled, 0, pooled.Length);
                pooled[0] = '#';
                ArrayPool<char>.Shared.Return(pooled);

                // Act
                TdsOperationStatus status = parser.TryReadPlpUnicodeCharsWithContinue(
                    stateObj,
                    int.MaxValue,
                    out string value);
                char[] next = ArrayPool<char>.Shared.Rent(ValueLength);

                // Assert
                Assert.Equal(TdsOperationStatus.NeedMoreData, status);
                Assert.Null(value);
                Assert.Same(pooled, next);
                Assert.Equal(-1, Array.FindIndex(next, c => c != '\0'));
            }
            finally
            {
                // Cleanup
                stateObj.Dispose();
                parser._physicalStateObj.Dispose();
            }
        }

        /// <summary>
        /// A state object without a connection. A network read never completes, so the parser gets
        /// <see cref="TdsOperationStatus.NeedMoreData"/> when it has used the received bytes.
        /// </summary>
        private sealed class PendingStateObject : TdsParserStateObjectNative
        {
            /// <summary>
            /// A handle that is not null and never used: a read on a null handle fails as closed.
            /// </summary>
            private readonly SNIHandle _handle;

            /// <summary>
            /// Creates a state object that is not connected.
            /// </summary>
            /// <param name="parser">The parser that reads from this state object.</param>
            internal PendingStateObject(TdsParser parser)
                : base(parser)
            {
#if NETFRAMEWORK
                _handle = (SNIHandle)System.Runtime.Serialization.FormatterServices
                    .GetUninitializedObject(typeof(SNIHandle));
#else
                _handle = (SNIHandle)System.Runtime.CompilerServices.RuntimeHelpers
                    .GetUninitializedObject(typeof(SNIHandle));
#endif
                // The handle owns nothing, so there is nothing to release.
                GC.SuppressFinalize(_handle);
            }

            /// <inheritdoc/>
            internal override SessionHandle SessionHandle =>
                SessionHandle.FromNativeHandle(_handle);

            /// <inheritdoc/>
            internal override PacketHandle ReadAsync(SessionHandle handle, out uint error)
            {
                error = TdsEnums.SNI_SUCCESS_IO_PENDING;
                return default;
            }

            /// <summary>
            /// Puts the start of the value in the receive buffer and takes the snapshot that an
            /// async read of it starts with.
            /// </summary>
            /// <param name="chars">Number of characters of the value to receive.</param>
            internal void Receive(int chars)
            {
                int written = 0;
                for (int i = 0; i < chars; i++)
                {
                    if (i % ChunkLength == 0)
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(
                            _inBuff.AsSpan(written),
                            ChunkLength * sizeof(char));
                        written += sizeof(int);
                    }
                    BinaryPrimitives.WriteInt16LittleEndian(_inBuff.AsSpan(written), (short)'x');
                    written += sizeof(char);
                }

                _inBytesUsed = 0;
                _inBytesRead = written;
                _inBytesPacket = written;
                _longlen = ValueLength * sizeof(char);
                _longlenleft = 0;
                TimeoutTime = long.MaxValue; // no timeout
                _syncOverAsync = false;
                SetSnapshot();
            }
        }
    }
}

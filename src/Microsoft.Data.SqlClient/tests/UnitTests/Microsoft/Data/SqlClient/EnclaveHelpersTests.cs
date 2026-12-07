// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    /// <summary>Tests bounds checking before copying attestation components.</summary>
    public class EnclaveHelpersTests
    {
        /// <summary>Invalid slices must not advance the caller's offset.</summary>
        [Theory]
        [InlineData(-1, 1)]
        [InlineData(0, -1)]
        [InlineData(3, 0)]
        [InlineData(1, 2)]
        [InlineData(int.MaxValue, 1)]
        public void TakeBytesAndAdvance_InvalidSlice_ThrowsWithoutAdvancing(int offset, int count)
        {
            // Arrange
            byte[] payload = { 1, 2 };
            int originalOffset = offset;

            // Act
            Exception exception = Record.Exception(() => EnclaveHelpers.TakeBytesAndAdvance(payload, ref offset, count));

            // Assert
            Assert.IsAssignableFrom<ArgumentException>(exception);
            Assert.Equal(originalOffset, offset);
        }

        /// <summary>Exact-end and empty slices are legal and preserve component bytes.</summary>
        [Theory]
        [InlineData(0, 2)]
        [InlineData(1, 1)]
        [InlineData(2, 0)]
        public void TakeBytesAndAdvance_ValidSlice_ReturnsBytes(int offset, int count)
        {
            // Arrange
            byte[] payload = { 1, 2 };
            int start = offset;

            // Act
            byte[] result = EnclaveHelpers.TakeBytesAndAdvance(payload, ref offset, count);

            // Assert
            Assert.Equal(count, result.Length);
            Assert.Equal(start + count, offset);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(payload[start + i], result[i]);
            }
        }

#if NET
        /// <summary>A missing component is rejected before allocating its advertised size.</summary>
        [Fact]
        public void TakeBytesAndAdvance_OversizedComponent_RejectsBeforeAllocation()
        {
            // Arrange
            byte[] payload = new byte[4];
            int offset = 0;

            // Act
            Action action = () => EnclaveHelpers.TakeBytesAndAdvance(payload, ref offset, 1024 * 1024);

            // Assert
            AttestationTestData.AssertRejectedWithoutLargeAllocation<ArgumentException>(action);
        }
#endif
    }
}

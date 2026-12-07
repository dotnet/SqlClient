// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    /// <summary>Tests the two length-prefixed components of enclave key exchange.</summary>
    public class EnclaveDiffieHellmanInfoTests
    {
        /// <summary>Negative lengths and truncated combined bodies are rejected safely.</summary>
        [Theory]
        [InlineData(-1, 0)]
        [InlineData(0, -1)]
        [InlineData(3, 2)]
        public void Constructor_InvalidLengths_Throws(int keyLength, int signatureLength)
        {
            // Arrange
            byte[] payload = new byte[12];
            AttestationTestData.WriteLength(payload, 0, keyLength);
            AttestationTestData.WriteLength(payload, 4, signatureLength);

            // Act
            Exception exception = Record.Exception(() => new EnclaveDiffieHellmanInfo(payload, 0));

            // Assert
            Assert.IsAssignableFrom<ArgumentException>(exception);
        }

        /// <summary>A truncated length header cannot be used as key material.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(3)]
        [InlineData(7)]
        public void Constructor_TruncatedHeader_Throws(int length)
        {
            // Act
            Exception exception = Record.Exception(() => new EnclaveDiffieHellmanInfo(new byte[length], 0));

            // Assert
            Assert.IsAssignableFrom<ArgumentException>(exception);
        }

        /// <summary>Both components may end exactly at the enclosing buffer boundary.</summary>
        [Fact]
        public void Constructor_ExactBoundary_PreservesKeyAndSignature()
        {
            // Arrange
            byte[] payload = { 99, 2, 0, 0, 0, 1, 0, 0, 0, 10, 11, 12 };

            // Act
            var info = new EnclaveDiffieHellmanInfo(payload, 1);

            // Assert
            Assert.Equal(new byte[] { 10, 11 }, info.PublicKey);
            Assert.Equal(new byte[] { 12 }, info.PublicKeySignature);
            Assert.Equal(11, info.Size);
        }

#if NET
        /// <summary>Both lengths are validated before either component is allocated.</summary>
        [Theory]
        [InlineData(1024 * 1024, 0)]
        [InlineData(0, 1024 * 1024)]
        public void Constructor_OversizedComponent_RejectsBeforeAllocation(int keyLength, int signatureLength)
        {
            // Arrange
            byte[] payload = new byte[8];
            AttestationTestData.WriteLength(payload, 0, keyLength);
            AttestationTestData.WriteLength(payload, 4, signatureLength);

            // Act
            Action action = () => new EnclaveDiffieHellmanInfo(payload, 0);

            // Assert
            AttestationTestData.AssertRejectedWithoutLargeAllocation<ArgumentException>(action);
        }
#endif
    }
}

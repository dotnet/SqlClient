// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    /// <summary>Tests Azure response framing independently of token and signature verification.</summary>
    public class AzureAttestationInfoTests
    {
        /// <summary>Negative component lengths become normal attestation parse failures.</summary>
        [Theory]
        [InlineData(4)]
        [InlineData(8)]
        [InlineData(36)]
        [InlineData(40)]
        public void Constructor_InvalidComponentLength_Throws(int offset)
        {
            // Arrange
            byte[] payload = AttestationTestData.Response(SqlConnectionAttestationProtocol.AAS, new byte[] { 10, 11 }, new byte[] { 12 });
            AttestationTestData.WriteLength(payload, offset, -1);

            // Act
            Exception exception = Record.Exception(() => new AzureAttestationEnclaveProvider.AzureAttestationInfo(payload));

            // Assert
            Assert.IsType<SqlException>(exception);
        }

        /// <summary>Truncation at each framing boundary is rejected rather than reading another component.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(15)]
        [InlineData(24)]
        [InlineData(35)]
        [InlineData(43)]
        [InlineData(46)]
        public void Constructor_TruncatedResponse_Throws(int length)
        {
            // Arrange
            byte[] payload = AttestationTestData.Response(SqlConnectionAttestationProtocol.AAS, new byte[] { 10, 11 }, new byte[] { 12 });
            Array.Resize(ref payload, length);

            // Act
            Exception exception = Record.Exception(() => new AzureAttestationEnclaveProvider.AzureAttestationInfo(payload));

            // Assert
            Assert.IsType<SqlException>(exception);
        }

        /// <summary>Valid component boundaries retain the token, identity and key exchange bytes.</summary>
        [Fact]
        public void Constructor_ValidResponse_PreservesComponents()
        {
            // Arrange
            byte[] payload = AttestationTestData.Response(SqlConnectionAttestationProtocol.AAS, new byte[] { 10, 11 }, new byte[] { 12 });

            // Act
            var info = new AzureAttestationEnclaveProvider.AzureAttestationInfo(payload);

            // Assert
            Assert.Equal(42, info.SessionId);
            Assert.Equal(new byte[] { 1, 2, 3 }, info.Identity.PublicKey);
            Assert.Equal("token", info.AttestationToken.AttestationToken);
            Assert.Equal(new byte[] { 10, 11 }, info.EnclaveDHInfo.PublicKey);
            Assert.Equal(new byte[] { 12 }, info.EnclaveDHInfo.PublicKeySignature);
        }

#if NET
        /// <summary>Missing Azure components fail before allocation, including the shared key-exchange path.</summary>
        [Theory]
        [InlineData(4)]
        [InlineData(8)]
        [InlineData(36)]
        [InlineData(40)]
        public void Constructor_OversizedComponent_RejectsBeforeAllocation(int offset)
        {
            // Arrange
            byte[] payload = AttestationTestData.Response(SqlConnectionAttestationProtocol.AAS, new byte[] { 10, 11 }, new byte[] { 12 });
            AttestationTestData.WriteLength(payload, offset, 1024 * 1024);

            // Act
            Action action = () => new AzureAttestationEnclaveProvider.AzureAttestationInfo(payload);

            // Assert
            AttestationTestData.AssertRejectedWithoutLargeAllocation<SqlException>(action);
        }
#endif
    }
}

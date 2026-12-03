// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    /// <summary>Tests HGS component framing before certificate or report processing.</summary>
    public class AttestationInfoTests
    {
        /// <summary>Invalid component lengths are rejected before certificate parsing can hide the error.</summary>
        [Theory]
        [InlineData(4, -1)]
        [InlineData(8, -1)]
        [InlineData(12, -1)]
        [InlineData(12, 1024 * 1024)]
        public void Constructor_InvalidComponentLength_Throws(int offset, int length)
        {
            // Arrange
            byte[] payload = new byte[40];
            AttestationTestData.WriteLength(payload, offset, length);

            // Act
            Exception exception = Record.Exception(() => new AttestationInfo(payload));

            // Assert
            Assert.IsAssignableFrom<ArgumentException>(exception);
        }

        /// <summary>Truncated HGS framing fails before certificate processing.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(15)]
        [InlineData(35)]
        public void Constructor_TruncatedResponse_Throws(int length)
        {
            // Act
            Exception exception = Record.Exception(() => new AttestationInfo(new byte[length]));

            // Assert
            Assert.IsAssignableFrom<ArgumentException>(exception);
        }

#if NET
        /// <summary>All HGS component lengths are checked before copying identity or certificate bytes.</summary>
        [Theory]
        [InlineData(4)]
        [InlineData(8)]
        [InlineData(12)]
        public void Constructor_OversizedComponent_RejectsBeforeAllocation(int offset)
        {
            // Arrange
            byte[] payload = new byte[40];
            AttestationTestData.WriteLength(payload, offset, 1024 * 1024);

            // Act
            Action action = () => new AttestationInfo(payload);

            // Assert
            AttestationTestData.AssertRejectedWithoutLargeAllocation<ArgumentException>(action);
        }

        /// <summary>A complete HGS frame retains all components before separate cryptographic checks.</summary>
        [Fact]
        public void Constructor_ValidResponse_PreservesComponents()
        {
            // Arrange
            using RSA rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=AttestationParserTest", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            byte[] payload = AttestationTestData.Response(SqlConnectionAttestationProtocol.HGS, new byte[] { 10, 11 }, new byte[] { 12 }, certificate.Export(X509ContentType.Cert));

            // Act
            var info = new AttestationInfo(payload);
            using X509Certificate2 parsedCertificate = info.HealthReport.Certificate;

            // Assert
            Assert.Equal(certificate.RawData, parsedCertificate.RawData);
            Assert.Equal(42, info.SessionId);
            Assert.Equal(new byte[] { 1, 2, 3 }, info.Identity.PublicKey);
            Assert.Equal(new byte[] { 10, 11 }, info.EnclaveDHInfo.PublicKey);
            Assert.Equal(new byte[] { 12 }, info.EnclaveDHInfo.PublicKeySignature);
            Assert.Equal(EnclaveReport.SizeInPayload, info.EnclaveReportPackage.ReportAsBytes.Length);
        }
#endif
    }
}

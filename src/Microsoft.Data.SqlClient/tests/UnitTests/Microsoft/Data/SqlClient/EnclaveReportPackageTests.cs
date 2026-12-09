// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    /// <summary>Tests nested report lengths before signed data and signatures are copied.</summary>
    public class EnclaveReportPackageTests
    {
        /// <summary>A report's entire fixed identity must be inside the signed statement.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(223)]
        [InlineData(-1)]
        public void Constructor_InvalidSignedStatementSize_Throws(int size)
        {
            // Arrange
            byte[] payload = AttestationTestData.Report();
            AttestationTestData.WriteLength(payload, 12, size);

            // Act
            Exception exception = Record.Exception(() => new EnclaveReportPackage(payload));

            // Assert
            Assert.IsAssignableFrom<ArgumentException>(exception);
        }

        /// <summary>The declared report body must fit in the signed statement.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(225)]
        [InlineData(-1)]
        public void Constructor_InvalidReportSize_Throws(int size)
        {
            // Arrange
            byte[] payload = AttestationTestData.Report();
            AttestationTestData.WriteLength(payload, 24, size);

            // Act
            Exception exception = Record.Exception(() => new EnclaveReportPackage(payload));

            // Assert
            Assert.IsAssignableFrom<ArgumentException>(exception);
        }

        /// <summary>Missing fixed report bytes cannot be read from a signature or outside the package.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(23)]
        [InlineData(247)]
        [InlineData(250)]
        public void Constructor_TruncatedPackage_Throws(int length)
        {
            // Arrange
            byte[] payload = AttestationTestData.Report();
            Array.Resize(ref payload, length);

            // Act
            Exception exception = Record.Exception(() => new EnclaveReportPackage(payload));

            // Assert
            Assert.IsAssignableFrom<ArgumentException>(exception);
        }

#if NET
        /// <summary>Declared signed-data and signature lengths are bounded before either is copied.</summary>
        [Theory]
        [InlineData(12)]
        [InlineData(16)]
        public void Constructor_OversizedComponent_RejectsBeforeAllocation(int offset)
        {
            // Arrange
            byte[] payload = AttestationTestData.Report();
            AttestationTestData.WriteLength(payload, offset, 1024 * 1024);

            // Act
            Action action = () => new EnclaveReportPackage(payload);

            // Assert
            AttestationTestData.AssertRejectedWithoutLargeAllocation<ArgumentException>(action);
        }
#endif

        /// <summary>The signature cannot extend beyond the report package.</summary>
        [Theory]
        [InlineData(4)]
        [InlineData(-1)]
        public void Constructor_InvalidSignatureSize_Throws(int size)
        {
            // Arrange
            byte[] payload = AttestationTestData.Report();
            AttestationTestData.WriteLength(payload, 16, size);

            // Act
            Exception exception = Record.Exception(() => new EnclaveReportPackage(payload));

            // Assert
            Assert.IsAssignableFrom<ArgumentException>(exception);
        }

        /// <summary>Signed statement and signature retain their original bytes at an exact boundary.</summary>
        [Fact]
        public void Constructor_ValidPackage_PreservesSignedBytes()
        {
            // Arrange
            byte[] payload = AttestationTestData.Report();
            payload[payload.Length - 1] = 87;

            // Act
            var package = new EnclaveReportPackage(payload);

            // Assert
            Assert.Equal(EnclaveReport.SizeInPayload, package.ReportAsBytes.Length);
            Assert.Equal(new byte[] { 0, 0, 87 }, package.SignatureBlob);
            Assert.Equal((uint)payload.Length, package.PackageHeader.PackageSize);
        }
    }
}

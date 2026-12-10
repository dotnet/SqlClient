// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    /// <summary>Tests bounds checking and successful key exchange without an attestation service.</summary>
    [Collection("AsyncEnclaveProviderTests")]
    public class NoneAttestationEnclaveProviderTests
    {
        /// <summary>A missing key or signature must fail before allocating the declared component.</summary>
        [Theory]
        [InlineData(16)]
        [InlineData(20)]
        public void CreateEnclaveSession_OversizedComponent_RejectsBeforeAllocation(int lengthOffset)
        {
            // Arrange
            byte[] response = AttestationTestData.Response(SqlConnectionAttestationProtocol.None, Array.Empty<byte>(), Array.Empty<byte>());
            AttestationTestData.WriteLength(response, lengthOffset, 1024 * 1024);
            var provider = new NoneAttestationEnclaveProvider();
            EnclaveSessionParameters parameters = AttestationTestData.SessionParameters();

            // Act
            Action action = () => provider.CreateEnclaveSession(response, null, parameters, null, 0, out _, out _);

            // Assert
#if NET
            AttestationTestData.AssertRejectedWithoutLargeAllocation<ArgumentException>(action);
#else
            Assert.ThrowsAny<ArgumentException>(action);
#endif
        }

        /// <summary>Short fixed headers are rejected before session or key fields are read.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(3)]
        [InlineData(7)]
        [InlineData(15)]
        [InlineData(23)]
        public void CreateEnclaveSession_TruncatedHeader_Throws(int length)
        {
            // Arrange
            var provider = new NoneAttestationEnclaveProvider();

            // Act
            Action action = () => provider.CreateEnclaveSession(new byte[length], null, AttestationTestData.SessionParameters(), null, 0, out _, out _);

            // Assert
            Assert.ThrowsAny<ArgumentException>(action);
        }

        /// <summary>The async entry point uses the same bounded parser before key derivation.</summary>
        [Fact]
        public async Task CreateEnclaveSessionAsync_TruncatedSignature_Throws()
        {
            // Arrange
            byte[] response = AttestationTestData.Response(SqlConnectionAttestationProtocol.None, Array.Empty<byte>(), Array.Empty<byte>());
            AttestationTestData.WriteLength(response, 20, -1);
            var provider = new NoneAttestationEnclaveProvider();

            // Act
            Func<Task> action = () => provider.CreateEnclaveSessionAsync(response, null, AttestationTestData.SessionParameters(), null, 0);

            // Assert
            await Assert.ThrowsAnyAsync<ArgumentException>(action);
        }

        /// <summary>Successful parsing preserves the shared secret and reuses the cached session.</summary>
        [Fact]
        public void CreateEnclaveSession_ValidResponse_DerivesAndCachesSession()
        {
            // Arrange
            using ECDiffieHellman client = KeyConverter.CreateECDiffieHellman(384);
            using ECDiffieHellman enclave = KeyConverter.CreateECDiffieHellman(384);
            byte[] response = AttestationTestData.Response(SqlConnectionAttestationProtocol.None, KeyConverter.GetECDiffieHellmanPublicKeyBlob(enclave), Array.Empty<byte>());
            var provider = new NoneAttestationEnclaveProvider();
            EnclaveSessionParameters parameters = AttestationTestData.SessionParameters();
            SqlEnclaveSession? session = null;

            try
            {
                // Act
                provider.CreateEnclaveSession(response, client, parameters, null, 0, out session, out _);
                provider.CreateEnclaveSession(Array.Empty<byte>(), client, parameters, null, 0, out SqlEnclaveSession cached, out _);

                // Assert
                Assert.Equal(42, session.SessionId);
                Assert.Equal(KeyConverter.DeriveKey(enclave, client.PublicKey), session.GetSessionKey());
                Assert.Same(session, cached);
            }
            finally
            {
                // Cleanup
                if (session != null)
                {
                    provider.InvalidateEnclaveSession(parameters, session);
                }
            }
        }

        /// <summary>The async entry point establishes the same valid session without network I/O.</summary>
        [Fact]
        public async Task CreateEnclaveSessionAsync_ValidResponse_DerivesAndCachesSession()
        {
            // Arrange
            using ECDiffieHellman client = KeyConverter.CreateECDiffieHellman(384);
            using ECDiffieHellman enclave = KeyConverter.CreateECDiffieHellman(384);
            byte[] response = AttestationTestData.Response(SqlConnectionAttestationProtocol.None, KeyConverter.GetECDiffieHellmanPublicKeyBlob(enclave), Array.Empty<byte>());
            var provider = new NoneAttestationEnclaveProvider();
            EnclaveSessionParameters parameters = AttestationTestData.SessionParameters();
            SqlEnclaveSession? session = null;

            try
            {
                // Act
                var result = await provider.CreateEnclaveSessionAsync(response, client, parameters, null, 0);
                session = result.SqlEnclaveSession;
                var cached = await provider.CreateEnclaveSessionAsync(Array.Empty<byte>(), client, parameters, null, 0);

                // Assert
                Assert.Equal(42, result.SqlEnclaveSession.SessionId);
                Assert.Equal(KeyConverter.DeriveKey(enclave, client.PublicKey), result.SqlEnclaveSession.GetSessionKey());
                Assert.Same(result.SqlEnclaveSession, cached.SqlEnclaveSession);
            }
            finally
            {
                // Cleanup
                if (session != null)
                {
                    provider.InvalidateEnclaveSession(parameters, session);
                }
            }
        }
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Data.SqlClient
{
    internal class NoneAttestationEnclaveProvider : EnclaveProviderBase
    {
        private const int DiffieHellmanKeySize = 384;
        private const int NoneAttestationProtocolId = (int)SqlConnectionAttestationProtocol.None;


        // When overridden in a derived class, looks up an existing enclave session information in the enclave session cache.
        // If the enclave provider doesn't implement enclave session caching, this method is expected to return null in the sqlEnclaveSession parameter.
        internal override void GetEnclaveSession(EnclaveSessionParameters enclaveSessionParameters, bool generateCustomData, bool isRetry, out SqlEnclaveSession sqlEnclaveSession, out long counter, out byte[] customData, out int customDataLength)
        {
            GetEnclaveSessionHelper(enclaveSessionParameters, false, isRetry, out sqlEnclaveSession, out counter, out customData, out customDataLength);
        }

        // Gets the information that SqlClient subsequently uses to initiate the process of attesting the enclave and to establish a secure session with the enclave.
        internal override SqlEnclaveAttestationParameters GetAttestationParameters(string attestationUrl, byte[] customData, int customDataLength)
        {
            ECDiffieHellman clientDHKey = KeyConverter.CreateECDiffieHellman(DiffieHellmanKeySize);
            return new SqlEnclaveAttestationParameters(NoneAttestationProtocolId, Array.Empty<byte>(), clientDHKey);
        }

        // The None attestation protocol does not use a client-generated nonce.
        protected override bool GeneratesNonceForAttestation => false;

        // When overridden in a derived class, performs enclave attestation, generates a symmetric key for the session, creates an enclave session and stores the session information in the cache.
        internal override void CreateEnclaveSession(byte[] attestationInfo, ECDiffieHellman clientDHKey, EnclaveSessionParameters enclaveSessionParameters, byte[] customData, int customDataLength, out SqlEnclaveSession sqlEnclaveSession, out long counter)
        {
            sqlEnclaveSession = null;
            counter = 0;
            try
            {
                ThreadRetryCache.Remove(Thread.CurrentThread.ManagedThreadId.ToString());
                sqlEnclaveSession = GetEnclaveSessionFromCache(enclaveSessionParameters, out counter);

                if (sqlEnclaveSession == null)
                {
                    (sqlEnclaveSession, counter) = CreateEnclaveSessionCore(attestationInfo, clientDHKey, enclaveSessionParameters);
                }
            }
            finally
            {
                UpdateEnclaveSessionLockStatus(sqlEnclaveSession);
            }
        }

        // Asynchronous counterpart of CreateEnclaveSession.
        //
        // None attestation performs no I/O: it only parses the session setup info returned by the
        // server and derives the shared secret. The work is therefore identical to the synchronous
        // path and completes synchronously.
        protected override Task<(SqlEnclaveSession SqlEnclaveSession, long Counter)> CreateEnclaveSessionCoreAsync(
            byte[] attestationInfo,
            ECDiffieHellman clientDHKey,
            EnclaveSessionParameters enclaveSessionParameters,
            byte[] customData,
            int customDataLength,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<(SqlEnclaveSession, long)>(cancellationToken);
            }

            return Task.FromResult(CreateEnclaveSessionCore(attestationInfo, clientDHKey, enclaveSessionParameters));
        }

        // Parses the enclave's session setup info, derives the shared secret and caches the resulting
        // session. Shared by the synchronous and asynchronous paths.
        private (SqlEnclaveSession SqlEnclaveSession, long Counter) CreateEnclaveSessionCore(
            byte[] attestationInfo,
            ECDiffieHellman clientDHKey,
            EnclaveSessionParameters enclaveSessionParameters)
        {
            // for None attestation: enclave does not send public key, and sends an empty attestation info
            // The only non-trivial content it sends is the session setup info (DH pubkey of enclave)

            // Read AttestationInfo
            int attestationInfoOffset = 0;
            EnclaveHelpers.ValidateBufferRange(attestationInfo, attestationInfoOffset, 4 * sizeof(uint) + sizeof(long));
            uint sizeOfTrustedModuleAttestationInfoBuffer = BitConverter.ToUInt32(attestationInfo, attestationInfoOffset);
            attestationInfoOffset += sizeof(UInt32);
            Debug.Assert(sizeOfTrustedModuleAttestationInfoBuffer == 0);

            // read secure session info
            uint sizeOfSecureSessionInfoResponse = BitConverter.ToUInt32(attestationInfo, attestationInfoOffset);
            attestationInfoOffset += sizeof(UInt32);

            long sessionId = BitConverter.ToInt64(attestationInfo, attestationInfoOffset);
            attestationInfoOffset += sizeof(long);

            var enclaveDHInfo = new EnclaveDiffieHellmanInfo(attestationInfo, attestationInfoOffset);

            byte[] sharedSecret;
            using ECDiffieHellman ecdh = KeyConverter.CreateECDiffieHellmanFromPublicKeyBlob(enclaveDHInfo.PublicKey);
            sharedSecret = KeyConverter.DeriveKey(clientDHKey, ecdh.PublicKey);
            SqlEnclaveSession sqlEnclaveSession =
                AddEnclaveSessionToCache(enclaveSessionParameters, sharedSecret, sessionId, out long counter);

            if (sqlEnclaveSession is null)
            {
                throw SQL.AttestationFailed(Strings.FailToCreateEnclaveSession);
            }

            return (sqlEnclaveSession, counter);
        }

        /// <summary>
        /// When overridden in a derived class, looks up and evicts an enclave session from the enclave session cache, if the provider implements session caching.
        /// </summary>
        /// <param name="enclaveSessionParameters">The set of parameters required for enclave session.</param>
        /// <param name="enclaveSessionToInvalidate">The session to be invalidated.</param>
        internal override void InvalidateEnclaveSession(EnclaveSessionParameters enclaveSessionParameters, SqlEnclaveSession enclaveSessionToInvalidate)
        {
            InvalidateEnclaveSessionHelper(enclaveSessionParameters, enclaveSessionToInvalidate);
        }
    }
}

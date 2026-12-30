// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.AlwaysEncrypted;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{

    internal static class SqlSecurityUtility
    {
        #nullable enable

        /// <summary>
        /// Computes a keyed hash of a given text and returns. It fills the buffer "hash" with computed hash value.
        /// </summary>
        /// <param name="plainText">Plain text bytes whose hash has to be computed.</param>
        /// <param name="key">key used for the HMAC</param>
        /// <param name="hash">Output buffer where the computed hash value is stored. If its less that 64 bytes, the hash is truncated</param>
        /// <returns>HMAC value</returns>
        #if NET
        public static void GetHMACWithSHA256(ReadOnlySpan<byte> plainText, ReadOnlySpan<byte> key, Span<byte> hash)
        {
            Debug.Assert(hash.Length != 0 && hash.Length <= HMACSHA256.HashSizeInBytes);

            // We can't guarantee that the destination buffer will be large enough to hold the entire hash.
            // If it is large enough though, we can write directly into it to avoid an extra copy. In both
            // circumstances, we've guaranteed that the destination buffer is large enough to hold the hash.
            if (hash.Length == HMACSHA256.HashSizeInBytes)
            {
                _ = HMACSHA256.TryHashData(key, plainText, hash, out _);
            }
            else
            {
                Span<byte> hashBuffer = stackalloc byte[HMACSHA256.HashSizeInBytes];

                _ = HMACSHA256.TryHashData(key, plainText, hashBuffer, out _);
                hashBuffer.Slice(0, hash.Length).CopyTo(hash);
            }
        }
        #else
        public static void GetHMACWithSHA256(byte[] plainText, byte[] key, byte[] hash)
        {
            const int MaxSHA256HashBytes = 32;

            Debug.Assert(key != null && plainText != null);
            Debug.Assert(hash.Length != 0 && hash.Length <= MaxSHA256HashBytes);

            using HMACSHA256 hmac = new(key);
            byte[] computedHash = hmac.ComputeHash(plainText);

            // Truncate the hash if needed
            Buffer.BlockCopy(computedHash, 0, hash, 0, hash.Length);
        }
        #endif

        #nullable restore

        /// <summary>
        /// Generates cryptographically random bytes
        /// </summary>
        /// <param name="randomBytes">No of cryptographically random bytes to be generated</param>
        /// <returns>A byte array containing cryptographically generated random bytes</returns>
        internal static void GenerateRandomBytes(byte[] randomBytes)
        {
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(randomBytes);
            }
        }

        /// <summary>
        /// Compares two byte arrays and returns true if all bytes are equal
        /// </summary>
        /// <param name="buffer1">input buffer</param>
        /// <param name="buffer2">another buffer to be compared against</param>
        /// <param name="buffer2Index"></param>
        /// <param name="lengthToCompare"></param>
        /// <returns>returns true if both the arrays have the same byte values else returns false</returns>
        internal static bool CompareBytes(byte[] buffer1, byte[] buffer2, int buffer2Index, int lengthToCompare)
        {
            if (buffer1 == null || buffer2 == null)
            {
                return false;
            }

            Debug.Assert(buffer2Index > -1 && buffer2Index < buffer2.Length, "invalid index");// bounds on buffer2Index
            if ((buffer2.Length - buffer2Index) < lengthToCompare)
            {
                return false;
            }

            for (int index = 0; index < buffer1.Length && index < lengthToCompare; ++index)
            {
                if (buffer1[index] != buffer2[buffer2Index + index])
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Return the algorithm name mapped to an Id.
        /// </summary>
        /// <param name="cipherAlgorithmId"></param>
        /// <param name="cipherAlgorithmName"></param>
        /// <returns></returns>
        private static string ValidateAndGetEncryptionAlgorithmName(byte cipherAlgorithmId, string cipherAlgorithmName)
        {
            if (TdsEnums.CustomCipherAlgorithmId == cipherAlgorithmId)
            {
                if (cipherAlgorithmName == null)
                {
                    throw SQL.NullColumnEncryptionAlgorithm(EncryptionAlgorithmFactoryList.RegisteredCipherAlgorithmNames);
                }

                return cipherAlgorithmName;
            }
            else if (TdsEnums.AEAD_AES_256_CBC_HMAC_SHA256 == cipherAlgorithmId)
            {
                return SqlAeadAes256CbcHmac256Algorithm.AlgorithmName;
            }
            else
            {
                throw SQL.UnknownColumnEncryptionAlgorithmId(cipherAlgorithmId, GetRegisteredCipherAlgorithmIds());
            }
        }

        /// <summary>
        /// Retrieves a string with comma separated list of registered algorithm Ids (enclosed in quotes).
        /// </summary>
        private static string GetRegisteredCipherAlgorithmIds()
        {
            return @"'1', '2'";
        }

        /// <summary>
        /// Encrypts the plaintext.
        /// </summary>
        internal static byte[] EncryptWithKey(byte[] plainText, SqlCipherMetadata md, SqlConnection connection, SqlCommand command)
        {
            // Initialize cipherAlgo if not already done.
            if (!md.IsAlgorithmInitialized())
            {
                DecryptSymmetricKey(md, connection, command, isAsync: false, CancellationToken.None)
                    .GetAwaiter().GetResult();
            }

            Debug.Assert(md.IsAlgorithmInitialized(), "Encryption Algorithm is not initialized");
            byte[] cipherText = md.CipherAlgorithm.EncryptData(plainText); // this call succeeds or throws.
            if (cipherText == null || 0 == cipherText.Length)
            {
                throw SQL.NullCipherText();
            }

            return cipherText;
        }

        /// <summary>
        /// Gets a string with first/last 10 bytes in the buff (useful for exception handling).
        /// </summary>
        internal static string GetBytesAsString(byte[] buff, bool fLast, int countOfBytes)
        {
            int count = (buff.Length > countOfBytes) ? countOfBytes : buff.Length;
            int startIndex = 0;
            if (fLast)
            {
                startIndex = buff.Length - count;
                Debug.Assert(startIndex >= 0);
            }

            return BitConverter.ToString(buff, startIndex, count);
        }

        /// <summary>
        /// Decrypts the ciphertext.
        /// </summary>
        internal static byte[] DecryptWithKey(byte[] cipherText, SqlCipherMetadata md, SqlConnection connection, SqlCommand command)
        {
            // Initialize cipherAlgo if not already done.
            if (!md.IsAlgorithmInitialized())
            {
                DecryptSymmetricKey(md, connection, command, isAsync: false, CancellationToken.None)
                    .GetAwaiter().GetResult();
            }

            Debug.Assert(md.IsAlgorithmInitialized(), "Decryption Algorithm is not initialized");
            try
            {
                byte[] plainText = md.CipherAlgorithm.DecryptData(cipherText); // this call succeeds or throws.
                if (plainText == null)
                {
                    throw SQL.NullPlainText();
                }

                return plainText;
            }
            catch (Exception e)
            {
                // compute the strings to pass
                string keyStr = GetBytesAsString(md.EncryptionKeyInfo.encryptedKey, fLast: true, countOfBytes: 10);
                string valStr = GetBytesAsString(cipherText, fLast: false, countOfBytes: 10);
                throw SQL.ThrowDecryptionFailed(keyStr, valStr, e);
            }
        }

        /// <summary>
        /// <para> Decrypts the symmetric key and saves it in metadata. In addition, initializes
        /// the SqlClientEncryptionAlgorithm for rapid decryption.</para>
        /// </summary>
        /// <remarks>
        /// When <paramref name="isAsync"/> is false, provider calls are synchronous and the
        /// returned value is already complete.
        /// </remarks>
        internal static async ValueTask DecryptSymmetricKey(
            SqlCipherMetadata md,
            SqlConnection connection,
            SqlCommand command,
            bool isAsync,
            CancellationToken cancellationToken)
        {
            Debug.Assert(md is not null, "md should not be null in DecryptSymmetricKey.");

            (SymmetricKey symKey, SqlEncryptionKeyInfo encryptionkeyInfoChosen) =
                await DecryptSymmetricKey(
                    md.EncryptionInfo, connection, command, isAsync, cancellationToken)
                    .ConfigureAwait(false);

            // Given the symmetric key instantiate a SqlClientEncryptionAlgorithm object and cache it in metadata
            md.CipherAlgorithm = null;
            SqlClientEncryptionAlgorithm cipherAlgorithm = null;
            string algorithmName = ValidateAndGetEncryptionAlgorithmName(md.CipherAlgorithmId, md.CipherAlgorithmName); // may throw
            EncryptionAlgorithmFactoryList.GetAlgorithm(symKey, md.EncryptionType, algorithmName, out cipherAlgorithm); // will validate algorithm name and type
            Debug.Assert(cipherAlgorithm is not null);
            md.CipherAlgorithm = cipherAlgorithm;
            md.EncryptionKeyInfo = encryptionkeyInfoChosen;
        }

        /// <summary>
        /// Decrypts the symmetric key using synchronous or asynchronous provider calls.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Returns the key and selected encryption metadata as a tuple. When
        /// <paramref name="isAsync"/> is false, the returned value is already complete.
        /// </para>
        /// <para>
        /// Each candidate key is tried in turn and failures are remembered so that the
        /// last one can be rethrown if every candidate fails. A cancellation of
        /// <paramref name="cancellationToken"/> is never swallowed: it abandons the loop immediately instead of
        /// causing the remaining candidates to be attempted.
        /// </para>
        /// </remarks>
        internal static async ValueTask<(SymmetricKey Key, SqlEncryptionKeyInfo KeyInfoChosen)> DecryptSymmetricKey(
            SqlTceCipherInfoEntry sqlTceCipherInfoEntry,
            SqlConnection connection,
            SqlCommand command,
            bool isAsync,
            CancellationToken cancellationToken)
        {
            Debug.Assert(connection is not null, "Connection should not be null.");
            Debug.Assert(sqlTceCipherInfoEntry is not null, "sqlTceCipherInfoEntry should not be null in DecryptSymmetricKey.");
            Debug.Assert(sqlTceCipherInfoEntry.ColumnEncryptionKeyValues is not null,
                    "sqlTceCipherInfoEntry.ColumnEncryptionKeyValues should not be null in DecryptSymmetricKey.");

            SymmetricKey sqlClientSymmetricKey = null;
            SqlEncryptionKeyInfo encryptionkeyInfoChosen = null;
            Exception lastException = null;
            SymmetricKeyCache globalCekCache = SymmetricKeyCache.Instance;

            foreach (SqlEncryptionKeyInfo keyInfo in sqlTceCipherInfoEntry.ColumnEncryptionKeyValues)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    sqlClientSymmetricKey = ShouldUseInstanceLevelProviderFlow(keyInfo.keyStoreName, connection, command) ?
                        await GetKeyFromLocalProviders(
                            keyInfo, connection, command, isAsync, cancellationToken)
                            .ConfigureAwait(false) :
                        await globalCekCache.GetKey(
                            keyInfo, connection, command, isAsync, cancellationToken)
                            .ConfigureAwait(false);
                    encryptionkeyInfoChosen = keyInfo;
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The caller cancelled. Do not treat this as a failure of this particular key and do not
                    // attempt the remaining keys; propagate cancellation to the caller.
                    throw;
                }
                catch (Exception e)
                {
                    lastException = e;
                }
            }

            if (sqlClientSymmetricKey is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Debug.Assert(lastException is not null, "CEK decryption failed without raising exceptions");
                throw lastException;
            }

            Debug.Assert(encryptionkeyInfoChosen is not null, "encryptionkeyInfoChosen must have a value.");

            return (sqlClientSymmetricKey, encryptionkeyInfoChosen);
        }

        /// <summary>
        /// Decrypts a key with a local provider, synchronously or asynchronously.
        /// </summary>
        /// <remarks>
        /// Instance-level providers are never backed by the global CEK cache, so this method performs the
        /// provider call directly. A cancellation of <paramref name="cancellationToken"/> is propagated
        /// unwrapped rather than being reported as <c>SQL.KeyDecryptionFailed</c>.
        /// </remarks>
        private static async ValueTask<SymmetricKey> GetKeyFromLocalProviders(
            SqlEncryptionKeyInfo keyInfo,
            SqlConnection connection,
            SqlCommand command,
            bool isAsync,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Debug.Assert(SqlConnection.ColumnEncryptionTrustedMasterKeyPaths is not null, @"SqlConnection.ColumnEncryptionTrustedMasterKeyPaths should not be null");

            ThrowIfKeyPathIsNotTrustedForConnection(connection, keyInfo.keyPath);
            if (!TryGetColumnEncryptionKeyStoreProvider(keyInfo.keyStoreName, out SqlColumnEncryptionKeyStoreProvider provider, connection, command))
            {
                throw SQL.UnrecognizedKeyStoreProviderName(keyInfo.keyStoreName,
                    SqlConnection.GetColumnEncryptionSystemKeyStoreProvidersNames(),
                    GetListOfProviderNamesThatWereSearched(connection, command));
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Wrap provider failures, but preserve cancellation requested by the caller.
            byte[] plaintextKey;
            try
            {
                plaintextKey = isAsync
                    ? await provider.DecryptColumnEncryptionKeyAsync(
                        keyInfo.keyPath, keyInfo.algorithmName, keyInfo.encryptedKey,
                        cancellationToken).ConfigureAwait(false)
                    : provider.DecryptColumnEncryptionKey(
                        keyInfo.keyPath, keyInfo.algorithmName, keyInfo.encryptedKey);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                // Generate a new exception and throw.
                string keyHex = GetBytesAsString(keyInfo.encryptedKey, fLast: true, countOfBytes: 10);
                throw SQL.KeyDecryptionFailed(keyInfo.keyStoreName, keyHex, e);
            }

            return new SymmetricKey(plaintextKey);
        }

        /// <summary>
        /// Calculates the length of the Base64 string used to represent a byte[] with the specified length.
        /// </summary>
        /// <param name="byteLength"></param>
        /// <returns></returns>
        internal static int GetBase64LengthFromByteLength(int byteLength)
        {
            Debug.Assert(byteLength <= UInt16.MaxValue, @"Encrypted column encryption key cannot be larger than 65536 bytes");

            // Base64 encoding uses 1 character to encode 6 bits which means 4 characters for 3 bytes and pads to 4 byte multiples.
            return (int)((double)byteLength * 4 / 3) + 4;
        }

        /// <summary>
        /// Verifies Column Master Key Signature.
        /// </summary>
        /// <remarks>
        /// Wraps failures in <c>SQL.UnableToVerifyColumnMasterKeySignature</c> except cancellation
        /// requested by <paramref name="cancellationToken"/>, which is propagated unwrapped so the returned task is
        /// cancelled rather than faulted with an <see cref="InvalidOperationException"/>.
        /// Pre-cancellation is observed before signature validation or provider lookup.
        /// Cancellation is also observed before accepting provider or cache results.
        /// When <paramref name="isAsync"/> is false, provider calls are synchronous and the
        /// returned value is already complete.
        /// </remarks>
        internal static async ValueTask VerifyColumnMasterKeySignature(
            string keyStoreName,
            string keyPath,
            bool isEnclaveEnabled,
            byte[] CMKSignature,
            SqlConnection connection,
            SqlCommand command,
            bool isAsync,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool isValidSignature = false;

            try
            {
                Debug.Assert(SqlConnection.ColumnEncryptionTrustedMasterKeyPaths is not null,
                        @"SqlConnection.ColumnEncryptionTrustedMasterKeyPaths should not be null");

                if (CMKSignature is null || CMKSignature.Length == 0)
                {
                    throw SQL.ColumnMasterKeySignatureNotFound(keyPath);
                }

                ThrowIfKeyPathIsNotTrustedForConnection(connection, keyPath);

                // Attempt to look up the provider and verify CMK Signature
                if (!TryGetColumnEncryptionKeyStoreProvider(keyStoreName, out SqlColumnEncryptionKeyStoreProvider provider, connection, command))
                {
                    throw SQL.InvalidKeyStoreProviderName(keyStoreName,
                        SqlConnection.GetColumnEncryptionSystemKeyStoreProvidersNames(),
                        GetListOfProviderNamesThatWereSearched(connection, command));
                }

                if (ShouldUseInstanceLevelProviderFlow(keyStoreName, connection, command))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    isValidSignature = isAsync
                        ? await provider.VerifyColumnMasterKeyMetadataAsync(
                            keyPath, isEnclaveEnabled, CMKSignature, cancellationToken)
                            .ConfigureAwait(false)
                        : provider.VerifyColumnMasterKeyMetadata(
                            keyPath, isEnclaveEnabled, CMKSignature);
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    SignatureVerificationResult cachedResult = ColumnMasterKeyMetadataSignatureVerificationCache.Instance
                        .GetSignatureVerificationResult(keyStoreName, keyPath, isEnclaveEnabled, CMKSignature);

                    if (cachedResult == SignatureVerificationResult.NotFound)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        // Cache miss: verify with the provider and cache the result.
                        // Provider failures bubble up to the outer catch.
                        isValidSignature = isAsync
                            ? await provider.VerifyColumnMasterKeyMetadataAsync(
                                keyPath, isEnclaveEnabled, CMKSignature, cancellationToken)
                                .ConfigureAwait(false)
                            : provider.VerifyColumnMasterKeyMetadata(
                                keyPath, isEnclaveEnabled, CMKSignature);
                        cancellationToken.ThrowIfCancellationRequested();
                        ColumnMasterKeyMetadataSignatureVerificationCache.Instance
                            .AddSignatureVerificationResult(keyStoreName, keyPath, isEnclaveEnabled, CMKSignature, isValidSignature);
                    }
                    else
                    {
                        isValidSignature = cachedResult == SignatureVerificationResult.True;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw SQL.UnableToVerifyColumnMasterKeySignature(e);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!isValidSignature)
            {
                throw SQL.ColumnMasterKeySignatureVerificationFailed(keyPath);
            }
        }

        // Instance-level providers will be used if at least one is registered on a connection or command and
        // the required provider is not a system provider. System providers are pre-registered globally and
        // must use the global provider flow
        private static bool ShouldUseInstanceLevelProviderFlow(string keyStoreName, SqlConnection connection, SqlCommand command)
        {
            return InstanceLevelProvidersAreRegistered(connection, command) &&
                !keyStoreName.StartsWith(ADP.ColumnEncryptionSystemProviderNamePrefix, StringComparison.Ordinal);
        }

        private static bool InstanceLevelProvidersAreRegistered(SqlConnection connection, SqlCommand command) =>
            connection.HasColumnEncryptionKeyStoreProvidersRegistered ||
            (command is not null && command.HasColumnEncryptionKeyStoreProvidersRegistered);

        #nullable enable
        /// <summary>
        /// Throws if a trusted key path list that applies to <paramref name="connection"/> does not
        /// contain <paramref name="keyPath"/>.
        /// </summary>
        /// <remarks>
        /// The list for the connection's current data source applies. After failover, the current
        /// data source is the partner, which the primary server may have named, so the list for the
        /// primary data source also applies. Otherwise, a server could avoid the application's list
        /// by naming a partner that has none.
        /// </remarks>
        internal static void ThrowIfKeyPathIsNotTrustedForConnection(SqlConnection connection, string keyPath)
        {
            string currentDataSource;
            string? primaryDataSource = null;
            if (connection.InnerConnection is SqlConnectionInternal innerConnection)
            {
                currentDataSource = innerConnection.CurrentDataSource;
                primaryDataSource = innerConnection.PrimaryDataSource;
            }
            else
            {
                // The connection is closed or changing state, so DataSource is the data source
                // from the connection string.
                currentDataSource = connection.DataSource;
            }

            ThrowIfKeyPathIsNotTrustedForServer(currentDataSource, keyPath);

            if (primaryDataSource is not null &&
                !string.Equals(primaryDataSource, currentDataSource, StringComparison.OrdinalIgnoreCase))
            {
                ThrowIfKeyPathIsNotTrustedForServer(primaryDataSource, keyPath);
            }
        }
        #nullable restore

        private static void ThrowIfKeyPathIsNotTrustedForServer(string serverName, string keyPath)
        {
            // Check against the trusted key paths
            // Get the List corresponding to the connected server
            if (SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.TryGetValue(serverName, out IList<string> trustedKeyPaths))
            {
                // If the list is null or is empty or if the keyPath doesn't exist in the trusted key paths, then throw an exception.

                bool pathIsKnown = false;
                if (trustedKeyPaths != null)
                {
                    foreach (string candidate in trustedKeyPaths)
                    {
                        if (string.Equals(keyPath, candidate, StringComparison.InvariantCultureIgnoreCase))
                        {
                            pathIsKnown = true;
                            break;
                        }
                    }
                }

                if (!pathIsKnown)
                {
                    // throw an exception since the key path is not in the trusted key paths list for this server
                    throw SQL.UntrustedKeyPath(keyPath, serverName);
                }
            }
        }

        internal static bool TryGetColumnEncryptionKeyStoreProvider(string keyStoreName, out SqlColumnEncryptionKeyStoreProvider provider, SqlConnection connection, SqlCommand command)
        {
            Debug.Assert(!string.IsNullOrWhiteSpace(keyStoreName), "Provider name is invalid");

            if (SqlConnection.TryGetSystemColumnEncryptionKeyStoreProvider(keyStoreName, out provider))
            {
                return true;
            }

            // command may be null because some callers do not have a command object, eg SqlBulkCopy
            if (command is not null && command.HasColumnEncryptionKeyStoreProvidersRegistered)
            {
                return command.TryGetColumnEncryptionKeyStoreProvider(keyStoreName, out provider);
            }

            return connection.TryGetColumnEncryptionKeyStoreProvider(keyStoreName, out provider);
        }

        internal static List<string> GetListOfProviderNamesThatWereSearched(SqlConnection connection, SqlCommand command)
        {
            if (command is not null && command.HasColumnEncryptionKeyStoreProvidersRegistered)
            {
                return command.GetColumnEncryptionCustomKeyStoreProvidersNames();
            }

            return connection.GetColumnEncryptionCustomKeyStoreProvidersNames();
        }
    }
}

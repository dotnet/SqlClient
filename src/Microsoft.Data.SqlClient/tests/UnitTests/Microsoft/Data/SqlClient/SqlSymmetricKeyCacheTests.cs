// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    /// <summary>
    /// Serializes tests that change the process-wide CEK cache TTL and trusted key paths.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class SqlSymmetricKeyCacheTestCollection
    {
        public const string Name = "SqlSymmetricKeyCacheTests";
    }

    /// <summary>
    /// Verifies that cached CEKs do not bypass the current master key path trust policy.
    /// </summary>
    [Collection(SqlSymmetricKeyCacheTestCollection.Name)]
    public sealed class SqlSymmetricKeyCacheTests : IDisposable
    {
        private const string ProviderName = "TEST_CACHE_PROVIDER";
        private const string KeyPath = "test-key-path";
        private static readonly TimeSpan s_waitTimeout = TimeSpan.FromSeconds(30);

        private readonly SqlSymmetricKeyCache _cache = SqlSymmetricKeyCache.GetInstance();
        private readonly TestKeyStoreProvider _provider = new();
        private readonly SqlConnection _connection;
        private readonly TimeSpan _originalTtl = SqlConnection.ColumnEncryptionKeyCacheTtl;

        /// <summary>
        /// Uses a unique server to isolate cached entries and policies without global provider registration.
        /// </summary>
        public SqlSymmetricKeyCacheTests()
        {
            _connection = new SqlConnection($"Data Source=cek-cache-test-{Guid.NewGuid():N};Column Encryption Setting=Enabled");
            _connection.RegisterColumnEncryptionKeyStoreProvidersOnConnection(
                new Dictionary<string, SqlColumnEncryptionKeyStoreProvider>
                {
                    [ProviderName] = _provider
                });
            SqlConnection.ColumnEncryptionKeyCacheTtl = TimeSpan.FromHours(2);
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[_connection.DataSource] = new[] { KeyPath };
        }

        /// <summary>Trust policies that reject a previously authorized master key path.</summary>
        public static TheoryData<IList<string>?> RejectingTrustPolicies => new()
        {
            null,
            Array.Empty<string>(),
            new[] { "other-key-path" }
        };

        /// <summary>
        /// A cache hit must validate the supplied path, not just match the encrypted key and provider.
        /// </summary>
        [Fact]
        public void GetKey_CachedKeyWithUntrustedPath_ThrowsArgumentException()
        {
            // Arrange
            SqlEncryptionKeyInfo keyInfo = NewKeyInfo();
            SqlClientSymmetricKey cachedKey = _cache.GetKey(keyInfo, _connection, command: null);
            SqlEncryptionKeyInfo untrustedKeyInfo = NewKeyInfo();
            untrustedKeyInfo.encryptedKey = keyInfo.encryptedKey;
            untrustedKeyInfo.keyPath = "untrusted-key-path";

            // Act
            Action lookup = () => _cache.GetKey(untrustedKeyInfo, _connection, command: null);

            // Assert
            ArgumentException exception = Assert.Throws<ArgumentException>(lookup);
            Assert.Contains("not a trusted key path", exception.Message);
            Assert.Same(cachedKey, _cache.GetKey(keyInfo, _connection, command: null));
            Assert.Equal(1, _provider.DecryptCallCount);
        }

        /// <summary>
        /// A cached key loses authorization when its path is removed from the server's trust policy.
        /// </summary>
        /// <param name="trustedPaths">Replacement policy that no longer authorizes the cached key.</param>
        [Theory]
        [MemberData(nameof(RejectingTrustPolicies))]
        public void GetKey_CachedKeyWithRevokedTrust_ThrowsArgumentException(IList<string>? trustedPaths)
        {
            // Arrange
            SqlEncryptionKeyInfo keyInfo = NewKeyInfo();
            _cache.GetKey(keyInfo, _connection, command: null);
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[_connection.DataSource] = trustedPaths;

            // Act
            Action lookup = () => _cache.GetKey(keyInfo, _connection, command: null);

            // Assert
            ArgumentException exception = Assert.Throws<ArgumentException>(lookup);
            Assert.Contains("not a trusted key path", exception.Message);
            Assert.Equal(1, _provider.DecryptCallCount);
        }

        /// <summary>
        /// A caller blocked on the global cache semaphore must recheck trust before using a newly cached key.
        /// </summary>
        [Fact]
        public async Task GetKey_TrustRevokedWhileWaiting_ThrowsArgumentException()
        {
            // Arrange
            SqlEncryptionKeyInfo keyInfo = NewKeyInfo();
            using ManualResetEventSlim providerEntered = new();
            using ManualResetEventSlim releaseProvider = new();
            _provider.DecryptCallback = () =>
            {
                providerEntered.Set();
                if (!releaseProvider.Wait(s_waitTimeout))
                {
                    throw new TimeoutException("The test did not release the key provider.");
                }
                return new byte[32];
            };

            Exception? waiterException = null;
            Thread waiter = new(() =>
                waiterException = Record.Exception(() => _cache.GetKey(keyInfo, _connection, command: null)))
            {
                IsBackground = true
            };
            Task<SqlClientSymmetricKey> owner = Task.Factory.StartNew(
                () => _cache.GetKey(keyInfo, _connection, command: null),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            bool waiterStarted = false;
            try
            {
                Assert.True(providerEntered.Wait(s_waitTimeout), "The owner did not enter the key provider.");
                waiter.Start();
                waiterStarted = true;
                // The provider holds the semaphore; the waiter has no other blocking work before GetKey returns.
                Assert.True(SpinWait.SpinUntil(
                    () => (waiter.ThreadState & ThreadState.WaitSleepJoin) != 0, s_waitTimeout),
                    "The second lookup did not block on the cache semaphore.");

                // Act
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[_connection.DataSource] = Array.Empty<string>();
                releaseProvider.Set();
                SqlClientSymmetricKey cachedKey = await owner;
                Assert.True(waiter.Join(s_waitTimeout), "The waiting lookup did not complete.");

                // Assert
                ArgumentException exception = Assert.IsType<ArgumentException>(waiterException);
                Assert.Contains("not a trusted key path", exception.Message);
                Assert.Equal(1, _provider.DecryptCallCount);

                // Restoring trust must reuse the owner's cached key and confirms the semaphore was released.
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[_connection.DataSource] = new[] { KeyPath };
                Assert.Same(cachedKey, _cache.GetKey(keyInfo, _connection, command: null));
                Assert.Equal(1, _provider.DecryptCallCount);
            }
            finally
            {
                // Cleanup
                releaseProvider.Set();
                try
                {
                    await owner;
                }
                finally
                {
                    if (waiterStarted)
                    {
                        Assert.True(waiter.Join(s_waitTimeout), "The waiting lookup did not stop during cleanup.");
                    }
                }
            }
        }

        /// <summary>Creates unique encrypted key material to avoid singleton cache collisions.</summary>
        /// <returns>Key metadata using the connection's test provider and trusted master key path.</returns>
        private static SqlEncryptionKeyInfo NewKeyInfo() => new()
        {
            encryptedKey = Guid.NewGuid().ToByteArray(),
            keyPath = KeyPath,
            keyStoreName = ProviderName,
            algorithmName = "RSA_OAEP"
        };

        /// <summary>Restores process-wide settings after each test, including failed assertions.</summary>
        public void Dispose()
        {
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Remove(_connection.DataSource);
            SqlConnection.ColumnEncryptionKeyCacheTtl = _originalTtl;
            _connection.Dispose();
        }

        /// <summary>Counts decryptions and supports holding a load while another caller waits.</summary>
        private sealed class TestKeyStoreProvider : SqlColumnEncryptionKeyStoreProvider
        {
            private int _decryptCallCount;
            internal int DecryptCallCount => Volatile.Read(ref _decryptCallCount);
            internal Func<byte[]>? DecryptCallback { get; set; }

            /// <summary>Returns test key material after running the optional synchronization callback.</summary>
            /// <param name="masterKeyPath">Master key path whose trust the cache must validate.</param>
            /// <param name="encryptionAlgorithm">Key wrapping algorithm from the metadata.</param>
            /// <param name="encryptedColumnEncryptionKey">Encrypted key material identifying the cache entry.</param>
            /// <returns>Nonempty plaintext key material for the cache.</returns>
            public override byte[] DecryptColumnEncryptionKey(
                string masterKeyPath, string encryptionAlgorithm, byte[] encryptedColumnEncryptionKey)
            {
                Interlocked.Increment(ref _decryptCallCount);
                return DecryptCallback is null ? new byte[32] : DecryptCallback();
            }

            /// <summary>Rejects unexpected encryption requests; these tests only decrypt keys.</summary>
            /// <param name="masterKeyPath">Unused master key path.</param>
            /// <param name="encryptionAlgorithm">Unused key wrapping algorithm.</param>
            /// <param name="columnEncryptionKey">Unused plaintext key material.</param>
            /// <returns>No result; encryption is not supported by this test provider.</returns>
            public override byte[] EncryptColumnEncryptionKey(
                string masterKeyPath, string encryptionAlgorithm, byte[] columnEncryptionKey)
                => throw new NotSupportedException();
        }
    }
}

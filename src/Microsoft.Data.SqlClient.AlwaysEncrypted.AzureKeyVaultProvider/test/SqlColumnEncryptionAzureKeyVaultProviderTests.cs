// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using Azure.Identity;

namespace Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider.Test
{
    /// <summary>Verifies key path authorization without requesting a token or contacting a vault.</summary>
    public class SqlColumnEncryptionAzureKeyVaultProviderTests
    {
        /// <summary>Constructor credential; host validation does not request a token.</summary>
        private static readonly ManagedIdentityCredential s_credential =
            new(ManagedIdentityId.SystemAssigned);

        /// <summary>Azure vault and HSM domains accept HTTPS at the apex or a DNS subdomain.</summary>
        [Theory]
        [InlineData("https://vault.azure.net/keys/k")]
        [InlineData("https://a.b.VAULT.azure.CN.:443/keys/k")]
        [InlineData("https://my.managedhsm.usgovcloudapi.net:8443/keys/k")]
        public void ValidateNonEmptyAKVPath_TrustedAzureHost_Accepts(string url)
        {
            // Arrange
            var provider = new SqlColumnEncryptionAzureKeyVaultProvider(s_credential);

            // Act
            Exception? error = Record.Exception(() => provider.ValidateNonEmptyAKVPath(url, false));

            // Assert
            Assert.Null(error);
        }

        /// <summary>Neither a partial DNS label, an appended domain, nor HTTP grants Azure trust.</summary>
        [Theory]
        [InlineData("https://notvault.azure.net/keys/k")]
        [InlineData("https://mine.vault.azure.net.example/keys/k")]
        [InlineData("http://mine.vault.azure.net:443/keys/k")]
        [InlineData("http://MANAGEDHSM.MICROSOFTAZURE.DE./keys/k")]
        public void ValidateNonEmptyAKVPath_UntrustedAzurePath_Rejects(string url)
        {
            // Arrange
            var provider = new SqlColumnEncryptionAzureKeyVaultProvider(s_credential);

            // Act
            Action validate = () => provider.ValidateNonEmptyAKVPath(url, false);

            // Assert
            Assert.Throws<ArgumentException>("masterKeyPath", validate);
        }

        /// <summary>Custom hosts normalize DNS and IP spellings without pinning a port.</summary>
        [Theory]
        [InlineData("keys.example", "https://KEYS.example.:443/keys/k")]
        [InlineData(".Keys.Example.", "https://a.b.keys.example/keys/k")]
        [InlineData(".b\u00fccher.example\u3002", "https://a.xn--bcher-kva.example/keys/k")]
        [InlineData("b\u00fccher.example", "https://xn--bcher-kva.example/keys/k")]
        [InlineData("XN--BCHER-KVA.example.", "https://b\u00fccher.example/keys/k")]
        [InlineData("localhost", "http://localhost:8443/keys/k")]
        [InlineData("127.0.0.1", "http://127.0.0.1/keys/k")]
        [InlineData("::1", "https://[::1]:8443/keys/k")]
        [InlineData("[::1]", "https://[0:0:0:0:0:0:0:1]/keys/k")]
        public void ValidateNonEmptyAKVPath_TrustedCustomHost_Accepts(string entry, string url)
        {
            // Arrange
            var provider = new SqlColumnEncryptionAzureKeyVaultProvider(s_credential, entry);

            // Act
            Exception? error = Record.Exception(() => provider.ValidateNonEmptyAKVPath(url, false));

            // Assert
            Assert.Null(error);
        }

        /// <summary>Legacy configuration keeps DNS, IP, and Azure transport boundaries distinct.</summary>
        [Theory]
        [InlineData(".keys.example", "https://keys.example/keys/k")]
        [InlineData("keys.example", "https://otherkeys.example/keys/k")]
        [InlineData("keys.example", "https://keys.example../keys/k")]
        [InlineData("keys.example", "https://v.vault.azure.net/keys/k")]
        [InlineData("127.0.0.1", "https://host.127.0.0.1/keys/k")]
        [InlineData("net", "http://test.managedhsm.azure.net/keys/k")]
        public void ValidateNonEmptyAKVPath_UntrustedCustomPath_Rejects(string entry, string url)
        {
            // Arrange
            var provider = new SqlColumnEncryptionAzureKeyVaultProvider(s_credential, entry);

            // Act
            Action validate = () => provider.ValidateNonEmptyAKVPath(url, false);

            // Assert
            Assert.Throws<ArgumentException>("masterKeyPath", validate);
        }

        /// <summary>Unusable nonempty entries neither grant trust nor disable valid siblings.</summary>
        [Theory]
        [InlineData("https://keys.example", "https://keys.example/keys/k")]
        [InlineData("keys.example:8443", "https://keys.example:8443/keys/k")]
        [InlineData("*.keys.example", "https://v.keys.example/keys/k")]
        [InlineData("keys.example/keys", "https://keys.example/keys/k")]
        [InlineData(" keys.example ", "https://keys.example/keys/k")]
        [InlineData("keys.example..", "https://keys.example/keys/k")]
        [InlineData(".keys.example.\u3002", "https://v.keys.example/keys/k")]
        [InlineData(".::1", "https://[::1]/keys/k")]
        [InlineData(".", "https://keys.example/keys/k")]
        [InlineData("xn--.keys.example", "https://xn--.keys.example/keys/k")]
        [InlineData("[::1]:443", "https://[::1]/keys/k")]
        [InlineData("[[::1]]", "https://[::1]/keys/k")]
        public void ValidateNonEmptyAKVPath_UnusableEntry_IgnoresOnlyThatEntry(
            string entry, string url)
        {
            // Arrange
            var provider = new SqlColumnEncryptionAzureKeyVaultProvider(s_credential,
                new[] { entry, "usable.example" });

            // Act
            Action untrusted = () => provider.ValidateNonEmptyAKVPath(url, false);
            Exception? siblingError = Record.Exception(() =>
                provider.ValidateNonEmptyAKVPath("https://usable.example/keys/k", false));

            // Assert
            Assert.Throws<ArgumentException>("masterKeyPath", untrusted);
            Assert.Null(siblingError);
        }

        /// <summary>Trust errors list only usable rules in their configured notation.</summary>
        [Fact]
        public void ValidateNonEmptyAKVPath_UntrustedHost_ReportsEffectiveRulesInOrder()
        {
            // Arrange
            string[] entries = { "keys.example", ".private.example", "unused/path", "::1" };
            var provider = new SqlColumnEncryptionAzureKeyVaultProvider(s_credential, entries);

            // Act
            Action validate = () =>
                provider.ValidateNonEmptyAKVPath("https://other.example/keys/k", false);

            // Assert
            ArgumentException error = Assert.Throws<ArgumentException>("masterKeyPath", validate);
            Assert.Contains("keys.example, .private.example, ::1.", error.Message);
            Assert.DoesNotContain("unused/path", error.Message);
        }

        /// <summary>Neither caller-owned nor publicly exposed arrays can alter an active policy.</summary>
        [Fact]
        public void ValidateNonEmptyAKVPath_EndpointArraysMutated_RetainsOriginalPolicy()
        {
            // Arrange
            string[] entries = { "original.example" };
            var provider = new SqlColumnEncryptionAzureKeyVaultProvider(s_credential, entries);

            // Act
            entries[0] = "input.example";
            provider.TrustedEndPoints[0] = "field.example";
            Exception? originalError = Record.Exception(() =>
                provider.ValidateNonEmptyAKVPath("https://original.example/keys/k", false));

            // Assert
            Assert.Null(originalError);
            foreach (string host in new[] { "input.example", "field.example" })
            {
                ArgumentException error = Assert.Throws<ArgumentException>("masterKeyPath", () =>
                    provider.ValidateNonEmptyAKVPath($"https://{host}/keys/k", false));
                Assert.Contains("original.example", error.Message);
            }
        }

        /// <summary>Default providers do not publish their shared list of Azure domains.</summary>
        [Fact]
        public void Constructor_DefaultEndpoints_ReturnsIndependentArrays()
        {
            // Act
            var first = new SqlColumnEncryptionAzureKeyVaultProvider(s_credential);
            var second = new SqlColumnEncryptionAzureKeyVaultProvider(s_credential);

            // Assert
            Assert.NotSame(first.TrustedEndPoints, second.TrustedEndPoints);
        }
    }
}

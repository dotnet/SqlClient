#nullable enable

// <Snippet_TrustedEndpoints>
using Azure.Core;
using Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider;

/// <summary>Shows how to configure a private cloud's trusted Key Vault domain.</summary>
public static class AzureKeyVaultProvider_TrustedEndpoints
{
    /// <summary>Creates a provider that trusts the example domain and its subdomains.</summary>
    /// <param name="credential">Credential used for key operations in the private cloud.</param>
    /// <returns>A provider that uses the custom allowlist instead of the Azure defaults.</returns>
    public static SqlColumnEncryptionAzureKeyVaultProvider CreateForPrivateCloud(
        TokenCredential credential)
    {
        // Trust this DNS domain and its subdomains, not a particular origin or key.
        // Custom entries replace the default list; pass only domains you control.
        return new SqlColumnEncryptionAzureKeyVaultProvider(credential, "keys.example.com");
    }
}
// </Snippet_TrustedEndpoints>

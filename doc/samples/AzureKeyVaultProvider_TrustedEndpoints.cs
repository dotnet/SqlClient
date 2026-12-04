// <Snippet_TrustedEndpoints>
using Azure.Core;
using Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider;

public static class AzureKeyVaultProvider_TrustedEndpoints
{
    public static SqlColumnEncryptionAzureKeyVaultProvider CreateForPrivateCloud(
        TokenCredential credential)
    {
        // Trust this DNS domain and its subdomains, not a particular origin or key.
        // Custom entries replace the default list; pass only domains you control.
        return new SqlColumnEncryptionAzureKeyVaultProvider(credential, "keys.example.com");
    }
}
// </Snippet_TrustedEndpoints>

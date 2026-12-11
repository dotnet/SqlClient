# Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider

[![NuGet](https://img.shields.io/nuget/v/Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider.svg?style=flat-square)](https://www.nuget.org/packages/Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider?style=flat-square)](https://www.nuget.org/packages/Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider)

## Description

This library provides an **Always Encrypted Azure Key Vault Provider** for [Microsoft.Data.SqlClient](https://www.nuget.org/packages/Microsoft.Data.SqlClient). It enables .NET applications to use [Microsoft Azure Key Vault](https://azure.microsoft.com/services/key-vault/) with [Always Encrypted](https://aka.ms/AlwaysEncrypted) in Microsoft Azure SQL Database and Microsoft SQL Server.

Always Encrypted allows clients to encrypt sensitive data inside client applications and never reveal the encryption keys to SQL Server. This provider enables storing column master keys (CMKs) in Azure Key Vault, providing centralized key management, secure key storage, and integration with Entra ID authentication.

## Supportability

This package targets `netstandard2.0`. When used with the current Microsoft.Data.SqlClient driver,
it supports:

- .NET Framework 4.6.2+
- .NET 10.0+

## Installation

Install the package via NuGet:

```bash
dotnet add package Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider
```

Or via the Package Manager Console:

```powershell
Install-Package Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider
```

### Azure.Core migration

This package uses Azure.Core 1.62.0 or later, which supplies credential types in the
unchanged `Azure.Identity` namespace. Remove direct Azure.Identity references or upgrade
them to 1.21.0 or later to avoid duplicate-type errors (CS0433). If another dependency
brings in an older Azure.Identity transitively, add a direct reference to Azure.Identity
1.21.0 or later to use its type-forwarding facade. Azure.Identity.Broker users must
upgrade to 1.6.0 or later.

See the [Azure SDK migration guide](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/identity/Azure.Identity/MigrationGuide.md)
for details.

## Getting Started

### Register the Provider

Before you can use Azure Key Vault with Always Encrypted, you must register the provider globally or per-connection:

```csharp
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider;
using Azure.Identity;

// Create the AKV provider using credential types supplied by Azure.Core
var azureCredential = new DefaultAzureCredential();
var akvProvider = new SqlColumnEncryptionAzureKeyVaultProvider(azureCredential);

// Register globally (once per application)
SqlConnection.RegisterColumnEncryptionKeyStoreProviders(
    new Dictionary<string, SqlColumnEncryptionKeyStoreProvider>
    {
        { SqlColumnEncryptionAzureKeyVaultProvider.ProviderName, akvProvider }
    });
```

### Configure trusted key endpoints

The default provider requires HTTPS for Azure Key Vault and Managed HSM domains. It accepts the
domain itself and its DNS subdomains, not other hosts whose names merely end in the same characters.
DNS matching ignores case and one terminal dot, and treats Unicode and punycode names equivalently.

The constructors that take endpoint strings **replace** the default allowlist. Supply a bare domain
such as `keys.example.com` for that domain and all its subdomains, `.keys.example.com` for subdomains
only, or an IP address for that address alone. Choose the narrowest domain you control. These are
host rules, not exact origins: they do not pin a port or require HTTPS for non-Azure hosts. Use HTTPS
for private vaults as well. A custom entry cannot waive the HTTPS requirement for Azure domains.

When migrating, replace wildcards, URLs, host:port strings, and entries with surrounding spaces
with the intended host rule. Such entries grant no trust; SqlClient tracing identifies their array
indices. Do not include secrets in endpoint entries: accepted hostnames can appear in exception
messages. If you need to restrict the scheme or port of a private endpoint, enforce that separately
rather than stripping it from a URL and assuming the same restriction still applies.

The constructor snapshots its input. Editing that array or the public `TrustedEndPoints` field does
not update a running provider. To change the list, construct a new provider and use it in the
appropriate registration scope. See the [custom endpoint example](https://github.com/dotnet/SqlClient/blob/main/doc/samples/AzureKeyVaultProvider_TrustedEndpoints.cs).

### Use with a Connection

Enable Always Encrypted in your connection string:

```csharp
var connectionString = "Server=myserver;Database=mydb;Column Encryption Setting=Enabled;...";

using var connection = new SqlConnection(connectionString);
await connection.OpenAsync();

// Execute queries against encrypted columns - encryption/decryption is automatic
using var command = new SqlCommand("SELECT SSN FROM Customers WHERE Id = @id", connection);
command.Parameters.AddWithValue("@id", customerId);
var ssn = await command.ExecuteScalarAsync();
```

## Key Features

- **Azure Key Vault Integration**: Store and manage column master keys (CMKs) in Azure Key Vault
- **Entra ID Authentication**: Supports Azure.Identity credential types supplied by Azure.Core
- **Key Caching**: Built-in caching of column encryption keys (CEKs) for improved performance
- **Multiple Authentication Methods**: Supports DefaultAzureCredential, ClientSecretCredential, ManagedIdentityCredential, and more

## Documentation

- [Always Encrypted Overview](https://learn.microsoft.com/sql/relational-databases/security/encryption/always-encrypted-database-engine)
- [Configure Always Encrypted with Azure Key Vault](https://learn.microsoft.com/sql/relational-databases/security/encryption/configure-always-encrypted-keys-using-powershell)
- [Microsoft.Data.SqlClient Documentation](https://learn.microsoft.com/sql/connect/ado-net/introduction-microsoft-data-sqlclient-namespace)
- [Azure Key Vault Documentation](https://learn.microsoft.com/azure/key-vault/)

## Release Notes

Release notes are available at: https://go.microsoft.com/fwlink/?linkid=2090501

## License

This package is licensed under the [MIT License](https://licenses.nuget.org/MIT).

## Related Packages

- [Microsoft.Data.SqlClient](https://www.nuget.org/packages/Microsoft.Data.SqlClient) - The main SqlClient driver
- [Azure.Core](https://www.nuget.org/packages/Azure.Core) - Azure SDK primitives and Entra ID credentials
- [Azure.Security.KeyVault.Keys](https://www.nuget.org/packages/Azure.Security.KeyVault.Keys) - Azure Key Vault Keys client library

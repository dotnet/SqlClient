# EncryptionInfoSamples

Builds and runs the connection encryption information samples against the SqlClient source in
this repository:

- [`SqlConnection_EncryptionInfo.cs`](../../samples/SqlConnection_EncryptionInfo.cs): reads
  `SqlConnection.EncryptionInfo` after `Open` and `OpenAsync` succeed.
- [`SqlException_EncryptionInfo.cs`](../../samples/SqlException_EncryptionInfo.cs): reads
  `SqlException.EncryptionInfo` after `Open` and `OpenAsync` fail certificate validation.

See [Connection encryption information](../../connection-encryption-info.md) for what the values
mean and when they are available.

## Why a separate project

[`doc/samples/Microsoft.Data.SqlClient.Samples.csproj`](../../samples/Microsoft.Data.SqlClient.Samples.csproj)
references a published SqlClient package that does not contain this API yet, so it excludes these
two samples. This project compiles the same files against the in-repo driver. When a published
package includes the API, update the package version in `doc/Directory.Packages.props`, remove
the two `Compile Remove` entries from the samples project, and delete this project.

## Run

Set the connection string in an environment variable. The samples read nothing else, and do not
enable `TrustServerCertificate`, install a certificate, or register a callback. The `exception`
sample sets `TrustServerCertificate=false` and, unless the string uses `Encrypt=Strict`,
`Encrypt=Mandatory`, so that validation is enforced; the `connection` sample
uses your connection string as given. See
[Pinning and bypass](../../connection-encryption-info.md#pinning-and-bypass) for how the settings
in that string affect the validation results:

```powershell
$env:SQLCLIENT_SAMPLE_CONNECTION_STRING = "Server=<server>;Database=<db>;Integrated Security=true"

dotnet run --project doc\apps\EncryptionInfoSamples -f net10.0 -- all
dotnet run --project doc\apps\EncryptionInfoSamples -f net462 -- connection   # Windows only
```

The argument is `connection`, `exception`, or `all` (the default).

- `connection` reports the snapshot when the open succeeds. If the open throws, for example because
  the server certificate does not validate, use `exception`.
- `exception` reports a failure only when the open fails. To produce a certificate validation
  failure, connect to a server whose certificate this machine does not trust, or add
  `HostNameInCertificate=<a name that the certificate does not contain>` to the connection string.
  If the certificate validates, the sample reports that the open succeeded.

On Windows the driver uses native SNI by default. To use managed SNI instead (net10.0), add
`-p:UseManagedSniOnWindows=true`:

```powershell
dotnet run --project doc\apps\EncryptionInfoSamples -f net10.0 -p:UseManagedSniOnWindows=true -- all
```

Managed SNI reports the certificate, validation errors, chain status and cipher suite when TLS is
negotiated and the configuration produces them. Native SNI reports them only when its library
exports the new capture functions, which the SNI 8.0.0 package that this repository references does
not, so those lines show "unavailable" or "not captured". See
[Availability](../../connection-encryption-info.md#availability).

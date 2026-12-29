# Connection encryption information

> **Availability.** `SqlConnection.EncryptionInfo`, `SqlException.EncryptionInfo`, and the
> `SqlConnectionEncryptionInfo` snapshot target 8.1.0-preview1 and are not in earlier releases.
> This guide describes the code in this repository. Some values also depend on the network layer
> that is in use; see [Availability](#availability).

`SqlConnectionEncryptionInfo` is an immutable, read-only snapshot of the encryption that the
driver negotiated for a connection attempt, and of the result of validating the server
certificate. It lets a tool show what a connection actually uses, and explain a certificate
failure from structured values instead of the localized exception message.

The snapshot is for **diagnostics only**. The driver's own validation is authoritative, and
reading the snapshot performs no handshake and no validation and never changes whether the
driver trusts a server. Do not use it to make a security decision.

Runnable samples:

- [`SqlConnection_EncryptionInfo.cs`](samples/SqlConnection_EncryptionInfo.cs): read the snapshot
  after `Open` and `OpenAsync` succeed.
- [`SqlException_EncryptionInfo.cs`](samples/SqlException_EncryptionInfo.cs): read the snapshot
  from the `SqlException` that `Open` and `OpenAsync` throw when certificate validation fails.
- [`apps/EncryptionInfoSamples`](apps/EncryptionInfoSamples/README.md): a project that builds
  and runs both samples against this repository's driver.

The design rationale is in [the design note](design-notes/2353-connection-encryption-info.md).

## Where to read it

| Outcome | Read | Notes |
| --- | --- | --- |
| `Open` or `OpenAsync` succeeded | `connection.EncryptionInfo` | Describes the physical connection in use. |
| `Open` or `OpenAsync` threw `SqlException` | `exception.EncryptionInfo` | Describes what the driver observed before the failure. Its presence does not mean that the failure was a certificate failure. |

```csharp
using SqlConnection connection = new(connectionString);
await connection.OpenAsync();

SqlConnectionEncryptionInfo info = connection.EncryptionInfo;
Console.WriteLine(info.NegotiatedEncryptionMode);      // Full, for example; null if unknown
Console.WriteLine(info.NegotiatedEncryptionProtocol);  // Tls12, for example; null if unknown
```

Both properties always return an object, never `null`. A connection's snapshot is empty (every
property `null`) before it opens, while it opens, after it fails to open, and after it closes.

## What the snapshot contains

| Member | Type | Meaning |
| --- | --- | --- |
| `NegotiatedEncryptionMode` | `SqlConnectionEncryptionMode?` | What was negotiated (`None`, `LoginOnly`, `Full` or `Strict`), not the requested `Encrypt` setting. |
| `NegotiatedEncryptionProtocol` | `SslProtocols?` | The TLS version that the server selected. |
| `NegotiatedCipherSuiteId` | `int?` | The IANA TLS cipher suite identifier that the server selected, for example `0x1302`. CLS-compliant, on every target framework. |
| `NegotiatedCipherSuite` | `TlsCipherSuite?` | The same value as `NegotiatedCipherSuiteId`, strongly typed. **.NET only** (not on .NET Framework or .NET Standard), and not CLS-compliant. |
| `ValidationErrors` | `SqlServerCertificateValidationErrors?` | The driver's effective certificate validation result. |
| `ChainStatus` | `X509ChainStatusFlags?` | The X.509 chain status flags that were reported, such as `UntrustedRoot` or `NotTimeValid`. |
| `GetServerCertificate()` | `X509Certificate2?` | A new copy of the leaf certificate that the server presented. |

`SqlServerCertificateValidationErrors` is a flags enumeration, so more than one value can apply:
`ServerCertificateMissing` (the server presented no certificate), `HostNameMismatch` (after
`HostNameInCertificate` is applied), `ChainError` (see `ChainStatus`; for a pinned certificate see
[Pinning and bypass](#pinning-and-bypass)), and
`PinnedCertificateMismatch` (the certificate differs from the `ServerCertificate` keyword).

Every value describes the connection attempt, which can fail before a value is known. When a
connection fails after a value was observed, the value is kept: a TLS failure typically reports
the mode, and the protocol and cipher suite when the handshake got that far.

## Null is not success

A `null` value means "not available". It does not mean "none" and it does not mean "passed".

| Value | Means |
| --- | --- |
| `ValidationErrors` is `SqlServerCertificateValidationErrors.None` | The driver validated the certificate and reported no error. |
| `ChainStatus` is `X509ChainStatusFlags.NoError` | A chain was built and reported no status flags. |
| `NegotiatedEncryptionMode` is `SqlConnectionEncryptionMode.None` | No encryption was negotiated. |
| Any of these is `null` | The value is unknown: the check did not run, the attempt failed before the value was known, or the network layer does not report it. |

A successful open does not prove that validation ran, and a `null` result does not prove that it
did not. The absence of `X509ChainStatusFlags.Revoked` does not establish that revocation was
checked.

## Pinning and bypass

| Configuration | `ValidationErrors` | `ChainStatus` | Certificate |
| --- | --- | --- | --- |
| Default validation (`TrustServerCertificate=false`, no `ServerCertificate`), with `Full` or `Strict` encryption | The driver's verdict, `None` when it passes | The chain flags (`NoError` when clean), when a chain was consulted | When the network layer captures it |
| `HostNameInCertificate=<name>`, with `Full` or `Strict` encryption | Same, with the host name checked against `<name>`. A name that `HostNameInCertificate` accepts is not a mismatch | Same | When the network layer captures it |
| `LoginOnly` encryption, `TrustServerCertificate=false`, with or without `HostNameInCertificate`, and no `ServerCertificate`, access token or access token callback | `null`: the driver does not validate the certificate or check the host name | `null` | When the network layer captures it |
| `ServerCertificate=<file>` (pinning) | `None` when the certificates match, `PinnedCertificateMismatch` when they differ. Native SNI that exports the capture functions also reports `ChainError` for a pinned leaf that is expired or not yet valid, even when it matches | `null`: no chain is consulted | When the network layer captures it |
| `TrustServerCertificate=true`, without `Encrypt=Strict` (validation bypass) | `null` | `null` | When the network layer captures it |
| `Encrypt=Strict` | Validation is always performed, as for the rows above. `TrustServerCertificate` is ignored | As for the rows above | When the network layer captures it |

Each row applies when TLS is negotiated and the network layer reports the value; see
[Availability](#availability). A connection that negotiates no TLS has no certificate and no
validation result. The table does not cover combinations of keywords, for example
`ServerCertificate` together with `TrustServerCertificate=true`; those follow the rules in the
connection string keyword reference.

- **Login-only encryption does not validate by default.** With `Encrypt=Optional` against a server
  that replies with encryption off, the mode is `LoginOnly` and TLS protects only the login. The
  driver then validates the certificate only when `TrustServerCertificate` is `false` and the
  connection has a `ServerCertificate` pin, an access token (`SqlConnection.AccessToken`) or an
  access token callback (`SqlConnection.AccessTokenCallback`). Without one of them it does not
  validate, even when `TrustServerCertificate=false` and `HostNameInCertificate` is set:
  the host name is not checked, and `ValidationErrors` and `ChainStatus` are `null`.
  `HostNameInCertificate` changes only the name that is checked when validation runs; it does
  not enable validation. Read `NegotiatedEncryptionMode` to see whether a connection used
  `LoginOnly`.
- **A pinned certificate's validity period depends on the network layer.** Managed SNI compares
  the presented certificate with the `ServerCertificate` file byte for byte and does not evaluate
  the validity period, so a matching certificate reports `None` even after it has expired. Native
  SNI that exports the capture functions checks the validity period of a pinned leaf before the
  comparison: a leaf that is expired or not yet valid is reported as `ChainError` even when it
  matches the configured certificate. `ChainStatus` stays `null` rather than reporting
  `NotTimeValid`, because no chain is built, so with a `ServerCertificate` the pair `ChainError`
  and a `null` `ChainStatus` can mean that the leaf is outside its validity period.
- A `ServerCertificate` file that cannot be read is a configuration error. It is not reported as
  `PinnedCertificateMismatch`.
- When `TrustServerCertificate=true` bypasses validation (it does not with `Encrypt=Strict`), the
  network layer can still capture the certificate that the server presented, but the driver did not
  validate it. A connection that opens in that configuration reports `null` validation values.
  They are not a successful validation.
- The snapshot does not enable, disable, or change any of these settings.

## The server certificate

```csharp
using X509Certificate2? certificate = info.GetServerCertificate();
if (certificate is not null)
{
    Console.WriteLine(certificate.Subject);
}
```

- **Disposal.** Each call returns a new instance. The caller owns it and disposes it. Disposing
  it does not affect the snapshot or later calls.
- **Leaf only, no private key.** The result is the leaf certificate that the server sent, without
  its chain, and it never has a private key. It is not a certificate that the caller configured.
- **Capture limit.** A certificate larger than 64 KiB (65,536 bytes of DER) is not captured, and
  is never truncated. This bounds the memory that a server can make each connection and exception
  hold. The limit applies to managed and native SNI alike.
- **`null` is not "none presented".** The result is `null` when the network layer does not
  capture certificates, when the encoding cannot be read, and when the certificate exceeds the
  limit, as well as when no certificate was presented. `ValidationErrors` and `ChainStatus` can
  still describe a certificate that is unavailable. `ServerCertificateMissing` is the validation
  result that says the server presented none.
- **Not a trust decision.** Do not add the returned certificate to a trust store, pass it to
  `ServerCertificate`, or otherwise use it to bypass validation, unless you have verified it out of
  band. The samples only display it.

## Failed opens, retries and pooling

- **A failed open.** `connection.EncryptionInfo` stays empty. Read `exception.EncryptionInfo`.
  Only an exception that is thrown while opening carries values, and only when some were observed.
  An exception from a command, for example, carries an empty snapshot.
- **What is reported.** Each physical login attempt starts with a clean slate. When the driver
  retries, follows a routing redirect, or tries a failover partner, only the last attempt is
  reported. Values from earlier attempts are never carried into a later attempt's exception.
- **A login failure after TLS.** A login failure that happens after the TLS handshake (for example,
  a rejected login or an unavailable database) carries the values that the handshake observed.
  `ValidationErrors` of `None` then shows that validation passed and the failure has another cause.
- **Pooled connections.** A connection that is checked out from a pool reports the snapshot that its
  physical connection recorded when it logged in. No new handshake takes place, so the same
  snapshot is returned. When a pool's blocking period rethrows its stored `SqlException`, the
  rethrown exception carries the snapshot of the original failed attempt.
- **Reconnects.** A connection that transparently reconnects after the server drops an idle connection
  opens a new physical connection, so the property then returns the new login's snapshot.
- **Close.** Closing or disposing a connection resets its property to empty. A snapshot that you
  already obtained is immutable and does not change.

## Logging and serialization

- Do not log or serialize the `SqlConnectionEncryptionInfo` object as a whole. It does not override
  `ToString()`, so string formatting yields only its type name, but structured logging and
  serializers can read its public properties. Select the values you need and write them
  explicitly.
- Reading or populating the snapshot adds no logging, trace events, telemetry or exception-message
  text. It does not change what the driver's existing diagnostics write, and those diagnostics can
  already contain certificate details: for example, managed SNI traces can include the subject of
  a validated certificate and certificate chain status text, and the exception for a certificate
  validation failure can include chain status text. Apply your log retention and redaction rules
  to them independently of this API.
- The certificate's subject, issuer, and subject alternative names can reveal host names. Treat them
  as environment information. Do not log the certificate bytes unless you need them.
- The snapshot is not part of the serialized state of `SqlException`: `SqlException.EncryptionInfo`
  is not serialized, and a deserialized exception returns an empty snapshot.

## Availability

The values that are populated depend on the network layer:

| Network layer | Mode | Protocol | Cipher suite | Certificate, validation errors, chain status |
| --- | --- | --- | --- | --- |
| Managed SNI (.NET on Linux and macOS, and on Windows when `Switch.Microsoft.Data.SqlClient.UseManagedNetworkingOnWindows` is enabled) | Reported | Reported when TLS is negotiated | Reported when TLS is negotiated | Reported when TLS is negotiated and the configuration produces them |
| Native SNI (Windows), with a native library that exports the capture functions | Reported | Reported when TLS is negotiated | Reported when TLS is negotiated | Reported when TLS is negotiated and the configuration produces them |
| Native SNI (Windows), with a library that does not export them | Reported | Reported when TLS is negotiated and the attempt succeeds, and for some failures | Not reported | Not reported |

"Reported" describes the capability of the network layer. A value is still `null` when the attempt
did not reach the phase that produces it, and some values depend on the configuration:

- A connection that negotiates no TLS (for example, `Encrypt=Optional` against a server that
  explicitly reports that it does not support encryption) reports the mode `None`, and `null` for
  the protocol, cipher suite, certificate, validation results and chain status. This differs from
  `LoginOnly` (for example, `Encrypt=Optional` against a server that replies with encryption off),
  where TLS protects only the login: the TLS values are then available as for other TLS
  connections.
- Validation results and chain status are `null` when the driver does not validate the certificate,
  for example with `TrustServerCertificate=true` or with `LoginOnly` encryption and no pin or access
  token (see [Pinning and bypass](#pinning-and-bypass)), and chain status is `null` when pinning.
- The certificate is `null` when it is unavailable (see [The server certificate](#the-server-certificate)).

Native SNI is shipped in the `Microsoft.Data.SqlClient.SNI` (.NET Framework) and
`Microsoft.Data.SqlClient.SNI.runtime` (.NET on Windows) packages. The capture functions are new,
and **the SNI 8.0.0 package that this repository references does not export them**. A native SNI
package that exports them is required for the values that the third row lists as not reported;
nothing here names its version. The driver detects a missing export once per process and then
returns `null` for the affected values. Connections are never affected: they open, fail, and
report errors exactly as before.

Example outputs from the samples on Windows, with the server name redacted. "Unavailable" means
that the value was `null`:

| Configuration | Mode | Protocol | Cipher | Validation errors | Chain status | Certificate |
| --- | --- | --- | --- | --- | --- | --- |
| Managed SNI, trusted certificate | `Full` | `Tls12` | `0xC030` | `None` | `NoError` | Available |
| Managed SNI, `TrustServerCertificate=true` | `Full` | `Tls12` | `0xC030` | unavailable | unavailable | Available |
| Managed SNI, `HostNameInCertificate` with a name that the certificate lacks | `Full` | `Tls12` | `0xC030` | `HostNameMismatch` | `NoError` | Available |
| Managed SNI, untrusted self-signed certificate | `Full` | `Tls12` | `0xC030` | `HostNameMismatch, ChainError` | `UntrustedRoot` | Available |
| SNI 8.0.0, success (.NET and .NET Framework) | `Full` | `Tls12` | unavailable | unavailable | unavailable | Unavailable |
| SNI 8.0.0, host name mismatch | `Full` | `Tls12` | unavailable | unavailable | unavailable | Unavailable |
| SNI 8.0.0, untrusted chain | `Full` | unavailable | unavailable | unavailable | unavailable | Unavailable |

Use `NegotiatedCipherSuiteId` in code that must also run on .NET Framework or be CLS-compliant.

## Running the samples

Set `SQLCLIENT_SAMPLE_CONNECTION_STRING` to a connection string, then run the project that builds
the samples against this repository's driver. See its
[README](apps/EncryptionInfoSamples/README.md) for the commands.

The samples do not enable `TrustServerCertificate`, install a certificate, or register a callback.
The failure sample sets `TrustServerCertificate=false` and, unless the string uses `Encrypt=Strict`,
`Encrypt=Mandatory`, so that validation is enforced: `Encrypt=Optional` can negotiate `LoginOnly`
encryption, which does not validate the certificate without a pin or access token. The connection
sample uses your connection string as given; see [Pinning and bypass](#pinning-and-bypass) for how
its settings affect the validation results. To produce a certificate validation failure, connect to
a server whose certificate your machine does not trust, or add
`HostNameInCertificate=<a name that the certificate does not contain>`.

## See also

- [Design note: connection encryption information](design-notes/2353-connection-encryption-info.md)
- [Migrating connection networking defaults](networking-defaults.md)
- [Issue #2353](https://github.com/dotnet/SqlClient/issues/2353)

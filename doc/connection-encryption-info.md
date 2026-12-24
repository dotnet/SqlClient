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
`HostNameInCertificate` is applied), `ChainError` (see `ChainStatus`), and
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
| Default validation (`TrustServerCertificate=false`, no `ServerCertificate`) | The driver's verdict, `None` when it passes | The chain flags (`NoError` when clean) | Captured |
| `HostNameInCertificate=<name>` | Same, with the host name checked against `<name>`. A name that `HostNameInCertificate` accepts is not a mismatch | Same | Captured |
| `ServerCertificate=<file>` (pinning) | `None` when the certificates match, `PinnedCertificateMismatch` when they differ | `null`: no chain is consulted | Captured |
| `TrustServerCertificate=true` (validation bypass) | `null` | `null` | Captured |
| `Encrypt=Strict` | As for default validation. `TrustServerCertificate` is ignored | As for default validation | Captured |

- A `ServerCertificate` file that cannot be read is a configuration error. It is not reported as
  `PinnedCertificateMismatch`.
- With `TrustServerCertificate=true`, the driver still captures the certificate that the server
  presented, but it did not validate it. A connection that opens in that configuration reports
  `null` validation values. They are not a successful validation.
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

- `SqlConnectionEncryptionInfo` does not override `ToString()`. Logging the object records only its
  type name, so write the values you need explicitly.
- The values are never added to exception messages, traces, or default telemetry.
- The certificate's subject, issuer, and subject alternative names can reveal host names. Treat them
  as environment information. Do not log the certificate bytes unless you need them.
- The snapshot is not serialized. `SqlException.EncryptionInfo` is not part of the serialized
  state of the exception; a deserialized exception returns an empty snapshot.

## Availability

The values that are populated depend on the network layer:

| Network layer | Mode | Protocol | Cipher suite | Certificate, validation errors, chain status |
| --- | --- | --- | --- | --- |
| Managed SNI (.NET on Linux and macOS, and on Windows when `Switch.Microsoft.Data.SqlClient.UseManagedNetworkingOnWindows` is enabled) | Yes | Yes | Yes | Yes |
| Native SNI (Windows), with a native library that exports the capture functions | Yes | Yes | Yes | Yes |
| Native SNI (Windows), with a library that does not export them | Yes | Only for some failures; always on success | No | No |

Native SNI is shipped in the `Microsoft.Data.SqlClient.SNI` (.NET Framework) and
`Microsoft.Data.SqlClient.SNI.runtime` (.NET on Windows) packages. The capture functions are new,
and **the SNI 8.0.0 package that this repository references does not export them**. A native SNI
package that does is not available from this repository yet, and nothing here names its version.
The driver detects a missing export once per process and then returns `null` for the affected
values. Connections are never affected: they open, fail, and report errors exactly as before.

These outputs were observed from the samples on Windows, with the server name redacted:

| Configuration | Mode | Protocol | Cipher | Validation errors | Chain status | Certificate |
| --- | --- | --- | --- | --- | --- | --- |
| Managed SNI, trusted certificate | `Full` | `Tls12` | `0xC030` | `None` | `NoError` | Captured |
| Managed SNI, `TrustServerCertificate=true` | `Full` | `Tls12` | `0xC030` | unavailable | unavailable | Captured |
| Managed SNI, `HostNameInCertificate` with a name that the certificate lacks | `Full` | `Tls12` | `0xC030` | `HostNameMismatch` | `NoError` | Captured |
| Managed SNI, untrusted self-signed certificate | `Full` | `Tls12` | `0xC030` | `HostNameMismatch, ChainError` | `UntrustedRoot` | Captured |
| SNI 8.0.0, success (.NET and .NET Framework) | `Full` | `Tls12` | unavailable | unavailable | unavailable | Not captured |
| SNI 8.0.0, host name mismatch | `Full` | `Tls12` | unavailable | unavailable | unavailable | Not captured |
| SNI 8.0.0, untrusted chain | `Full` | unavailable | unavailable | unavailable | unavailable | Not captured |

Not verified from this repository: native SNI with a library that exports the capture functions
(covered only by unit tests with substituted native delegates), managed SNI on Linux and macOS
(Windows managed SNI was used instead), and `Encrypt=Strict` against a real server (covered only by
simulated-server unit tests).

Use `NegotiatedCipherSuiteId` in code that must also run on .NET Framework or be CLS-compliant.

## Running the samples

Set `SQLCLIENT_SAMPLE_CONNECTION_STRING` to a connection string, then run the project that builds
the samples against this repository's driver. See its
[README](apps/EncryptionInfoSamples/README.md) for the commands.

The samples never set `TrustServerCertificate`, install a certificate, or register a callback. To
produce a certificate validation failure, connect to a server whose certificate your machine does
not trust, or add `HostNameInCertificate=<a name that the certificate does not contain>`.

## See also

- [Design note: connection encryption information](design-notes/2353-connection-encryption-info.md)
- [Migrating connection networking defaults](networking-defaults.md)
- [Issue #2353](https://github.com/dotnet/SqlClient/issues/2353)

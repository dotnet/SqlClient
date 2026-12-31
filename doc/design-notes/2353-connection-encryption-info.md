# Design note: #2353 — connection encryption information

| | |
|---|---|
| **Issue** | [#2353](https://github.com/dotnet/SqlClient/issues/2353) |
| **Status** | Public API approved; managed (Managed SNI) and Windows native interop capture are merged. Native capture needs a `sni.dll` that exports the new functions; the SNI 8.0.0 package that this branch references does not (see [SNI dependency](#native-sni-certificate-capture)). Targets 8.1.0-preview1; unreleased. |
| **Primary consumer** | SQL Server Management Studio (SSMS); the API is general-purpose |
| **Public surface** | `SqlConnection.EncryptionInfo`, `SqlException.EncryptionInfo`, `SqlConnectionEncryptionInfo`, `SqlConnectionEncryptionMode`, `SqlServerCertificateValidationErrors` |
| **User guidance** | [Connection encryption information](../connection-encryption-info.md); samples [`SqlConnection_EncryptionInfo.cs`](../samples/SqlConnection_EncryptionInfo.cs) and [`SqlException_EncryptionInfo.cs`](../samples/SqlException_EncryptionInfo.cs) |

This note describes the approved API for exposing the encryption that a connection
actually negotiated and the outcome of server certificate validation. Its public API
shape was reviewed with the SSMS team. The implementation was delivered as a stack of pull
requests, listed in the implementation plan. This note is a design reference; the
[user guidance](../connection-encryption-info.md) is the document for application developers.

---

## 1. Motivation

Today an application can only see the encryption it *requested* (`Encrypt`,
`TrustServerCertificate`, `HostNameInCertificate`, `ServerCertificate`). It cannot see
what was actually negotiated, and when certificate validation fails the only information
available is the localized exception message.

The API brings the negotiated encryption mode, TLS version, the server-presented
certificate, and structured validation results into one model that is available for both
successful and failed connection attempts. Tools such as SSMS can then show connection
security properties and build actionable failure messages from the driver's own
observations, without a second handshake.

## 2. Scenarios

| Scenario | Proposed capability | Value |
| --- | --- | --- |
| Show security information for an open connection | Read the negotiated encryption mode, TLS version, and presented server certificate from `connection.EncryptionInfo`. | Display the actual negotiated values. |
| Explain a failed certificate validation | Read typed validation errors, applicable chain-status flags, and the presented certificate from `exception.EncryptionInfo`, when captured. | Build user-facing messages from structured results rather than localized exception text. |
| Identify the certificate involved in the attempt | Call `GetServerCertificate()` to get the leaf certificate captured from that attempt. | Show subject, issuer, validity, SANs, and thumbprint of the certificate observed on that same connection attempt. |

## 3. Approved API

Both `SqlConnection.EncryptionInfo` and `SqlException.EncryptionInfo` expose the same
`SqlConnectionEncryptionInfo` snapshot, which is read-only to the caller. The object is
always present; each field is `null` when the information is unavailable or not
applicable.

| Property on `SqlConnectionEncryptionInfo` | Type | Meaning |
| --- | --- | --- |
| `ChainStatus` | `X509ChainStatusFlags?` | Applicable chain-validation flags, such as `UntrustedRoot`, `NotTimeValid`, or `Revoked`. |
| `NegotiatedCipherSuite` | `TlsCipherSuite?`; .NET only; not CLS-compliant | The same value as `NegotiatedCipherSuiteId`, typed as `System.Net.Security.TlsCipherSuite`. |
| `NegotiatedCipherSuiteId` | `int?` on every target framework; CLS-compliant | IANA TLS cipher suite identifier selected by the server, such as `0x1302` (`TLS_AES_256_GCM_SHA384`). |
| `NegotiatedEncryptionMode` | `SqlConnectionEncryptionMode?` | Actual encryption outcome, not the requested `Encrypt` setting. |
| `NegotiatedEncryptionProtocol` | `SslProtocols?` | Negotiated TLS version, such as TLS 1.2 or TLS 1.3. |
| `ValidationErrors` | `SqlServerCertificateValidationErrors?` | Effective certificate-validation result under the connection's configured rules. |

| Method on `SqlConnectionEncryptionInfo` | Return type | Meaning |
| --- | --- | --- |
| `GetServerCertificate()` | `X509Certificate2?` | The leaf certificate the server presented, as a new instance on every call, or `null` when none was captured. Not the caller's configured certificate. |

```csharp
using System;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Microsoft.Data.SqlClient
{
    public sealed partial class SqlConnection
    {
        // Snapshot captured for the current open connection. Always non-null; empty
        // before opening, while opening, and after closing or disposing.
        public SqlConnectionEncryptionInfo EncryptionInfo { get; }
    }

    public sealed partial class SqlException
    {
        // Snapshot captured for the connection attempt that produced this exception.
        // Always non-null. Its presence alone does not indicate a certificate failure.
        public SqlConnectionEncryptionInfo EncryptionInfo { get; }
    }

    public sealed class SqlConnectionEncryptionInfo
    {
        public X509ChainStatusFlags? ChainStatus { get; }
#if NET
        [CLSCompliant(false)]
        public System.Net.Security.TlsCipherSuite? NegotiatedCipherSuite { get; }
#endif
        public int? NegotiatedCipherSuiteId { get; }
        public SqlConnectionEncryptionMode? NegotiatedEncryptionMode { get; }
        public SslProtocols? NegotiatedEncryptionProtocol { get; }
        public SqlServerCertificateValidationErrors? ValidationErrors { get; }

        // New instance on every call; the caller owns and disposes it.
        public X509Certificate2? GetServerCertificate();
    }

    public enum SqlConnectionEncryptionMode : byte
    {
        None = 0,      // Unencrypted connection.
        LoginOnly = 1, // Login is protected; subsequent session traffic is unencrypted.
        Full = 2,      // Full-session encryption.
        Strict = 3     // TDS 8.0 strict encryption.
    }

    [Flags]
    public enum SqlServerCertificateValidationErrors
    {
        None = 0,
        ServerCertificateMissing = 1,
        HostNameMismatch = 2,
        ChainError = 4,
        PinnedCertificateMismatch = 8
    }
}
```

Applications cannot construct `SqlConnectionEncryptionInfo`; the driver creates the
snapshots.

### How the encryption mode is negotiated

`NegotiatedEncryptionMode` reports both how encryption was negotiated and how much of the
connection it covers, so callers do not need to infer it from the TDS version:

| Value | How it is negotiated | Traffic covered by TLS |
| --- | --- | --- |
| `None` | TDS 7.x PRELOGIN; neither side requested encryption and no login TLS was set up. | None. |
| `LoginOnly` | TDS 7.x PRELOGIN `ENCRYPT_OFF` from both sides; TLS protects only the login. | The LOGIN7 packet only; later session traffic is plaintext. |
| `Full` | TDS 7.x PRELOGIN `ENCRYPT_ON`/`ENCRYPT_REQ`; TLS is set up after PRELOGIN. | Everything after PRELOGIN, including login and session traffic. PRELOGIN itself is plaintext. |
| `Strict` | TDS 8.0 (`Encrypt=Strict`); TLS is set up before any TDS packet. | All TDS traffic, including PRELOGIN. |

The requested `Encrypt` setting is not echoed back; the value reflects the outcome the
driver observed.

### Negotiated cipher suite

`NegotiatedCipherSuiteId` is the 16-bit identifier from the IANA TLS Cipher Suites
registry for the suite the server selected in its ServerHello, for example `0x1302` for
`TLS_AES_256_GCM_SHA384`. It is not a Windows `ALG_ID`.

- **One shared member, plus a strong type on .NET:** `NegotiatedCipherSuiteId` is `int?`
  on every target framework. On .NET only, `NegotiatedCipherSuite` exposes the same value
  as `System.Net.Security.TlsCipherSuite?`, the type `SslStream.NegotiatedCipherSuite`
  uses. .NET Framework and .NET Standard 2.0 have no `NegotiatedCipherSuite` member,
  because `TlsCipherSuite` does not exist there.
- **Why not a per-target type for one property name:** the package ships a
  `netstandard2.0` reference assembly. If `NegotiatedCipherSuite` were `ushort?` there and
  `TlsCipherSuite?` on .NET, a library compiled against .NET Standard would bind to
  `Nullable<ushort> get_NegotiatedCipherSuite()`, which does not exist in the .NET
  implementation, and would fail at run time with `MissingMethodException`. With this
  shape, the only member present on every target has an identical signature everywhere.
- **CLS compliance:** `NegotiatedCipherSuiteId` is CLS-compliant and carries no
  attribute. `TlsCipherSuite` is backed by `ushort`, so `NegotiatedCipherSuite` is marked
  `[CLSCompliant(false)]`, as `SslStream.NegotiatedCipherSuite` is. The assembly stays
  `[CLSCompliant(true)]`.
- **Unknown identifiers are preserved:** both properties return the captured identifier
  unchanged, without `Enum.IsDefined` filtering, so newly registered or GREASE values are
  not dropped.
- **Internal contract:** on .NET, the internal constructor takes `TlsCipherSuite?`, so the
  value stays strongly typed from `SslStream` to the public API; both properties are
  assigned from it. On .NET Framework, it takes an `int?` that must be in the range 0 to
  0xFFFF.
- **`null` means unavailable:** no TLS, the value was not captured on the current code
  path, the network layer (for example, an older native SNI) does not report it, or the
  attempt failed before the value was known. It does not mean the server selected no
  suite.
- **Failures keep observed values:** a ServerHello can select a suite and the handshake
  can still fail afterward, for example during certificate validation. As with
  `NegotiatedEncryptionProtocol`, a value that was observed is kept in the snapshot
  attached to `SqlException`.
- **Out of scope:** the client's offered suite list, CAPI2-level chain detail, and
  key-exchange group or post-quantum information.

### Server certificate

Following the threat model review, the snapshot exposes the full certificate the server
presented instead of a hash of it. A hash only lets a caller correlate against a
certificate it already has; the certificate itself lets tools show subject, issuer,
validity, subject alternative names, and any thumbprint the caller wants to compute.

- **Leaf only, public data only:** the certificate is what the server sent in the TLS
  handshake. The chain is not included, and the certificate never has a private key.
- **Captured on success and on failure:** where the network implementation captures
  certificates, the certificate is captured when the server presents one, including with
  `TrustServerCertificate=true` and when validation fails (read it from
  `SqlException.EncryptionInfo`).
- **`null` means unavailable:** `GetServerCertificate()` returning `null` does not mean the
  server presented no certificate. The certificate can be unavailable because the network
  implementation doesn't capture it, its encoding can't be read or decoded, or it exceeds the
  capture limit below. `ValidationErrors` and `ChainStatus` can still describe a certificate
  that is unavailable. Omitting the certificate is not a validation error, so
  `SqlServerCertificateValidationErrors` has no member for it, and it doesn't change the trust
  decision. The public docs state this.
- **Diagnostics only:** returning a certificate is not a trust decision. Validation results
  are reported separately through `ValidationErrors` and `ChainStatus`, and callers must
  not use the certificate to override or bypass the driver's validation.
- **Storage:** the snapshot shares the accumulator's private copy of the DER bytes, which is
  never mutated, so building a snapshot copies nothing. Each call parses them
  with `X509CertificateLoader.LoadCertificate` (from `Microsoft.Bcl.Cryptography` on .NET
  Framework). Bytes that cannot be decoded are reported as `null`. The snapshot API never
  writes the bytes to `ToString()`, exception messages, traces, or serialization.
- **Capture limit:** certificates larger than 64 KiB (65,536 bytes, DER) are not captured.
  - *Why a cap:* the DER bytes are retained on the connection, carried into the pooled
    connection's info, and attached to `SqlException`. TLS's 24-bit certificate length
    fields let a server send a leaf of about 16 MiB. Without a cap, a hostile or
    misconfigured server could make every connection, and every exception, hold a large
    blob (memory amplification).
  - *Why 64 KiB:* real leaf certificates are a few KiB, so 64 KiB leaves a wide margin.
    It matches native SNI's `SNI_CERT_MAX_CAPTURED_SIZE` (65536), so managed and native
    SNI behave the same.
  - *Above the cap:* the certificate is not captured and `GetServerCertificate()` returns
    `null`. The bytes are never truncated. The handshake, validation, and the other
    encryption-info fields are unaffected.
  - *Where the rule lives:* `EncryptionInfoAccumulator` owns the rule
    (`MaxServerCertificateDerBytesSize`, `IsReportableServerCertificateSize`), and its
    `ServerCertificateDerBytes` setter applies it to every producer, so an oversized
    certificate is never retained.

#### Why a method rather than a property

- **Ownership:** `X509Certificate2` is disposable. Returning a new instance on each call
  makes the caller the clear owner. A shared instance would leave it unclear who disposes
  it, and disposing it would break other readers of the same snapshot.
- **Immutability:** on .NET Framework, `X509Certificate2` is mutable (`Import`, `Reset`).
  A shared instance would let one caller change what others see; a fresh instance per
  call keeps the snapshot immutable.
- **Cost:** each call parses the certificate. .NET design guidelines advise against
  hiding that kind of work, or returning a new object each time, behind a property getter.

### Certificate-validation outcomes

`SqlServerCertificateValidationErrors` is a flags enum; applicable errors can coexist.

| Value | Meaning |
| --- | --- |
| `None = 0` | Applicable validation ran and reported no error. |
| `ServerCertificateMissing = 1` | An authoritative validation result indicates that the server did not present its certificate. Not a missing local certificate file. |
| `HostNameMismatch = 2` | The certificate did not match the expected hostname after applying configured hostname rules. |
| `ChainError = 4` | Chain validation reported an error; `ChainStatus` supplies the captured detail. |
| `PinnedCertificateMismatch = 8` | The presented certificate did not match the certificate configured through `ServerCertificate`. |

A pin mismatch is distinct from a chain error: the existing pin check compares
certificate bytes, and this API does not change that comparison. Managed SNI does not
evaluate the validity period of a pinned certificate, so a matching expired or not-yet-valid
certificate reports `None`. Native SNI that exports the capture functions checks a pinned
leaf's validity period before the comparison, so such a leaf reports `ChainError` even when it
matches, and `ChainStatus` stays `null` because no chain is built. A missing or unreadable
configured file is not a completed pin comparison and is not reported as a mismatch.

## 4. Behavior

- **Success and failure:** after `Open()` or `OpenAsync()` succeeds, read
  `connection.EncryptionInfo`. If opening throws `SqlException`, read
  `exception.EncryptionInfo`. Its presence alone does not identify a certificate
  failure.
- **Unknown is not success:** `null` means unavailable, not applicable, or skipped.
  Zero-valued `None` / `NoError` means the applicable validation ran without reporting
  errors. If `TrustServerCertificate` bypasses validation, the skipped validation fields
  remain `null`; a successful connection does not prove that certificate validation
  occurred. The same holds for login-only TLS (`LoginOnly`): the parser requests certificate
  validation only for `Full` TLS (when `TrustServerCertificate=false`), or when
  `TrustServerCertificate=false` and a `ServerCertificate` pin, an access token or an access
  token callback is present. Without those, `HostNameInCertificate` is not applied either, and
  both validation fields remain `null`.
- **Only applicable results:** the driver reports its effective verdict, not raw errors
  that configured hostname or pin rules resolved. For a pin-only validation path,
  `ChainStatus` remains `null` rather than reporting an invented chain failure. Absence
  of `Revoked` does not establish that revocation was checked.
- **Lifetime:** the connection snapshot is empty before opening, while opening, and after
  close or dispose. Previously retained snapshots and exception snapshots don't change.
  Pooled connections report the underlying physical connection's saved information;
  retry and redirect results refer only to the terminal attempt. An idle connection
  reconnect opens a new physical connection, so reading the property afterward returns the
  new login's snapshot. When a pool's blocking period rethrows its cached `SqlException`
  (`Pool Blocking Period=AlwaysBlock`), the clone carries the same snapshot as the original
  failed attempt, because no new handshake took place.
- **No additional validation:** reading these properties performs no handshake or
  certificate check and doesn't change trust decisions.
- **No message changes:** the snapshot API adds no values to exception messages,
  `ToString()`, traces or default telemetry, and adds no logging of its own. Existing
  diagnostics are unchanged and can already contain certificate details (for example, managed
  SNI traces include a validated certificate's subject and chain status text, and a
  certificate validation exception can include chain status text), so this is not a guarantee
  that such information never appears in logs. `SqlConnectionEncryptionInfo` has no `ToString()`
  override, so structured logging and serializers can still read its public properties;
  applications control their own display and logging.
- **Serialization:** the snapshot is not serialized with `SqlException`; a deserialized
  exception returns an empty snapshot.
- **Diagnostics only:** the snapshot must not be used to make security decisions; the
  driver's own validation is authoritative.

### Negotiated mode mapping

`NegotiatedEncryptionMode` reflects the final state of the physical connection after
login, derived from the client `Encrypt` setting and the server's PRELOGIN response:

| Client `Encrypt` | Server PRELOGIN `ENCRYPTION` | Reported mode | Protocol |
| --- | --- | --- | --- |
| `Strict` (TDS 8.0) | — (TLS before PRELOGIN) | `Strict` | Negotiated TLS version |
| `Mandatory` / `true` | `ENCRYPT_OFF`, `ENCRYPT_ON`, `ENCRYPT_REQ` | `Full` | Negotiated TLS version |
| `Optional` / `false` | `ENCRYPT_REQ` | `Full` | Negotiated TLS version |
| `Optional` / `false` | `ENCRYPT_OFF` (TLS removed after LOGIN7) | `LoginOnly` | Negotiated TLS version |
| `Optional` / `false` | `ENCRYPT_ON` / `ENCRYPT_NOT_SUP` | `None` | `null` |

With `Optional`, the client sends `ENCRYPT_OFF` in PRELOGIN. Only a server reply of
`ENCRYPT_REQ` upgrades the session to full encryption; `ENCRYPT_ON` leaves the client option
`OFF`, so no TLS handshake runs and the mode is `None`.

**Diagnosing an Optional connection without TLS.**

With `Encrypt=Optional`, a PRELOGIN response that omits the encryption option also
leaves the connection without TLS. For an open connection, read
`connection.EncryptionInfo.NegotiatedEncryptionMode` to distinguish `None`,
`LoginOnly`, `Full`, and `Strict`. `LoginOnly` describes TLS during login, not
full-session encryption. A `null` mode means the outcome was not recorded; it does
not mean `None`.

When the existing `Microsoft.Data.SqlClient.EventSource` Trace keyword (`2`) is
enabled at Informational level, `ConsumePreLoginHandshake` emits a
`No TLS was negotiated` trace for its no-TLS path. The message includes the parser
object ID and two PRELOGIN facts:

| Encryption option present | Server supports encryption | Interpretation |
| --- | --- | --- |
| `False` | `False` | The response omitted the encryption option. |
| `True` | `False` | The response explicitly reported `ENCRYPT_NOT_SUP`. |
| `True` | `True` | The response included an encryption option other than `ENCRYPT_NOT_SUP`, but negotiation did not select TLS. |

This trace describes one physical PRELOGIN attempt, not successful login or the
state of a later retry or routed connection. It is not emitted for login-only,
full-session, or Strict TLS paths. It does not change negotiation, connection
acceptance, or the default tracing configuration, and contains no endpoint,
connection string, or certificate data.

**Failure path.** Each value is recorded as soon as it is known for the attempt; the requested
settings are never used as substitutes for an unknown value. The mode is recorded when it is
selected, before any TLS handshake: for `Strict` (TDS 8) immediately before the TLS-first
handshake, because it is a connection invariant, and otherwise when the PRELOGIN response
selects it. A TLS failure therefore reports the mode with a `null` protocol and cipher suite,
unless those were observed. A TDS 7.x PRELOGIN failure that happens before the mode is selected
(including the server rejecting the requested encryption) leaves the mode `null`. When no TLS is
negotiated (`Optional` against a server that replies `ENCRYPT_NOT_SUP`), the mode `None` is
recorded at PRELOGIN with a `null` protocol, so a later LOGIN7 failure (for example error 18456)
reports mode `None` and a `null` protocol. Values are captured per physical login attempt and
reset for every routing, retry, and failover attempt, and for the reconnect `TdsParser.Connect`
makes when the server reports an instance failure in its PRELOGIN response, so a mode from an
earlier attempt never reaches a later attempt's exception.
**Failure scope.** A `SqlException` thrown while opening a connection carries the encryption
info whenever any is available, whatever its cause. Failures in the login sequence in
`SqlConnectionInternal.OpenLoginEnlist` (PRELOGIN, TLS, LOGIN7, routing and failover) carry the
values of the terminal attempt. Automatic `System.Transactions` enlistment at the end of a
non-pooled login runs inside that sequence, so its failures carry the values the completed login
negotiated. When a pooled connection is checked out, its automatic enlistment (`Activate` →
`Enlist`) can fail without a new login; that exception carries the snapshot the physical
connection published when it logged in. Exceptions raised before any value was observed, and
non-`SqlException` failures, keep `Empty`.
- **Managed SNI** validates the server certificate inside the handshake, in the
  `RemoteCertificateValidationCallback`. `SslStream` agrees the protocol version before it
  raises the callback, so the callback records `SslStream.SslProtocol` into the attempt's
  accumulator (see below). When validation fails `EnableSsl` fails, and the accumulator already
  holds what the callback observed, so the exception reports the mode selected at PRELOGIN
  together with that protocol. Managed SNI is used only on .NET (`net10.0`).
- **Native SNI** reports the protocol through `dwProtocol` in the certificate capture, or
  through the handshake wait, and the cipher suite through `dwCipherSuite`. Native deferred
  validation is always on: Schannel agrees the protocol and cipher suite, `EnableSsl` reports
  success, and an untrusted or mismatched certificate only surfaces as an SSL-provider SNI error
  on the first post-handshake I/O (the LOGIN7 write). `TdsParser.EnableSsl` has already assigned
  the observed protocol, cipher suite and certificate details to the accumulator, and nothing
  erases them when the error is processed. With an `sni.dll` that provides the validation info
  export, an untrusted-certificate failure therefore reports the mode selected for the attempt
  (`Full`, or `Strict`), the server-selected protocol and the cipher suite, together with the
  certificate details (the tests assert this when the export is present). Observing the
  protocol does not mean the handshake completed. An older `sni.dll` without the export reports
  no certificate details and no cipher suite. It still reports the mode, and the protocol for
  some failures only. Observed against the SNI 8.0.0 package that
  this branch references: a host-name mismatch carries the mode and protocol, while an
  untrusted chain carries the mode only. Which of these applies depends on that library's
  validation behavior, so do not rely on the protocol being present.

These rules only touch mode and protocol; certificate fields are never affected. Once login
completes the accumulator is released, so SSL errors on an open connection never alter a published
snapshot.

**Cipher suite.** Producers assign the accumulator's `CipherSuite` property directly. On .NET it
is a `TlsCipherSuite?`, which the accumulator stores and passes to the snapshot constructor
unchanged. On .NET Framework it is the IANA identifier as an `int?`; the property setter ignores
values outside 0-0xFFFF instead of failing the login. On both, the setter stores `0`
(`TLS_NULL_WITH_NULL_NULL`, which is never negotiated) as `null`. Likewise, the `Protocol`
setter stores `SslProtocols.None` as `null`. The accumulator owns these reporting rules;
transports pass values through as they observed them. Both cipher suite properties read the same value. The value is reset with the other fields at the start of every physical login
attempt and flows into the snapshot published on `SqlConnection` and attached to `SqlException`.
Managed SNI records it from `SslStream.NegotiatedCipherSuite` in its validation callback,
and native SNI records it from `dwCipherSuite` (see the native section). On failure an observed cipher suite is kept, like the protocol. A cipher suite is
only reported once a ServerHello selected it, so it is not dropped when the protocol is
unavailable.

### Managed SNI certificate capture

Managed SNI records the handshake from the `RemoteCertificateValidationCallback` that runs
during the TLS handshake. Capture reuses the callback's inputs and SqlClient's existing verdict;
it performs no extra validation or network work and doesn't change trust decisions, messages, or
tracing.

Two types are involved:

- `SqlConnectionEncryptionInfo` is the public, immutable snapshot.
- `EncryptionInfoAccumulator` is the internal, mutable, per-attempt accumulator that SqlClient
  fills in as the login proceeds and converts to a snapshot. It decides which observed values
  are reported.

`TdsParser.EnableSsl` passes the attempt's accumulator through `TdsParserStateObject.EnableSsl`
to the SNI handle (MARS passes it to the physical handle). The TCP and named-pipe handles
register the validation callback for each handshake through `SslClientAuthenticationOptions`,
with a closure over a local reference to the accumulator. The callback writes the TLS protocol,
cipher suite, presented certificate, validation errors and chain status directly to the
accumulator, whether the handshake then succeeds or fails, so a failed handshake's exception
carries them. Each callback invocation overwrites the previous values. The handle clears the
local reference in a `finally` when `EnableSsl` returns, so a late callback cannot write to the
attempt's accumulator, and the handle keeps no handshake state. The callback runs before the
authentication call completes, so no extra synchronization is needed. The parser does not read
the protocol or cipher suite from the stream again. Only a transport that did not record the
protocol during the handshake (native SNI) has it recorded from the completed
handshake instead.

The accumulator's property names differ from the public snapshot's. The tables below use the
accumulator names and give the public member in parentheses.

| Accumulator property (public member) | Source | `null` when |
| --- | --- | --- |
| `ServerCertificateDerBytes` (`GetServerCertificate()`; the snapshot's internal field is `PresentedServerCertificateRawData`) | A copy of the presented leaf certificate's DER encoding (`X509Certificate2.RawDataMemory`, copied by the accumulator only when it is within the cap), shared by the snapshot without a further copy | No certificate was presented, its encoding could not be read, or it exceeds the 64 KiB cap (`EncryptionInfoAccumulator.MaxServerCertificateDerBytesSize`, matching native SNI's `SNI_CERT_MAX_CAPTURED_SIZE`; never truncated, see *Capture limit*). Captured even when `TrustServerCertificate` bypasses validation, and on validation failure. |
| `ValidationErrors` (`ValidationErrors`) | Effective SqlClient verdict: `ServerCertificateMissing`, `ChainError`, `HostNameMismatch` (after `HostNameInCertificate`), `PinnedCertificateMismatch` (`ServerCertificate`); `None` when validation passed | Validation was bypassed (`TrustServerCertificate`, or login-only TLS without a pin, access token or access token callback, even with `HostNameInCertificate`), or the configured `ServerCertificate` file could not be read. |
| `ChainStatus` (`ChainStatus`) | Bitwise OR of the original callback chain's `ChainStatus` flags (no chain rebuild); `NoError` when the chain was evaluated cleanly | Validation was bypassed (see above), `ServerCertificate` pinning is used (the chain isn't consulted), no certificate was presented, or the platform reported a chain error without flags. |

The host name check can throw before the final verdict is recorded. For example, Managed SNI
named pipes validate against the target `.`, which `X509Certificate2.MatchesHostname` rejects
with an `ArgumentException`. Errors established before that check, such as `ChainError` and the
callback chain status, are recorded first so they survive the exception. The exception itself is
unchanged. When no error was established before the check, the fields stay `null` rather than
reporting `None`.

**Cipher suite (Managed SNI).** The validation callback records `SslStream.NegotiatedCipherSuite` as a
`TlsCipherSuite?`, on both the TCP and named-pipe handles. `SslStream` processes the ServerHello,
which selects the suite, before it raises the callback, so the value is real there. The tests
confirm it matches the suite a trusted handshake with the same server negotiates, and a
certificate-validation failure still reports the observed suite. `SslStream.SslProtocol` and
`SslStream.NegotiatedCipherSuite` cannot throw once the callback is raised, so they are read
without a `try`/`catch`; only the certificate read is guarded, against `CryptographicException`.
The record keeps the raw value; the accumulator treats a suite of `0` (`TLS_NULL_WITH_NULL_NULL`,
nothing agreed) as unavailable, and `SslProtocols.None` likewise. Without TLS,
the properties are `null`. `NegotiatedCipherSuiteId` returns the same IANA identifier. Managed SNI
runs only on `net10.0`; on `net462` this capture is not compiled, so the cipher suite comes
only from native SNI, which reports it through `NegotiatedCipherSuiteId`.

### Native SNI certificate capture

Native SNI (Windows) records the same details through two `sni.dll` exports that return values
SNI saved during the client TLS handshake: `SNIGetCertValidationInfoWrapper` fills a structure
with the validation details, and `SNIGetServerCertificateWrapper` copies the presented leaf
certificate's DER encoding. Like Managed SNI, the native handle writes the details directly to
the attempt's `EncryptionInfoAccumulator`, which `TdsParser.EnableSsl` passes to
`TdsParserStateObject.EnableSsl` and `WaitForSSLHandShakeToComplete`. The handle records them
after waiting for the handshake to complete, and in `EnableSsl` when adding the SSL provider
fails (before the handle closes). It keeps no handshake state and builds no intermediate record.
Native SNI is the single source of these values, so a usable report replaces all five of them
(certificate, validation errors, chain status, protocol and cipher suite), setting `null` for
any whose availability flag isn't set. Querying performs no validation or network work, never
changes `SNIGetLastError`, and an error code or missing export leaves the
accumulator unchanged without changing the connection outcome or the thrown exception. A null
handle is rejected before reaching native code. Each native handle owns one
`SniNativeCertificateCapture` instance that performs these queries.

`SNI_CERT_VALIDATION_INFO` is a fixed 24-byte blittable structure of `DWORD` fields:
`dwAvailable` (0), `dwValidationMode` (4), `dwProtocol` (8), `dwValidationErrors` (12),
`dwChainStatus` (16) and `dwCipherSuite` (20). It carries no size or version header: the layout
never changes, and a different structure would be exposed through a new export. A field is used
only when its `dwAvailable` flag is set.

The certificate is read only when the `CERTIFICATE` flag (0x4) is set. SqlClient first queries
its size with an empty buffer, which returns `ERROR_INSUFFICIENT_BUFFER` (122) and the size, and
then copies it into a pooled buffer of that size, which must return `ERROR_SUCCESS` with the same
size; the accumulator stores its own copy. A size of 0 or above 64 KiB
(`EncryptionInfoAccumulator.MaxServerCertificateDerBytesSize`), any other return
code (such as `ERROR_NOT_FOUND`, 1168), or a size that changed between the calls leaves the
certificate `null`; the other fields are still reported.

| Accumulator property (public member) | Native source (`dwAvailable` flag) | Mapping |
| --- | --- | --- |
| `ServerCertificateDerBytes` (`GetServerCertificate()`) | `SNIGetServerCertificateWrapper` (`CERTIFICATE` 0x4) | DER bytes copied; 1 byte to 64 KiB |
| `ValidationErrors` (`ValidationErrors`) | `dwValidationErrors` (`VALIDATION_ERRORS`) | Same bit values; unknown bits preserved. For a pinned leaf, the validity period is checked before the comparison with the pin: an expired or not-yet-valid leaf reports `ChainError` even when it matches the configured certificate (Managed SNI does not evaluate the validity period of a pinned certificate) |
| `ChainStatus` (`ChainStatus`) | `dwChainStatus` (`CHAIN_STATUS`) | Raw `CERT_TRUST_*` error status equals `X509ChainStatusFlags`; unknown bits preserved. `null` when `CHAIN_STATUS_LEAF_TIME_ONLY` (0x40) is also set: for a pinned certificate SNI checks only the leaf validity period and builds no chain, matching Managed SNI, which reports no chain status in pinned modes |
| `Protocol` (`NegotiatedEncryptionProtocol`) | `dwProtocol` (`PROTOCOL`) | `SP_PROT_*` client bits mapped as for the handshake result. When native SNI doesn't report it, `TdsParser.EnableSsl` records the protocol from the completed handshake instead. SNI reads it from the Schannel connection info after the server hello, so it is the version the server selected, not the client's offered set |
| `CipherSuite` (`NegotiatedCipherSuiteId`, and `NegotiatedCipherSuite` on .NET) | `dwCipherSuite` (`CIPHER_SUITE` 0x80) | 0 is reported as `null`; values above 0xFFFF are ignored by the accumulator. Exposed as `int?` `NegotiatedCipherSuiteId` on every target; on .NET, `NegotiatedCipherSuite` returns the same value as `TlsCipherSuite`, keeping identifiers with no named member |

The cipher suite is captured at the same points as the certificate and protocol: after a
successful handshake, after a deferred-validation failure, and best effort after an
`InitializeSecurityContext` failure. Native SNI resets all values at every handshake, and an
observed value is kept on failure like the protocol.

**Older `sni.dll`:** `SniNativeWrapper` detects a missing export once
(`EntryPointNotFoundException`), caches that per process, and returns `ERROR_PROC_NOT_FOUND`
(127) for later calls without calling native code. Without `SNIGetCertValidationInfoWrapper`,
the certificate fields and the cipher suite remain `null`, and the certificate isn't read.
Without `SNIGetServerCertificateWrapper`, only the certificate is `null`.

**Deferred validation:** native SNI always defers server certificate validation until after
Schannel has the presented certificate. There is no opt-in or opt-out switch. Deferral
records the certificate, validation errors, and chain status in every validation mode, including
Schannel automatic validation (`Encrypt` without `HostNameInCertificate`), on both success
and failure. A certificate that fails the chain and doesn't match the host name reports
`HostNameMismatch | ChainError`, the same as Managed SNI. Deferral doesn't change whether a
certificate is accepted or rejected, or the resulting error codes. Fields are never derived
from HRESULTs or messages; a field whose availability flag isn't set stays `null`.

**SNI dependency:** this behavior requires a `sni.dll` built with the certificate capture
exports (`SNIGetCertValidationInfoWrapper` with the 24-byte structure and
`SNIGetServerCertificateWrapper`), deferred validation (SNI commit `b9d842c`), and the
host-name verdict fix (SNI commit `55d318d`). These are introduced by an upcoming native SNI
package (SNI PR 8573). The SNI 8.0.0 package that this branch references does not export them;
against it, connections open and fail as before and these properties are `null`. With it, or
with any older `sni.dll`, Native SNI reports no certificate details,
validation results, chain status or cipher suite; those properties remain `null`, as
described for older `sni.dll` versions above. This note does not name the package version
that will carry them.

## 5. Scope

The API reports negotiated encryption, TLS protocol, the server-selected cipher suite, the
server-presented leaf certificate, and certificate-validation results for successful and failed connection
attempts.

Intended coverage includes the supported .NET Framework and .NET targets, Managed and
Native SNI, and TCP and Named Pipes where SqlClient uses TLS.

## 6. Implementation plan

The feature was delivered as a stack of pull requests, all merged:

| Slice | Content | Pull request |
| --- | --- | --- |
| **A** | Public API surface only. Both getters return an empty snapshot. | [#4830](https://github.com/dotnet/SqlClient/pull/4830), [#5043](https://github.com/dotnet/SqlClient/pull/5043) |
| **B** | Capture the negotiated mode, TLS protocol and cipher suite, and attach the snapshot to `SqlException` when opening fails. | [#4831](https://github.com/dotnet/SqlClient/pull/4831) |
| **C** | Capture certificate details (presented certificate, validation errors, and chain status) in Managed SNI, on both successful and failed attempts. | [#4835](https://github.com/dotnet/SqlClient/pull/4835) |
| **D** | Native SNI interop for the certificate details and cipher suite, degrading gracefully with older `sni.dll` versions. | [#4836](https://github.com/dotnet/SqlClient/pull/4836) |

The remaining work for the feature is outside the driver: a native SNI package that exports the
new functions (see [SNI dependency](#native-sni-certificate-capture)). The user guidance and samples
describe the behavior with and without it.

# Issue report for dotnet/runtime

File at: https://github.com/dotnet/runtime/issues/new (Bug report template)
Suggested labels: `area-System.Net.Security`, `os-mac-os-x`

---

## Title

AccessViolationException (native SIGABRT) in SslStream TLS handshake on macOS 26.6.1 (Tahoe), .NET 9 and .NET 10, UseNetworkFramework does not help

## Description

On one user's Apple Silicon Mac running macOS 26.6.1, every TLS handshake made through
`SslStream`/`HttpClient` crashes the process with `System.AccessViolationException` thrown from
native code, which the runtime escalates to `abort()` (SIGABRT) because the exception surfaces on
a thread-pool thread. The crash reproduces with both the .NET 9 and .NET 10 runtimes, and on
.NET 10 it still occurs with `System.Net.Security.UseNetworkFramework=true` baked into
`runtimeconfig.json` (verified present in the published bundle; we could not verify from the
stack alone whether the Network.framework backend actually engaged, since the crashing frames
are in the shared managed layer).

The application is JitenMPV (https://github.com/Sirush/JitenMPV), an Avalonia desktop app
published as a self-contained single-file osx-arm64 binary, ad-hoc signed. The crash fires on
the first HTTPS request to our API. Interestingly the very first launch on the machine worked,
including successful API calls; every subsequent launch crashes on the first handshake.

TLS on the machine itself is healthy outside .NET: the system curl performs handshakes to the
same endpoints without issue, which is what we now use as a workaround.

## Reproduction Steps

We cannot reproduce locally (development is on Windows; the crash is from a user's machine).
Minimal code that crashes on the affected machine:

```csharp
using System.Net.Security;
using System.Net.Sockets;

using var tcp = new TcpClient();
await tcp.ConnectAsync("jiten.moe", 443);
await using var ssl = new SslStream(tcp.GetStream());
await ssl.AuthenticateAsClientAsync("jiten.moe");   // AV -> SIGABRT here
```

The same crash occurs through `HttpClient` (see stack traces below). The endpoint does not
matter as far as we can tell; the handshake never completes.

Publish settings of the crashing binary:

```xml
<TargetFramework>net10.0</TargetFramework>          <!-- also crashed on net9.0 -->
<PublishSingleFile>true</PublishSingleFile>
<SelfContained>true</SelfContained>
<IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>
<EnableCompressionInSingleFile>true</EnableCompressionInSingleFile>
<InvariantGlobalization>true</InvariantGlobalization>
<RuntimeHostConfigurationOption Include="System.Net.Security.UseNetworkFramework" Value="true" />
```

Published with `dotnet publish -c Release -r osx-arm64` (cross-compiled from a Windows and from
an ubuntu-24.04 CI host; both crash identically), then ad-hoc signed on the target machine with
`codesign --force --sign -`.

## Expected behavior

The handshake completes, or fails with a catchable `AuthenticationException`/`IOException`.

## Actual behavior

`System.AccessViolationException` from inside the handshake, escalating to `abort()`:

```
Exception Type:    EXC_CRASH (SIGABRT)
Termination Reason: Namespace SIGNAL, Code 6, Abort trap: 6
Application Specific Information: abort() called
Triggered by Thread: 23  .NET TP Worker
```

### Stack trace on .NET 10 (runtime 10.0.10, with UseNetworkFramework=true in runtimeconfig)

```
System.AccessViolationException: Attempted to read or write protected memory. This is often an indication that other memory is corrupt.
   at System.Net.Security.SslStream+<ForceAuthenticationAsync>d__159`1[[System.Net.AsyncReadWriteAdapter, System.Net.Security, Version=10.0.0.0]].MoveNext()
   at System.Runtime.CompilerServices.AsyncMethodBuilderCore.Start[...](<ForceAuthenticationAsync>d__159`1<System.Net.AsyncReadWriteAdapter> ByRef)
   at System.Runtime.CompilerServices.AsyncTaskMethodBuilder.Start[...](<ForceAuthenticationAsync>d__159`1<System.Net.AsyncReadWriteAdapter> ByRef)
   at System.Net.Security.SslStream.ForceAuthenticationAsync[[System.Net.AsyncReadWriteAdapter, System.Net.Security, Version=10.0.0.0]](Boolean, Byte[], System.Threading.CancellationToken)
   at System.Net.Http.ConnectHelper+<EstablishSslConnectionAsync>d__2.MoveNext()
   at System.Runtime.CompilerServices.AsyncMethodBuilderCore.Start[...](<EstablishSslConnectionAsync>d__2 ByRef)
   at System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder`1[[System.__Canon]].Start[...](<EstablishSslConnectionAsync>d__2 ByRef)
   at System.Net.Http.ConnectHelper.EstablishSslConnectionAsync(SslClientAuthenticationOptions, HttpRequestMessage, Boolean, Stream, CancellationToken)
   at System.Net.Http.HttpConnectionPool+<ConnectAsync>d__53.MoveNext()
   [async machinery frames elided - full log available]
   at System.Net.Sockets.SocketAsyncEventArgs+<<DnsConnectAsync>g__Core|113_0>d.MoveNext()
   at System.Net.Sockets.SocketAsyncContext+ConnectOperation.InvokeCallback(Boolean)
   at System.Net.Sockets.SocketAsyncEngine.System.Threading.IThreadPoolWorkItem.Execute()
   at System.Threading.ThreadPoolWorkQueue.Dispatch()
   at System.Threading.PortableThreadPool+WorkerThread.WorkerThreadStart()
```

Note: the AV is thrown at the synchronous start of `ForceAuthenticationAsync` (the state
machine's first `MoveNext` via `AsyncMethodBuilderCore.Start`), i.e. on the first native call of
the handshake.

### Stack trace on .NET 9 (runtime 9.0.x, SecureTransport backend)

```
System.AccessViolationException: Attempted to read or write protected memory. This is often an indication that other memory is corrupt.
   at System.Net.Http.ConnectHelper.EstablishSslConnectionAsync(SslClientAuthenticationOptions, HttpRequestMessage, Boolean, Stream, CancellationToken)
   at System.Net.Http.HttpConnectionPool+<ConnectAsync>d__51.MoveNext()
   [async machinery frames elided - full log available]
   at System.Net.Http.HttpConnectionPool+<ConnectToTcpHostAsync>d__52.MoveNext()
   at System.Net.Sockets.Socket+<<ConnectAsync>g__WaitForConnectWithCancellation|285_0>d.MoveNext()
   at System.Net.Sockets.SocketAsyncEventArgs+<<DnsConnectAsync>g__Core|113_0>d.MoveNext()
   at System.Net.Sockets.SocketAsyncContext+ConnectOperation.InvokeCallback(Boolean)
   at System.Net.Sockets.SocketAsyncEngine.System.Threading.IThreadPoolWorkItem.Execute()
   at System.Threading.ThreadPoolWorkQueue.Dispatch()
   at System.Threading.PortableThreadPool+WorkerThread.WorkerThreadStart()
```

### Crash report header (.ips available on request)

```
Process:             JitenMPV.App [1316]
Code Type:           ARM-64 (Native)
Parent Process:      mpv [1315]
Hardware Model:      MacBookPro18,3
OS Version:          macOS 26.6.1 (25G76)
System Integrity Protection: enabled
Triggered by Thread: 23  .NET TP Worker
Exception Type:      EXC_CRASH (SIGABRT)
Termination Reason:  Namespace SIGNAL, Code 6, Abort trap: 6
codeSigningID:       JitenMPV-55554944ff0ba651dc21346c9af676f33de7059b
codeSigningFlags:    570425857
codeSigningValidationCategory: 10
codeSigningTrustLevel: 4294967295
```

## Regression?

Unknown. We have no earlier data point from this machine on an older macOS, and only this one
machine is affected among our (small) macOS user base so far.

## Known Workarounds

Routing all HTTP through the system `/usr/bin/curl` in a child process works reliably on the
affected machine. In-process, we found no workaround: the exception is uncatchable
(`AccessViolationException` on a thread-pool thread), and switching TLS backends via
`System.Net.Security.UseNetworkFramework` did not stop the crash.

## Configuration

- .NET: crashes on both 9.0.x (shipped ~2026-08) and 10.0.10, self-contained single-file
- OS: macOS Tahoe 26.6.1 (build 25G76)
- Hardware: MacBookPro18,3 (Apple Silicon, arm64), binary is native arm64 (no Rosetta)
- App type: Avalonia desktop app, also crashes when spawned headless by mpv
- Signing: ad-hoc (`codesign --force --sign -` on the target machine); SIP enabled

## Other information

Environment peculiarities of the affected machine that may or may not be related:

- Gatekeeper on this machine refused to execute locally ad-hoc-signed binaries at all
  (`AppleSystemPolicy: Security policy would not allow process`, syspolicyd logged
  `Unable to get certificates array: (null)`) until the spawning application was granted the
  Privacy & Security > Developer Tools exemption. A control binary (`cp /bin/ls`, re-signed
  ad-hoc) executed fine, so policy enforcement on this machine appears at least partly atypical.
- The first-ever launch of the app completed TLS handshakes successfully; all later launches
  crash on the first handshake. Deleting the app's state did not restore the working behavior.
- No third-party endpoint security or VPN software was identified by the user, but
  `systemextensionsctl list` output has not been collected.

Full unhandled-exception logs for both runtime versions and the complete `.ips` crash report
are available; happy to attach them or run further diagnostics on the affected machine.

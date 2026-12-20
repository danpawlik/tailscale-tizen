# Tizen 6.5 / Tailscale app: LLM handoff

Paste this file into another LLM before asking it to change this repository.
It records the non-obvious constraints that made the difference between an
app that installed but never started and one that runs on the target TV.

## Target TV

- Samsung QE55Q67BAUXXH smart TV
- Tizen 6.5 (`platform_version:6.5`), ARMv7 (`cpu_arch:armv7`)
- Tizen .NET API Level 9 (TizenFX 9.0.0.16760)
- Developer Mode enabled; reachable with `sdb connect <TV_IP>`
- On this TV, the default test-signed TPK produced by `dotnet build` installs
  and launches. Samsung-issued, DUID-bound certificates may still be required
  on other TVs or for non-dev-mode installs.

## Architecture

- `Tailscale/` is a Tizen .NET NUI application.
- `Tailscale/lib/tailscaled` is a cross-compiled ARMv7 Go binary (gitignored;
  built by `make tailscaled`).
- The app copies `tailscaled` into its data directory, launches it with
  `--tun=userspace-networking --statedir=... --socket=... --state=...`, and
  talks to LocalAPI over the AF_UNIX socket.
- App diagnostics endpoint: `http://<TV_IP>:8081/` serves buffered app and
  `tailscaled` log lines. The TV's `sdb` shell is heavily whitelisted and
  `sdb pull` is blocked, so port 8081 is the practical log readback path.

## Build, install, verify

From the repository root:

```sh
make build
# -> Tailscale/bin/Debug/tizen90/com.tailscale.tailscale-0.1.0.tpk

sdb connect <TV_IP>
sdb install Tailscale/bin/Debug/tizen90/com.tailscale.tailscale-0.1.0.tpk
sdb shell 0 execute com.tailscale.tailscale
curl http://<TV_IP>:8081/
```

On this workstation, the .NET SDK with the Tizen workload is
`/home/dpawlik/.dotnet-local/dotnet` and `sdb` is in `~/.local/bin`.
`make pack` expects Samsung certificates and Tizen Studio's `tz` CLI; that
path was not verified here.

## Hard constraints (do not regress)

1. Keep `Tailscale/Tailscale.csproj` on `Tizen.NET.Sdk/1.1.9` with
   `TargetFramework=tizen90`, `TizenNetPackageVersion=9.0.0.16760`, and
   `LangVersion=latest`. A `net6.0-tizen8.0` / `Microsoft.NET.Sdk` build
   produces a .NET 6 app that exits before managed startup on Tizen 6.5.
2. Keep `Tailscale/tizen-manifest.xml` at manifest `api-version="6.5"` and
   `ui-application api-version="9"`.
3. The TV runtime is older than .NET 6:
   - no `SocketsHttpHandler.ConnectCallback`
   - no `Task.WaitAsync` or `CancellationToken` overloads on
     `HttpContent.ReadAsStringAsync` / `ReadAsStreamAsync`
   - no `System.Text.Json.Nodes` (`JsonNode`, `JsonObject`, `JsonArray`)
   - `HttpRequestException` is not in the API 9 reference assemblies
   Use `JsonDocument` / `JsonElement` and the raw AF_UNIX client already in
   `Tailscale/LocalApi.cs`.
4. Do **not** add a `System.Text.Json` NuGet package or bundle a newer
   `System.Text.Json.dll`. The TV resolves its inbox assembly and throws a
   `FileLoadException` version mismatch when an app-local v8 assembly is
   bundled.
5. `LocalApi.cs` is a minimal HTTP/1.1 client over `AF_UNIX`. It must keep
   handling both `Content-Length` and `Transfer-Encoding: chunked`, including
   the streaming `watch-ipn-bus` NDJSON response.
6. `BackendMain` retries `_api.Start()` on `SocketException` while
   `tailscaled` creates its Unix socket. Do not remove that startup race
   handling.
7. The build output path is `Tailscale/bin/Debug/tizen90/`; the `Makefile`'s
   `TPK_BUILT` matches it.

## Verified state

- `make build` succeeds with 0 warnings and 0 errors.
- The TPK installs and launches; diagnostics show `tailscaled` running,
  LocalAPI `POST /start` accepted, `watch-ipn-bus` open, and state
  `NeedsLogin`.
- `LocalApi` was exercised against a mock Unix-socket HTTP server for
  GET/POST/PATCH, `Content-Length`, chunked transfer, and watch lines.
- Full in-app UI login/QR button flow and `make pack` with Samsung
  certificates have not been verified on the TV.
- On this workstation, cross-compiling the pinned `tailscale.com v1.98.0`
  binary with host Go 1.27.5 required `GOEXPERIMENT=nojsonv2`. If you rebuild
  `tailscaled` here and hit a JSON build error, set that environment variable.

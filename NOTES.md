A Tailscale exit-node app for Samsung Tizen TVs.

## Layout

`Tailscale/` is the Tizen .NET (NUI) app. `tailscaled` (Go, ARMv7
static) ships in `lib/` and runs as a subprocess. The .NET side
speaks LocalAPI over a Unix socket and renders the UI.

## Building

The reference TV is a Samsung QE55Q67BAUXXH running Tizen 6.5 / ARMv7
(`platform_version:6.5`, `cpu_arch:armv7` per `sdb capability`). The app builds against
Tizen 6.5 / API Level 9 (`tizen90` with `Tizen.NET.Sdk/1.1.9` and
Tizen.NET 9.0.0.16760) — not `net6.0-tizen8.0`. That runtime lacks
`SocketsHttpHandler.ConnectCallback`, `Task.WaitAsync`, and
`System.Text.Json.Nodes`, so `LocalApi` uses a small HTTP/1.1 client
over the AF_UNIX socket and `Program` parses JSON with `JsonDocument`.
Do not bundle a newer `System.Text.Json` package; the TV resolves its
own assembly.

Cross-compile `tailscaled` at the version pinned in `go.mod`:

    CGO_ENABLED=0 GOOS=linux GOARCH=arm GOARM=7 \
      go build -trimpath -ldflags="-s -w" \
      -o Tailscale/lib/tailscaled tailscale.com/cmd/tailscaled

Build the .NET app (requires the Samsung Tizen .NET workload -- see
https://github.com/Samsung/Tizen.NET/wiki/Installing-Tizen-.NET-Workload):

    cd Tailscale && dotnet build

The default TPK at `Tailscale/bin/Debug/tizen90/com.tailscale.tailscale-0.1.0.tpk`
installed and launched on a TV with Developer Mode enabled. For TVs that
require the Samsung-issued, DUID-bound certs, sign with `make pack` or:

    tz pack -b Tailscale/bin/Debug/tizen90/com.tailscale.tailscale-0.1.0.tpk \
            -t tpk -s tailscale-tv -o Tailscale.signed.tpk
    tz install -p Tailscale.signed.tpk -e <serial>
    tz run -p com.tailscale.tailscale -e <serial>

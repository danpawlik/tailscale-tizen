// LocalApi: a thin C# client for tailscaled's LocalAPI.
//
// The LocalAPI speaks HTTP over a Unix domain socket. Tizen 6.5 ships an
// older .NET runtime without SocketsHttpHandler.ConnectCallback, so we write
// the small slice of HTTP/1.1 we need over the AF_UNIX socket directly.
// Requests carry the Sec-Tailscale: localapi CSRF header tailscaled requires.
//
// We expose just the slice we need for the login flow:
//   - Status (one-shot ipnstate.Status JSON)
//   - EditPrefs / Start to bring the engine up
//   - StartLoginInteractive to trigger an auth URL
//   - WatchIPNBus, the streaming ipn.Notify long-poll
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tailscale
{
    sealed class LocalApi : IDisposable
    {
        private readonly string _socketPath;

        public LocalApi(string socketPath)
        {
            _socketPath = socketPath;
        }

        public Task<string> Status(CancellationToken ct = default) =>
            RequestAsync("GET", "/localapi/v0/status", null, "status", ct);

        // Start sends a minimal IPN start request which causes tailscaled to
        // honor any previously-saved prefs. With a fresh state it will move
        // straight to NeedsLogin.
        public Task Start(CancellationToken ct = default) =>
            RequestAsync("POST", "/localapi/v0/start", "{}", "start", ct);

        // EditPrefs patches a subset of ipn.Prefs; "ControlURL", "Hostname",
        // "WantRunning", "AdvertiseRoutes", "AdvertiseTags" etc, with each
        // mutated key flagged in the *Set fields.
        public Task EditPrefs(string maskedPrefsJson, CancellationToken ct = default) =>
            RequestAsync("PATCH", "/localapi/v0/prefs", maskedPrefsJson, "editprefs", ct);

        public Task StartLoginInteractive(CancellationToken ct = default) =>
            RequestAsync("POST", "/localapi/v0/login-interactive", "", "login-interactive", ct);

        public Task Logout(CancellationToken ct = default) =>
            RequestAsync("POST", "/localapi/v0/logout", "", "logout", ct);

        // WatchIPNBus opens the ipn-bus long-poll and yields each ipn.Notify
        // JSON object as it arrives. The stream stays open until the caller
        // cancels.
        //
        // The mask is the OR of the desired NotifyWatchOpt bits; 7 (== state +
        // netmap + prefs) is the set the LocalClient defaults to.
        public async IAsyncEnumerable<string> WatchIPNBus(int mask = 7, [EnumeratorCancellation] CancellationToken ct = default)
        {
            using var conn = await SendAsync("GET", "/localapi/v0/watch-ipn-bus?mask=" + mask, null, ct).ConfigureAwait(false);
            if (conn.StatusCode < 200 || conn.StatusCode >= 300)
            {
                string body = await conn.ReadBodyStringAsync().ConfigureAwait(false);
                throw new Exception("watch-ipn-bus " + conn.StatusCode + ": " + body);
            }
            // tailscaled writes one JSON object per line ("ndjson").
            while (!ct.IsCancellationRequested)
            {
                string line = await conn.ReadBodyLineAsync().ConfigureAwait(false);
                if (line == null) yield break;
                if (line.Length != 0) yield return line;
            }
        }

        private async Task<string> RequestAsync(string method, string path, string body, string op, CancellationToken ct)
        {
            using var conn = await SendAsync(method, path, body, ct).ConfigureAwait(false);
            string response = await conn.ReadBodyStringAsync().ConfigureAwait(false);
            if (conn.StatusCode < 200 || conn.StatusCode >= 300)
                throw new Exception(op + " " + conn.StatusCode + ": " + response);
            return response;
        }

        private async Task<HttpConnection> SendAsync(string method, string path, string body, CancellationToken ct)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            HttpConnection conn = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                socket.Connect(new UnixDomainSocketEndPoint(_socketPath));
                conn = new HttpConnection(socket);
                byte[] bodyBytes = body == null ? null : Encoding.UTF8.GetBytes(body);
                var head = new StringBuilder();
                head.Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\n");
                head.Append("Host: local-tailscaled.sock\r\n");
                head.Append("Sec-Tailscale: localapi\r\n");
                head.Append("Connection: close\r\n");
                head.Append("Content-Length: ").Append(bodyBytes?.Length ?? 0).Append("\r\n");
                if (bodyBytes != null) head.Append("Content-Type: application/json\r\n");
                head.Append("\r\n");
                await conn.WriteRequestAsync(Encoding.ASCII.GetBytes(head.ToString()), bodyBytes, ct).ConfigureAwait(false);
                await conn.ReadResponseHeadAsync().ConfigureAwait(false);
                return conn;
            }
            catch
            {
                if (conn != null) conn.Dispose(); else socket.Dispose();
                throw;
            }
        }

        public void Dispose() { }

        // Minimal HTTP/1.1 response reader over a NetworkStream. Supports
        // Content-Length, chunked transfer encoding, and read-until-close.
        private sealed class HttpConnection : IDisposable
        {
            private readonly Socket _socket;
            private readonly NetworkStream _stream;
            private readonly byte[] _buf = new byte[8192];
            private int _pos;
            private int _len;
            private long _contentRemaining = -1;
            private bool _chunked;
            private long _chunkRemaining;
            private bool _needChunkCrlf;
            private bool _done;

            public int StatusCode { get; private set; }

            public HttpConnection(Socket socket)
            {
                _socket = socket;
                _stream = new NetworkStream(socket, ownsSocket: false);
            }

            public async Task WriteRequestAsync(byte[] head, byte[] body, CancellationToken ct)
            {
                await _stream.WriteAsync(head, 0, head.Length, ct).ConfigureAwait(false);
                if (body != null && body.Length > 0)
                    await _stream.WriteAsync(body, 0, body.Length, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }

            public async Task ReadResponseHeadAsync()
            {
                string statusLine = await ReadHeaderLineAsync().ConfigureAwait(false);
                string[] parts = statusLine.Split(' ');
                if (parts.Length < 2 || !int.TryParse(parts[1], out int code))
                    throw new IOException("bad LocalAPI status line: " + statusLine);
                StatusCode = code;
                while (true)
                {
                    string line = await ReadHeaderLineAsync().ConfigureAwait(false);
                    if (line.Length == 0) break;
                    int colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    string name = line.Substring(0, colon).Trim();
                    string value = line.Substring(colon + 1).Trim();
                    if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                        value.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _chunked = true;
                    }
                    else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        if (long.TryParse(value, out long length)) _contentRemaining = length;
                    }
                }
                if (_chunked) _contentRemaining = -1;
            }

            public async Task<string> ReadBodyStringAsync()
            {
                using var ms = new MemoryStream();
                var tmp = new byte[4096];
                int n;
                while ((n = await ReadBodyAsync(tmp, 0, tmp.Length).ConfigureAwait(false)) > 0)
                    ms.Write(tmp, 0, n);
                return Encoding.UTF8.GetString(ms.ToArray());
            }

            public async Task<string> ReadBodyLineAsync()
            {
                using var ms = new MemoryStream();
                var one = new byte[1];
                while (true)
                {
                    int n = await ReadBodyAsync(one, 0, 1).ConfigureAwait(false);
                    if (n <= 0)
                        return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray());
                    byte b = one[0];
                    if (b == '\n') return Encoding.UTF8.GetString(ms.ToArray());
                    if (b != '\r') ms.WriteByte(b);
                }
            }

            private async Task<string> ReadHeaderLineAsync()
            {
                var bytes = new MemoryStream();
                var one = new byte[1];
                while (true)
                {
                    int n = await _stream.ReadAsync(one, 0, 1).ConfigureAwait(false);
                    if (n <= 0) throw new IOException("unexpected EOF reading LocalAPI response");
                    if (one[0] == '\n')
                    {
                        byte[] line = bytes.ToArray();
                        int len = line.Length > 0 && line[line.Length - 1] == '\r' ? line.Length - 1 : line.Length;
                        return Encoding.ASCII.GetString(line, 0, len);
                    }
                    bytes.WriteByte(one[0]);
                    if (bytes.Length > 65536) throw new IOException("LocalAPI header too large");
                }
            }

            private async Task<bool> FillAsync()
            {
                if (_pos < _len) return true;
                _pos = 0;
                _len = await _stream.ReadAsync(_buf, 0, _buf.Length).ConfigureAwait(false);
                return _len > 0;
            }

            private async Task<int> ReadByteAsync()
            {
                if (!await FillAsync().ConfigureAwait(false)) return -1;
                return _buf[_pos++];
            }

            private async Task<string> ReadBodyLineFromBufferAsync()
            {
                var ms = new MemoryStream();
                while (true)
                {
                    int b = await ReadByteAsync().ConfigureAwait(false);
                    if (b < 0) break;
                    if (b == '\n') break;
                    if (b != '\r') ms.WriteByte((byte)b);
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }

            public async Task<int> ReadBodyAsync(byte[] dst, int offset, int count)
            {
                if (_done || count <= 0) return 0;
                if (!_chunked)
                {
                    if (_contentRemaining == 0) { _done = true; return 0; }
                    int n = await ReadRawAsync(dst, offset, count).ConfigureAwait(false);
                    if (n == 0) _done = true;
                    return n;
                }
                while (true)
                {
                    if (_chunkRemaining > 0)
                    {
                        int take = (int)Math.Min(count, _chunkRemaining);
                        int n = await ReadRawAsync(dst, offset, take).ConfigureAwait(false);
                        if (n == 0) { _done = true; return 0; }
                        _chunkRemaining -= n;
                        return n;
                    }
                    if (_needChunkCrlf)
                    {
                        int cr = await ReadByteAsync().ConfigureAwait(false);
                        int lf = await ReadByteAsync().ConfigureAwait(false);
                        if (cr < 0 || lf < 0) { _done = true; return 0; }
                        _needChunkCrlf = false;
                    }
                    string sizeLine = await ReadBodyLineFromBufferAsync().ConfigureAwait(false);
                    if (sizeLine.Length == 0) continue;
                    int semi = sizeLine.IndexOf(';');
                    if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                    long size = Convert.ToInt64(sizeLine.Trim(), 16);
                    if (size == 0)
                    {
                        while ((await ReadBodyLineFromBufferAsync().ConfigureAwait(false)).Length != 0) { }
                        _done = true;
                        return 0;
                    }
                    _chunkRemaining = size;
                    _needChunkCrlf = true;
                }
            }

            private async Task<int> ReadRawAsync(byte[] dst, int offset, int count)
            {
                if (!await FillAsync().ConfigureAwait(false)) return 0;
                int avail = _len - _pos;
                int take = Math.Min(count, avail);
                if (_contentRemaining >= 0) take = (int)Math.Min(take, _contentRemaining);
                Buffer.BlockCopy(_buf, _pos, dst, offset, take);
                _pos += take;
                if (_contentRemaining >= 0) _contentRemaining -= take;
                return take;
            }

            public void Dispose()
            {
                _stream.Dispose();
                _socket.Dispose();
            }
        }
    }
}

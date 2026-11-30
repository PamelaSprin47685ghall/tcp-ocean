#!/usr/bin/env python3
"""Minimal SOCKS5 CONNECT-only server for TBTun WAN test harness.

Purpose
-------
Runs on the HND0 side as the ``--target`` of a tbtun test server instance.
Because tbtun carries opaque TCP byte streams end to end, pointing the
server target at this SOCKS5 listener turns the tbtun client ``--listen``
entry into a working SOCKS5 proxy endpoint: a SOCKS5 greeting written to
the client listen socket is transported through the tunnel and answered
here. This is the only clean way to plug a tbtun tunnel into
``wan_compare.py``'s proxy-node model (``{"type":"socks5", ...}``)
without changing any tbtun code.

Properties
----------
- CONNECT command only. BIND and UDP ASSOCIATE are refused with
  rep=0x07 (command not supported).
- No authentication (method 0x00). Intended for loopback binding on a
  controlled host; never bind it to a public interface.
- Concurrent connections via asyncio; each connection is independent.
- Half-close correct: EOF in one direction is propagated with
  write_eof() so the other direction can drain (required for correct
  HTTPS measurement semantics through the tunnel).
- IPv4, IPv6, and domain-name address types. Domain names are resolved
  locally on this host.
- Bounded: --max-connections refuses new clients with rep=0x01 once the
  cap is reached, so a runaway test cannot exhaust the host.

Usage
-----
    python3 socks5_micro.py --bind 127.0.0.1 --port 18081

Options:
    --bind              listen address (default 127.0.0.1; do NOT use a
                        public address, there is no authentication)
    --port              listen port (default 18081)
    --max-connections   concurrent client cap (default 64)
    --connect-timeout   upstream connect timeout seconds (default 10)
    --idle-timeout      close a proxied connection after this many
                        seconds with no bytes in either direction
                        (default 300)

Startup prints one line: ``READY host port`` on stdout, flush-forced, so
a supervising harness can wait for readiness.

Verification
------------
    python3 -m py_compile socks5_micro.py
    python3 socks5_micro.py --bind 127.0.0.1 --port 18081 &
    curl -x socks5h://127.0.0.1:18081 https://example.com/ -o /dev/null -w '%{http_code}\n'
    # expect 200; socks5h forces remote resolution, exercising ATYP=0x03
    curl -x socks5://127.0.0.1:18081 https://1.1.1.1/ -o /dev/null -skw '%{http_code}\n'
    # exercises ATYP=0x01 literal IPv4

Protocol reference: RFC 1928. Only the CONNECT subset is implemented.
"""

import argparse
import asyncio
import json
import sys

SOCKS_VERSION = 0x05
CMD_CONNECT = 0x01
ATYP_IPV4 = 0x01
ATYP_DOMAIN = 0x03
ATYP_IPV6 = 0x04

REP_SUCCESS = 0x00
REP_GENERAL_FAILURE = 0x01
REP_COMMAND_NOT_SUPPORTED = 0x07
REP_ATYP_NOT_SUPPORTED = 0x08


async def _read_exact(reader: asyncio.StreamReader, n: int) -> bytes:
    data = await reader.readexactly(n)
    return data


async def _negotiate(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> bool:
    """Consume the greeting and answer no-auth. Returns False on bad input."""
    try:
        head = await _read_exact(reader, 2)
    except (asyncio.IncompleteReadError, ConnectionError, OSError):
        return False
    if head[0] != SOCKS_VERSION:
        return False
    nmethods = head[1]
    if nmethods == 0:
        return False
    try:
        methods = await _read_exact(reader, nmethods)
    except (asyncio.IncompleteReadError, ConnectionError, OSError):
        return False
    if 0x00 not in methods:
        # No acceptable methods: per RFC the server MUST reply 0xFF and close.
        try:
            writer.write(bytes([SOCKS_VERSION, 0xFF]))
            await writer.drain()
        except (ConnectionError, OSError):
            pass
        return False
    try:
        writer.write(bytes([SOCKS_VERSION, 0x00]))
        await writer.drain()
    except (ConnectionError, OSError):
        return False
    return True


async def _read_request(reader: asyncio.StreamReader):
    """Parse a CONNECT request. Returns (atyp, host_bytes_or_str, port) or raises."""
    head = await _read_exact(reader, 4)
    if head[0] != SOCKS_VERSION:
        raise ValueError("bad version in request")
    cmd = head[1]
    if cmd != CMD_CONNECT:
        raise NotImplementedError("command not supported")
    atyp = head[3]
    if atyp == ATYP_IPV4:
        raw = await _read_exact(reader, 4)
        host = ".".join(str(b) for b in raw)
    elif atyp == ATYP_IPV6:
        raw = await _read_exact(reader, 16)
        import ipaddress
        host = str(ipaddress.IPv6Address(raw))
    elif atyp == ATYP_DOMAIN:
        ln = (await _read_exact(reader, 1))[0]
        raw = await _read_exact(reader, ln)
        host = raw.decode("idna", errors="strict")
    else:
        raise TypeError("address type not supported")
    port = int.from_bytes(await _read_exact(reader, 2), "big")
    if port == 0:
        raise ValueError("port zero")
    return atyp, host, port


async def _reply(writer: asyncio.StreamWriter, rep: int) -> None:
    writer.write(bytes([SOCKS_VERSION, rep, 0x00, ATYP_IPV4, 0, 0, 0, 0, 0, 0]))
    await writer.drain()


async def _pipe(reader: asyncio.StreamReader, writer: asyncio.StreamWriter, idle_timeout: float) -> None:
    """One-direction byte forwarding with EOF propagation via write_eof."""
    while True:
        try:
            data = await asyncio.wait_for(reader.read(65536), timeout=idle_timeout)
        except asyncio.TimeoutError:
            return
        except (ConnectionError, OSError):
            return
        if not data:
            break
        try:
            writer.write(data)
            await writer.drain()
        except (ConnectionError, OSError):
            return
    # EOF from the read side: half-close the write side so the peer sees
    # a proper FIN while the reverse direction keeps flowing.
    try:
        if writer.can_write_eof():
            writer.write_eof()
            await writer.drain()
    except (ConnectionError, OSError):
        pass


async def _handle(client_reader: asyncio.StreamReader, client_writer: asyncio.StreamWriter,
                  connect_timeout: float, idle_timeout: float) -> None:
    upstream_writer = None
    try:
        if not await _negotiate(client_reader, client_writer):
            return
        try:
            _atyp, host, port = await _read_request(client_reader)
        except NotImplementedError:
            await _reply(client_writer, REP_COMMAND_NOT_SUPPORTED)
            return
        except TypeError:
            await _reply(client_writer, REP_ATYP_NOT_SUPPORTED)
            return
        except (ValueError, asyncio.IncompleteReadError, UnicodeError):
            await _reply(client_writer, REP_GENERAL_FAILURE)
            return
        try:
            _ureader, uwriter = await asyncio.wait_for(
                asyncio.open_connection(host, port), timeout=connect_timeout)
            upstream_writer = uwriter
        except (ConnectionError, OSError, asyncio.TimeoutError):
            await _reply(client_writer, REP_GENERAL_FAILURE)
            return
        upstream_reader = _ureader
        await _reply(client_writer, REP_SUCCESS)
        # Relay both directions; a pipe finishing only means its direction
        # ended (EOF propagated), not that the connection must die. When both
        # are done, or idle timeout fires inside either pipe, we close.
        await asyncio.gather(
            _pipe(client_reader, upstream_writer, idle_timeout),
            _pipe(upstream_reader, client_writer, idle_timeout),
        )
    except (ConnectionError, OSError, asyncio.IncompleteReadError):
        pass
    finally:
        for w in (client_writer, upstream_writer):
            if w is not None:
                try:
                    w.close()
                except (ConnectionError, OSError):
                    pass


def main() -> int:
    ap = argparse.ArgumentParser(description="minimal SOCKS5 CONNECT-only server")
    ap.add_argument("--bind", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=18081)
    ap.add_argument("--max-connections", type=int, default=64)
    ap.add_argument("--connect-timeout", type=float, default=10.0)
    ap.add_argument("--idle-timeout", type=float, default=300.0)
    args = ap.parse_args()

    if args.bind not in ("127.0.0.1", "::1", "localhost"):
        print(json.dumps({"warning": "no-auth SOCKS5 on non-loopback bind is unsafe",
                          "bind": args.bind}), file=sys.stderr, flush=True)

    active = {"n": 0}

    async def on_client(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        if active["n"] >= args.max_connections:
            try:
                writer.write(bytes([SOCKS_VERSION, 0xFF]))
                await writer.drain()
            except (ConnectionError, OSError):
                pass
            try:
                writer.close()
            except (ConnectionError, OSError):
                pass
            return
        active["n"] += 1
        try:
            await _handle(reader, writer, args.connect_timeout, args.idle_timeout)
        finally:
            active["n"] -= 1

    async def serve() -> None:
        server = await asyncio.start_server(on_client, args.bind, args.port)
        bound = server.sockets[0].getsockname()
        print(f"READY {bound[0]} {bound[1]}", flush=True)
        async with server:
            await server.serve_forever()

    try:
        asyncio.run(serve())
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())

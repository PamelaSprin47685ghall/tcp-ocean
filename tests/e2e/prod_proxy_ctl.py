#!/usr/bin/env python3
"""Narrow client for the mihomo (Clash Meta) external-controller API.

Boundaries this module enforces:

* The endpoint must be a loopback literal.  Without ``allow_remote`` a
  literal name or IP is required: no DNS lookup happens, so a hostile
  resolver cannot redirect the call.  ``allow_remote=True`` is an explicit
  escape hatch and gives up that guarantee: the host string reaches the
  resolver as written.
* Every mutation needs ``--apply``, and it is a TOP-LEVEL option: it must come
  before the subcommand (``--apply set-selector WORLD MANUAL``, never
  ``set-selector WORLD MANUAL --apply``, which argparse rejects with exit 2).
  Without it the request that would be sent is printed and nothing is opened.
* The secret is read from a file, sent as a bearer token, and never printed.
* Proxy environment variables are ignored.  A stray ``http_proxy`` would
  otherwise route a loopback API call through a third party and hand it the
  secret.

Importable API (stable; prod_compare.py depends on these exact names):

    check_ext_ctl(ext_ctl, allow_remote=False) -> str
    api_get(ext_ctl, secret, path, *, allow_remote=False, timeout=5.0) -> dict
    api_put(ext_ctl, secret, path, body, *, ...) -> dict
    api_patch(ext_ctl, secret, path, body, *, ...) -> dict
    get_proxy(ext_ctl, secret, name, *, ...) -> dict
    set_selector(ext_ctl, secret, group, name, *, ...) -> dict
    set_mode(ext_ctl, secret, mode, *, ...) -> dict
    connections(ext_ctl, secret, *, ...) -> dict
    chains_of(payload) -> list[list[str]]
    chain_contains(payload, node) -> bool
    assert_chain(ext_ctl, secret, node, *, ...) -> tuple[bool, list[list[str]]]
"""

import argparse
import ipaddress
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

EXIT_OK = 0
EXIT_UNSAFE = 2
EXIT_CHAIN_MISSING = 3
EXIT_API_ERROR = 4

LOOPBACK_NAMES = frozenset(("localhost",))

# No proxy handler: a loopback API call must never follow http_proxy.
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


class UnsafeEndpoint(ValueError):
    """The external-controller endpoint is not loopback and not allowed."""


class ApiError(RuntimeError):
    """The API refused the request or returned something unusable."""


def _split_endpoint(ext_ctl):
    """Split 'host:port' or '[v6]:port' into (host, port).  Never resolves."""
    raw = (ext_ctl or "").strip()
    if not raw:
        raise UnsafeEndpoint("empty external-controller")
    if raw.startswith("["):
        end = raw.find("]")
        if end < 0:
            raise UnsafeEndpoint(f"unterminated IPv6 literal: {raw!r}")
        host, rest = raw[1:end], raw[end + 1:]
        if not rest.startswith(":"):
            raise UnsafeEndpoint(f"missing port in {raw!r}")
        port_text = rest[1:]
    else:
        host, separator, port_text = raw.rpartition(":")
        if not separator or not host:
            raise UnsafeEndpoint(f"expected host:port, got {raw!r}")
        if ":" in host:
            raise UnsafeEndpoint(f"bare IPv6 must be bracketed: {raw!r}")
    if not port_text.isdigit() or not 1 <= int(port_text) <= 65535:
        raise UnsafeEndpoint(f"bad port in {raw!r}")
    return host, int(port_text)


def _is_loopback(host):
    if host in LOOPBACK_NAMES:
        return True
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        return False


def check_ext_ctl(ext_ctl, allow_remote=False):
    """Return the endpoint as a URL authority, or raise UnsafeEndpoint."""
    host, port = _split_endpoint(ext_ctl)
    if not allow_remote and not _is_loopback(host):
        raise UnsafeEndpoint(
            f"refusing non-loopback external-controller {host!r}; "
            "pass --allow-remote to override")
    return f"[{host}]:{port}" if ":" in host else f"{host}:{port}"


def read_secret(path):
    """Read the API secret and refuse a file that others can read."""
    info = os.stat(path)
    if info.st_mode & 0o077:
        raise PermissionError(
            f"secret file {path} is accessible to group/other "
            f"(mode {oct(info.st_mode & 0o777)}); chmod 600 it")
    return Path(path).read_text(encoding="utf-8").strip()


def _request(ext_ctl, secret, method, path, body=None, *, allow_remote=False,
             timeout=5.0):
    authority = check_ext_ctl(ext_ctl, allow_remote)
    data = None if body is None else json.dumps(body).encode("utf-8")
    request = urllib.request.Request(
        f"http://{authority}{path}", data=data, method=method)
    if secret:
        request.add_header("Authorization", f"Bearer {secret}")
    if data is not None:
        request.add_header("Content-Type", "application/json")
    try:
        with OPENER.open(request, timeout=timeout) as response:
            payload = response.read()
    except urllib.error.HTTPError as error:
        detail = error.read().decode("utf-8", "replace")[:200]
        raise ApiError(f"{method} {path} -> HTTP {error.code}: {detail}") from None
    except urllib.error.URLError as error:
        raise ApiError(f"{method} {path} -> {error.reason}") from None
    if not payload:
        return {}
    try:
        return json.loads(payload)
    except json.JSONDecodeError as error:
        raise ApiError(f"{method} {path} -> invalid JSON: {error}") from None


def api_get(ext_ctl, secret, path, *, allow_remote=False, timeout=5.0):
    return _request(ext_ctl, secret, "GET", path, None,
                    allow_remote=allow_remote, timeout=timeout)


def api_put(ext_ctl, secret, path, body, *, allow_remote=False, timeout=5.0):
    return _request(ext_ctl, secret, "PUT", path, body,
                    allow_remote=allow_remote, timeout=timeout)


def api_patch(ext_ctl, secret, path, body, *, allow_remote=False, timeout=5.0):
    return _request(ext_ctl, secret, "PATCH", path, body,
                    allow_remote=allow_remote, timeout=timeout)


def _quote(name):
    return urllib.parse.quote(name, safe="")


def proxy_path(name):
    return "/proxies/" + _quote(name)


def get_proxy(ext_ctl, secret, name, *, allow_remote=False, timeout=5.0):
    return api_get(ext_ctl, secret, proxy_path(name),
                   allow_remote=allow_remote, timeout=timeout)


def set_selector(ext_ctl, secret, group, name, *, allow_remote=False, timeout=5.0):
    return api_put(ext_ctl, secret, proxy_path(group), {"name": name},
                   allow_remote=allow_remote, timeout=timeout)


def set_mode(ext_ctl, secret, mode, *, allow_remote=False, timeout=5.0):
    return api_patch(ext_ctl, secret, "/configs", {"mode": mode},
                     allow_remote=allow_remote, timeout=timeout)


def connections(ext_ctl, secret, *, allow_remote=False, timeout=5.0):
    return api_get(ext_ctl, secret, "/connections",
                   allow_remote=allow_remote, timeout=timeout)


def chains_of(payload):
    """Return one chain (list of proxy names) per active connection."""
    rows = (payload or {}).get("connections") or []
    return [list(row.get("chains") or []) for row in rows
            if isinstance(row, dict)]


def chain_contains(payload, node):
    return any(node in chain for chain in chains_of(payload))


def assert_chain(ext_ctl, secret, node, *, allow_remote=False, timeout=5.0):
    """Return (found, chains).  found is False when nothing carries the node."""
    payload = connections(ext_ctl, secret,
                          allow_remote=allow_remote, timeout=timeout)
    return chain_contains(payload, node), chains_of(payload)


def _emit(value):
    print(json.dumps(value, ensure_ascii=False, indent=2, sort_keys=True))


def _dry_run(method, path, body):
    _emit({"dry_run": True, "method": method, "path": path, "body": body})
    return EXIT_OK


def main(argv=None):
    parser = argparse.ArgumentParser(
        description="Query or change mihomo through its external-controller.")
    parser.add_argument("--ext-ctl", required=True,
                        help="external-controller as host:port or [ipv6]:port")
    parser.add_argument("--secret-file",
                        help="file holding the API secret (must not be group/other readable)")
    parser.add_argument("--apply", action="store_true",
                        help="perform the mutation; without it print the request only")
    parser.add_argument("--allow-remote", action="store_true",
                        help="allow a non-loopback endpoint (unsafe)")
    subparsers = parser.add_subparsers(dest="op", required=True)
    subparsers.add_parser("get-proxy", help="print one proxy or group").add_argument("name")
    selector = subparsers.add_parser("set-selector", help="select a member of a group")
    selector.add_argument("group")
    selector.add_argument("name")
    mode = subparsers.add_parser("set-mode", help="set the routing mode")
    mode.add_argument("mode", choices=("rule", "global", "direct"))
    subparsers.add_parser("connections", help="print active connections and chains")
    subparsers.add_parser("assert-chain",
                          help="exit 3 unless an active chain contains the node").add_argument("node")
    args = parser.parse_args(argv)

    options = {"allow_remote": args.allow_remote}
    try:
        check_ext_ctl(args.ext_ctl, args.allow_remote)
        secret = read_secret(args.secret_file) if args.secret_file else ""
        if args.op == "get-proxy":
            result = get_proxy(args.ext_ctl, secret, args.name, **options)
        elif args.op == "set-selector":
            if not args.apply:
                return _dry_run("PUT", proxy_path(args.group), {"name": args.name})
            result = set_selector(args.ext_ctl, secret, args.group, args.name, **options)
        elif args.op == "set-mode":
            if not args.apply:
                return _dry_run("PATCH", "/configs", {"mode": args.mode})
            result = set_mode(args.ext_ctl, secret, args.mode, **options)
        elif args.op == "connections":
            result = connections(args.ext_ctl, secret, **options)
        else:
            found, chains = assert_chain(args.ext_ctl, secret, args.node, **options)
            _emit({"node": args.node, "found": found, "chains": chains})
            return EXIT_OK if found else EXIT_CHAIN_MISSING
    except (UnsafeEndpoint, OSError) as error:
        print(f"error: {error}", file=sys.stderr)
        return EXIT_UNSAFE
    except ApiError as error:
        print(f"error: {error}", file=sys.stderr)
        return EXIT_API_ERROR
    _emit(result)
    return EXIT_OK


if __name__ == "__main__":
    sys.exit(main())

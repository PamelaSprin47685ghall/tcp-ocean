#!/usr/bin/env python3
"""Tests for prod_proxy_ctl: loopback boundary, secret hygiene, dry-run safety.

Every case runs against a fake external-controller on an ephemeral loopback
port.  No external network, no mihomo process, no sleeps.
"""

import contextlib
import importlib.util
import io
import json
import os
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest import mock
from urllib.parse import unquote, urlsplit

spec = importlib.util.spec_from_file_location(
    'prod_proxy_ctl', Path(__file__).with_name('prod_proxy_ctl.py'))
pc = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pc)

SECRET = 'b7f1c9d2-4a55-4f0e-9d31-testsecret'


class FakeMihomo:
    """State of a stand-in external-controller."""

    def __init__(self):
        self.secret = SECRET
        self.proxies = {
            'MANUAL': {'type': 'Selector', 'now': 'HND0TCP6',
                       'all': ['HND0TCP6', 'HND0TBT6']},
            'HND0TBT6': {'type': 'Vless', 'alive': True},
        }
        self.connections = {'connections': [
            {'chains': ['HND0TBT6', 'MANUAL', 'WORLD']},
        ]}
        self.requests = []
        self.patches = []
        self.fail_status = 0

    def selectors(self):
        return [r for r in self.requests if r['method'] == 'PUT']


class _ApiHandler(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def log_message(self, *_args):
        return

    def _reply(self, status, payload):
        body = b'' if payload is None else json.dumps(payload).encode()
        self.send_response(status)
        if body:
            self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        if body:
            self.wfile.write(body)

    def _handle(self):
        owner = self.server.owner
        length = int(self.headers.get('Content-Length') or 0)
        raw = self.rfile.read(length) if length else b''
        owner.requests.append({
            'method': self.command,
            'path': self.path,
            'authorization': self.headers.get('Authorization'),
            'body': raw.decode() if raw else '',
        })
        if self.headers.get('Authorization') != 'Bearer ' + owner.secret:
            return self._reply(401, {'error': 'unauthorized'})
        if owner.fail_status:
            return self._reply(owner.fail_status, {'error': 'boom'})
        path = urlsplit(self.path).path
        if self.command == 'GET' and path == '/connections':
            return self._reply(200, owner.connections)
        if path.startswith('/proxies/'):
            name = unquote(path[len('/proxies/'):])
            if self.command == 'GET':
                if name not in owner.proxies:
                    return self._reply(404, {'error': 'not found'})
                return self._reply(200, owner.proxies[name])
            if self.command == 'PUT':
                member = json.loads(raw or b'{}').get('name')
                owner.proxies.setdefault(name, {})['now'] = member
                return self._reply(204, None)
        if self.command == 'PATCH' and path == '/configs':
            owner.patches.append(json.loads(raw or b'{}'))
            return self._reply(204, None)
        return self._reply(404, {'error': 'no route'})

    do_GET = _handle
    do_PUT = _handle
    do_PATCH = _handle


class ProxyCtlTests(unittest.TestCase):
    def setUp(self):
        self.fake = FakeMihomo()
        self.httpd = ThreadingHTTPServer(('127.0.0.1', 0), _ApiHandler)
        self.httpd.daemon_threads = True
        self.httpd.owner = self.fake
        self.addCleanup(self.httpd.server_close)
        self.addCleanup(self.httpd.shutdown)
        threading.Thread(target=self.httpd.serve_forever, daemon=True).start()
        self.ext_ctl = '127.0.0.1:%d' % self.httpd.server_address[1]

    def secret_file(self, mode=0o600):
        handle = tempfile.NamedTemporaryFile('w', delete=False)
        handle.write(SECRET + '\n')
        handle.close()
        os.chmod(handle.name, mode)
        self.addCleanup(os.unlink, handle.name)
        return handle.name

    def argv_base(self):
        return ['--ext-ctl', self.ext_ctl, '--secret-file', self.secret_file()]

    def run_cli(self, *argv):
        out = io.StringIO()
        err = io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = pc.main(list(argv))
        return code, out.getvalue(), err.getvalue()

    # --- endpoint boundary -------------------------------------------------

    def test_loopback_literals_accepted(self):
        accepted = {
            '127.0.0.1:9090': '127.0.0.1:9090',
            '127.1.2.3:9090': '127.1.2.3:9090',
            '[::1]:9090': '[::1]:9090',
            'localhost:9090': 'localhost:9090',
        }
        for endpoint, authority in accepted.items():
            self.assertEqual(pc.check_ext_ctl(endpoint), authority, endpoint)

    def test_non_loopback_refused_without_override(self):
        for endpoint in ('10.1.2.3:9090', '0.0.0.0:9090', 'example.com:9090',
                         '127.0.0.1', ':9090', '127.0.0.1:0', '127.0.0.1:70000',
                         '::1:9090', '[::1]9090', ''):
            with self.assertRaises(pc.UnsafeEndpoint, msg=endpoint):
                pc.check_ext_ctl(endpoint)
        self.assertEqual(pc.check_ext_ctl('10.1.2.3:9090', True), '10.1.2.3:9090')

    def test_unsafe_endpoint_stops_before_any_connection(self):
        code, _, err = self.run_cli('--ext-ctl', '10.1.2.3:9090', 'get-proxy', 'MANUAL')
        self.assertEqual(code, pc.EXIT_UNSAFE)
        self.assertIn('non-loopback', err)
        self.assertEqual(self.fake.requests, [])

    # --- reads ------------------------------------------------------------

    def test_get_proxy_parses_json(self):
        result = pc.get_proxy(self.ext_ctl, SECRET, 'MANUAL')
        self.assertEqual(result['type'], 'Selector')
        self.assertEqual(result['now'], 'HND0TCP6')

    def test_secret_is_sent_as_bearer_and_never_printed(self):
        code, out, err = self.run_cli(*self.argv_base(), 'get-proxy', 'HND0TBT6')
        self.assertEqual(code, pc.EXIT_OK)
        self.assertEqual(json.loads(out)['alive'], True)
        self.assertEqual(self.fake.requests[-1]['authorization'], 'Bearer ' + SECRET)
        self.assertNotIn(SECRET, out + err)

    def test_proxy_environment_is_ignored(self):
        dead = 'http://127.0.0.1:1'
        with mock.patch.dict(os.environ, {'http_proxy': dead, 'HTTP_PROXY': dead,
                                          'all_proxy': dead, 'ALL_PROXY': dead}):
            result = pc.get_proxy(self.ext_ctl, SECRET, 'MANUAL')
        self.assertEqual(result['type'], 'Selector')

    def test_proxy_name_is_url_quoted(self):
        self.assertEqual(pc.proxy_path('A B/C'), '/proxies/A%20B%2FC')
        self.assertEqual(pc.proxy_path('HND0TBT6'), '/proxies/HND0TBT6')

    # --- mutations: dry run by default ------------------------------------

    def test_set_selector_dry_run_opens_nothing(self):
        code, out, _ = self.run_cli(*self.argv_base(), 'set-selector', 'MANUAL', 'HND0TBT6')
        self.assertEqual(code, pc.EXIT_OK)
        payload = json.loads(out)
        self.assertTrue(payload['dry_run'])
        self.assertEqual(payload['method'], 'PUT')
        self.assertEqual(payload['path'], '/proxies/MANUAL')
        self.assertEqual(payload['body'], {'name': 'HND0TBT6'})
        self.assertEqual(self.fake.requests, [])

    def test_dry_run_needs_no_listening_server(self):
        code, out, _ = self.run_cli('--ext-ctl', '127.0.0.1:1', 'set-mode', 'global')
        self.assertEqual(code, pc.EXIT_OK)
        self.assertEqual(json.loads(out)['body'], {'mode': 'global'})

    def test_set_selector_apply_puts_member(self):
        code, out, _ = self.run_cli(*self.argv_base(), '--apply',
                                    'set-selector', 'MANUAL', 'HND0TBT6')
        self.assertEqual(code, pc.EXIT_OK)
        self.assertEqual(self.fake.proxies['MANUAL']['now'], 'HND0TBT6')
        self.assertEqual(json.loads(out), {})
        request = self.fake.selectors()[-1]
        self.assertEqual(json.loads(request['body']), {'name': 'HND0TBT6'})

    def test_set_mode_apply_patches_configs(self):
        code, _, _ = self.run_cli(*self.argv_base(), '--apply', 'set-mode', 'global')
        self.assertEqual(code, pc.EXIT_OK)
        self.assertEqual(self.fake.patches, [{'mode': 'global'}])

    # --- chain proof ------------------------------------------------------

    def test_assert_chain_pass(self):
        code, out, _ = self.run_cli(*self.argv_base(), 'assert-chain', 'HND0TBT6')
        self.assertEqual(code, pc.EXIT_OK)
        payload = json.loads(out)
        self.assertTrue(payload['found'])
        self.assertEqual(payload['chains'], [['HND0TBT6', 'MANUAL', 'WORLD']])

    def test_assert_chain_fails_when_other_node_carries_traffic(self):
        self.fake.connections = {'connections': [
            {'chains': ['CDG0UDP4', 'AUTO', 'WORLD']},
            {'chains': ['DIRECT']},
        ]}
        code, out, _ = self.run_cli(*self.argv_base(), 'assert-chain', 'HND0TBT6')
        self.assertEqual(code, pc.EXIT_CHAIN_MISSING)
        self.assertFalse(json.loads(out)['found'])

    def test_assert_chain_treats_empty_or_null_connections_as_failure(self):
        for payload in ({'connections': []}, {'connections': None}, {}):
            self.fake.connections = payload
            code, _, _ = self.run_cli(*self.argv_base(), 'assert-chain', 'HND0TBT6')
            self.assertEqual(code, pc.EXIT_CHAIN_MISSING, payload)
        self.assertEqual(pc.chains_of(None), [])
        self.assertEqual(pc.chains_of({'connections': [{'chains': None}, 'junk']}), [[]])

    # --- secret hygiene ---------------------------------------------------

    def test_secret_file_with_group_or_other_access_is_refused(self):
        code, out, err = self.run_cli('--ext-ctl', self.ext_ctl,
                                      '--secret-file', self.secret_file(0o644),
                                      'get-proxy', 'MANUAL')
        self.assertEqual(code, pc.EXIT_UNSAFE)
        self.assertIn('chmod 600', err)
        self.assertEqual(out, '')
        self.assertEqual(self.fake.requests, [])
        self.assertNotIn(SECRET, out + err)

    # --- failure surfaces -------------------------------------------------

    def test_http_error_becomes_exit_four(self):
        self.fake.fail_status = 500
        code, _, err = self.run_cli(*self.argv_base(), 'get-proxy', 'MANUAL')
        self.assertEqual(code, pc.EXIT_API_ERROR)
        self.assertIn('HTTP 500', err)

    def test_unknown_proxy_is_an_api_error_not_a_silent_success(self):
        code, _, err = self.run_cli(*self.argv_base(), 'get-proxy', 'NOPE')
        self.assertEqual(code, pc.EXIT_API_ERROR)
        self.assertIn('HTTP 404', err)

    def test_refused_connection_raises_api_error(self):
        with self.assertRaises(pc.ApiError):
            pc.get_proxy('127.0.0.1:1', SECRET, 'MANUAL', timeout=0.5)


if __name__ == '__main__':
    unittest.main(verbosity=2)

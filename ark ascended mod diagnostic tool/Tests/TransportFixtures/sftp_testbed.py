"""Disposable, read-only Paramiko SFTP server for generated ASA fixtures."""
import json
import os
from pathlib import Path
import secrets
import socket
import tempfile
import threading
from contextlib import contextmanager

import paramiko
from ftp_testbed import create_fixture


class FixtureHandle(paramiko.SFTPHandle):
    def stat(self):
        return paramiko.SFTPAttributes.from_stat(os.fstat(self.readfile.fileno()))


class FixtureSftp(paramiko.SFTPServerInterface):
    def __init__(self, server, *args, root, **kwargs):
        super().__init__(server, *args, **kwargs)
        self.user = server.user
        self.root = (root / "ShooterGame" / "Saved" if self.user == "savedonly" else root).resolve()

    def local(self, path):
        if "\\" in path or ":" in path:
            raise PermissionError()
        local = self.root.joinpath(*[part for part in path.split("/") if part]).resolve()
        if not local.is_relative_to(self.root):
            raise PermissionError()
        mods = self.root / "ShooterGame" / "Mods"
        if self.user == "metadataonly" and (local == mods or local.is_relative_to(mods)):
            raise PermissionError()
        return local

    def list_folder(self, path):
        try:
            result = []
            for child in self.local(path).iterdir():
                attrs = paramiko.SFTPAttributes.from_stat(child.stat())
                attrs.filename = child.name
                result.append(attrs)
            return result
        except PermissionError:
            return paramiko.SFTP_PERMISSION_DENIED
        except FileNotFoundError:
            return paramiko.SFTP_NO_SUCH_FILE

    def stat(self, path):
        try:
            return paramiko.SFTPAttributes.from_stat(self.local(path).stat())
        except PermissionError:
            return paramiko.SFTP_PERMISSION_DENIED
        except FileNotFoundError:
            return paramiko.SFTP_NO_SUCH_FILE

    lstat = stat

    def open(self, path, flags, attr):
        if flags & (os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_APPEND):
            return paramiko.SFTP_PERMISSION_DENIED
        try:
            handle = FixtureHandle(flags)
            handle.readfile = self.local(path).open("rb")
            return handle
        except PermissionError:
            return paramiko.SFTP_PERMISSION_DENIED
        except FileNotFoundError:
            return paramiko.SFTP_NO_SUCH_FILE


class FixtureAuth(paramiko.ServerInterface):
    def __init__(self, password, client_key, events):
        self.password = password
        self.client_key = client_key
        self.user = None
        self.events = events

    def get_allowed_auths(self, username):
        return "password,publickey"

    def check_auth_password(self, username, password):
        if username in ("readonly", "metadataonly", "savedonly") and secrets.compare_digest(password, self.password):
            self.user = username
            return paramiko.AUTH_SUCCESSFUL
        return paramiko.AUTH_FAILED

    def check_auth_publickey(self, username, key):
        self.events.append({"method": "publickey", "matched": key == self.client_key, "algorithm": key.get_name()})
        if username == "readonly" and key == self.client_key:
            self.user = username
            return paramiko.AUTH_SUCCESSFUL
        return paramiko.AUTH_FAILED

    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED


class FixtureServer:
    def __init__(self, root, password, host_key, client_key):
        self.root, self.password, self.host_key, self.client_key = root, password, host_key, client_key
        self.socket = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.socket.bind(("127.0.0.1", 0))
        self.socket.listen(10)
        self.socket.settimeout(0.1)
        self.stopped = threading.Event()
        self.transports = []
        self.workers = []
        self.events = []

    def serve_forever(self, **_):
        while not self.stopped.is_set():
            try:
                connection, _ = self.socket.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            worker = threading.Thread(target=self.connection, args=(connection,), daemon=True)
            self.workers.append(worker)
            worker.start()

    def connection(self, connection):
        transport = paramiko.Transport(connection)
        self.transports.append(transport)
        try:
            transport.add_server_key(self.host_key)
            transport.set_subsystem_handler("sftp", paramiko.SFTPServer, FixtureSftp, root=self.root)
            transport.start_server(server=FixtureAuth(self.password, self.client_key, self.events))
            while transport.is_active() and not self.stopped.wait(0.05):
                pass
            error = transport.get_exception()
            if error:
                self.events.append({"transport_failure": type(error).__name__})
        except (paramiko.SSHException, EOFError, OSError) as error:
            self.events.append({"failure_type": type(error).__name__})
        finally:
            transport.close()

    def close_all(self):
        self.stopped.set()
        self.socket.close()
        for transport in self.transports:
            transport.close()
        for worker in self.workers:
            worker.join(timeout=3)


@contextmanager
def testbed():
    with tempfile.TemporaryDirectory(prefix="AsaModDoctor-sftp-") as temporary:
        working = Path(temporary)
        root = working / "served"
        fixture = create_fixture(root)
        password = secrets.token_urlsafe(24)
        host_key = paramiko.RSAKey.generate(2048)
        client_key = paramiko.RSAKey.generate(2048)
        private_key_path = working / "client-test-key.pem"
        key_passphrase = secrets.token_urlsafe(20)
        client_key.write_private_key_file(str(private_key_path), password=key_passphrase)
        server = FixtureServer(root, password, host_key, client_key)
        connection = {
            "host": "127.0.0.1", "port": server.socket.getsockname()[1], "protocol": "SFTP",
            "accounts": {user: password for user in ("readonly", "metadataonly", "savedonly")},
            "fixture": fixture, "private_key_path": str(private_key_path), "key_passphrase": key_passphrase,
            "fixture_root": str(root),
        }
        credentials = working / "connection.json"
        credentials.write_text(json.dumps(connection), encoding="utf-8")
        try:
            yield server, connection, credentials, root
        finally:
            server.close_all()

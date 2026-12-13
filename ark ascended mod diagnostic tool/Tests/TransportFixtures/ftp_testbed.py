"""Disposable FTP test bed serving generated ASA-shaped data, never a real server tree."""

from __future__ import annotations

import argparse
import copy
import ftplib
import hashlib
import io
import ipaddress
import json
import logging
from pathlib import Path
import secrets
import tempfile
import threading
from contextlib import contextmanager
from importlib.metadata import version

from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import FTPHandler
from pyftpdlib.servers import FTPServer


def murmur2(data: bytes) -> int:
    multiplier = 0x5BD1E995
    mask = 0xFFFFFFFF
    value = 1 ^ len(data)
    offset = 0
    while offset + 4 <= len(data):
        block = int.from_bytes(data[offset:offset + 4], "little")
        block = (block * multiplier) & mask
        block ^= block >> 24
        block = (block * multiplier) & mask
        value = ((value * multiplier) & mask) ^ block
        offset += 4
    tail = data[offset:]
    if tail:
        value ^= int.from_bytes(tail, "little")
        value = (value * multiplier) & mask
    value ^= value >> 13
    value = (value * multiplier) & mask
    return (value ^ (value >> 15)) & mask


def module_fingerprint(files: list[bytes]) -> int:
    hashes = sorted(murmur2(bytes(b for b in content if b not in (9, 10, 13, 32))) for content in files)
    return murmur2("".join(str(value) for value in hashes).encode("ascii"))


def create_fixture(root: Path) -> dict:
    shooter = root / "ShooterGame"
    mods = shooter / "Mods" / "83374"
    metadata = shooter / "ModsUserData" / "83374"
    saved = shooter / "Saved"
    metadata.mkdir(parents=True)
    saved.mkdir(parents=True)
    (saved / "fixture-save.txt").write_text("Synthetic saved-directory access fixture.\n", encoding="utf-8")

    binary = bytes(range(256)) * 256
    text = b"ASA Mod Doctor synthetic transfer fixture.\r\n"
    fingerprint = module_fingerprint([binary, text])
    entries = []
    for project, file_id, title, damaged in (
        (900000001, 1001, "Healthy server transfer fixture", False),
        (900000002, 1002, "Same-size damaged server transfer fixture", True),
        (900000003, 1003, "Missing server folder fixture", False),
    ):
        entry = {
            "iD": f"{project:032x}", "status": "Normal", "enabled": True,
            "dateInstalled": "2026.11.18-00.00.00", "dynamicContent": False, "unmanaged": False,
            "pathOnDisk": f"83374/{project}_{file_id}",
            "details": {"iD": project, "name": title, "status": "Approved", "mainFileId": file_id},
            "installedFile": {
                "iD": file_id, "modId": project, "gameId": 83374,
                "displayName": f"fixture-{project}-windowsserver.zip",
                "filename": f"fixture-{project}-windowsserver.zip",
                "fileStatus": "Approved", "releaseType": "Release", "isAvailable": True,
                "fileSizeOnDisk": len(binary) + len(text), "gameVersions": ["WindowsServer"],
                "modules": [{"name": "FixtureModule", "fingerprint": fingerprint}],
            },
        }
        entry["latestUpdatedFile"] = copy.deepcopy(entry["installedFile"])
        entries.append(entry)
        if project != 900000003:
            folder = mods / f"{project}_{file_id}" / "FixtureModule"
            folder.mkdir(parents=True)
            data = bytearray(binary)
            if damaged:
                data[0] ^= 0x40
            (folder / "payload.bin").write_bytes(data)
            (folder / "spaces and unicode café.txt").write_bytes(text)

    library = metadata / "library.json"
    library.write_text(json.dumps({"installedMods": entries}, indent=2), encoding="utf-8-sig")
    return {
        "library": "/ShooterGame/ModsUserData/83374/library.json",
        "mods_root": "/ShooterGame/Mods",
        "healthy_file": "/ShooterGame/Mods/83374/900000001_1001/FixtureModule/payload.bin",
        "unicode_file": "/ShooterGame/Mods/83374/900000001_1001/FixtureModule/spaces and unicode café.txt",
        "healthy_project": 900000001,
        "healthy_file_id": 1001,
        "module_fingerprint": fingerprint,
        "expected_payload_sha256": hashlib.sha256(binary).hexdigest(),
        "expected_text": text.decode("ascii"),
    }


def tree_hashes(root: Path) -> dict[str, str]:
    return {str(path.relative_to(root)): hashlib.sha256(path.read_bytes()).hexdigest()
            for path in root.rglob("*") if path.is_file()}


@contextmanager
def testbed(host: str, port: int, passive_start: int, passive_count: int, protocol: str = "FTP"):
    with tempfile.TemporaryDirectory(prefix="AsaModDoctor-ftp-") as temporary:
        working = Path(temporary)
        served = working / "served"
        fixture = create_fixture(served)
        password = secrets.token_urlsafe(24)
        authorizer = DummyAuthorizer()
        authorizer.add_user("readonly", password, str(served), perm="elr")
        authorizer.add_user("metadataonly", password, str(served), perm="elr")
        authorizer.override_perm("metadataonly", str(served / "ShooterGame" / "Mods"), "e", recursive=True)
        authorizer.add_user("savedonly", password, str(served / "ShooterGame" / "Saved"), perm="elr")

        base_handler = FTPHandler
        if protocol == "FTPS":
            from datetime import datetime, timedelta, timezone
            from cryptography import x509
            from cryptography.hazmat.primitives import hashes, serialization
            from cryptography.hazmat.primitives.asymmetric import rsa
            from cryptography.x509.oid import NameOID
            from pyftpdlib.handlers import TLS_FTPHandler
            key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
            subject = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, "localhost")])
            certificate = (x509.CertificateBuilder().subject_name(subject).issuer_name(subject)
                           .public_key(key.public_key()).serial_number(x509.random_serial_number())
                           .not_valid_before(datetime.now(timezone.utc) - timedelta(minutes=1))
                           .not_valid_after(datetime.now(timezone.utc) + timedelta(days=1))
                           .add_extension(x509.SubjectAlternativeName([x509.DNSName("localhost"),
                               x509.IPAddress(ipaddress.ip_address(host))]), critical=False)
                           .sign(key, hashes.SHA256()))
            certificate_file = working / "test-certificate.pem"
            certificate_file.write_bytes(certificate.public_bytes(serialization.Encoding.PEM) +
                key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.TraditionalOpenSSL,
                                  serialization.NoEncryption()))
            base_handler = TLS_FTPHandler

        class Handler(base_handler):
            banner = "ASA Mod Doctor disposable synthetic FTP test bed"
            auth_failed_timeout = 0.05

        Handler.authorizer = authorizer
        if protocol == "FTPS":
            Handler.certfile = str(certificate_file)
            Handler.tls_control_required = True
            Handler.tls_data_required = True
        Handler.passive_ports = range(passive_start, passive_start + passive_count)
        server = FTPServer((host, port), Handler)
        server.max_cons = 12
        server.max_cons_per_ip = 12
        actual_host, actual_port = server.socket.getsockname()[:2]
        connection = {
            "host": actual_host, "port": actual_port, "protocol": protocol,
            "accounts": {user: password for user in ("readonly", "metadataonly", "savedonly")},
            "passive_ports": [passive_start, passive_start + passive_count - 1],
            "fixture": fixture,
            "fixture_root": str(served),
        }
        # This file is outside the served root and contains generated test credentials only.
        credentials_file = working / "connection.json"
        credentials_file.write_text(json.dumps(connection, indent=2), encoding="utf-8")
        try:
            yield server, connection, credentials_file, served
        finally:
            server.close_all()


def self_test(host: str, port: int, passive_start: int, passive_count: int, report_path: Path | None) -> None:
    checks = []
    with testbed(host, port, passive_start, passive_count) as (server, connection, _, root):
        before = tree_hashes(root)
        worker = threading.Thread(target=server.serve_forever,
                                  kwargs={"timeout": 0.05, "blocking": True, "handle_exit": False}, daemon=True)
        worker.start()

        def connect(user: str, password: str | None = None) -> ftplib.FTP:
            ftp = ftplib.FTP(timeout=5, encoding="utf-8")
            ftp.connect(connection["host"], connection["port"])
            try:
                ftp.login(user, connection["accounts"].get(user, "invalid") if password is None else password)
                ftp.set_pasv(True)
                return ftp
            except Exception:
                ftp.close()
                raise

        def denied(name: str, action) -> None:
            try:
                action()
            except ftplib.error_perm:
                checks.append(name)
                return
            raise AssertionError(f"Expected FTP permission rejection: {name}")

        try:
            denied("incorrect password rejected", lambda: connect("readonly", "deliberately-wrong"))
            denied("anonymous login rejected", lambda: connect("anonymous", "anonymous@example.invalid"))
            with connect("readonly") as ftp:
                checks.append("control connection and account login")
                assert "ShooterGame" in ftp.nlst("/") or "/ShooterGame" in ftp.nlst("/")
                checks.append("passive directory listing")
                pasv_host, pasv_port = ftplib.parse227(ftp.sendcmd("PASV"))
                assert passive_start <= pasv_port < passive_start + passive_count
                checks.append("configured passive data port range")
                data = io.BytesIO()
                ftp.retrbinary("RETR " + connection["fixture"]["library"], data.write)
                library = json.loads(data.getvalue().decode("utf-8-sig"))
                assert len(library["installedMods"]) == 3
                checks.append("library metadata retrieval")
                payload = io.BytesIO()
                ftp.retrbinary("RETR " + connection["fixture"]["healthy_file"], payload.write)
                assert hashlib.sha256(payload.getvalue()).hexdigest() == connection["fixture"]["expected_payload_sha256"]
                checks.append("binary transfer byte integrity")
                text = io.BytesIO()
                ftp.retrbinary("RETR " + connection["fixture"]["unicode_file"], text.write)
                assert text.getvalue().decode("ascii") == connection["fixture"]["expected_text"]
                checks.append("spaces and unicode remote paths")
                denied("upload rejected for diagnostic account", lambda: ftp.storbinary("STOR /attempt.txt", io.BytesIO(b"test")))
                denied("delete rejected for diagnostic account", lambda: ftp.delete(connection["fixture"]["healthy_file"]))
                denied("missing file reported", lambda: ftp.retrbinary("RETR /missing-file", lambda _: None))
            with connect("metadataonly") as ftp:
                data = io.BytesIO()
                ftp.retrbinary("RETR " + connection["fixture"]["library"], data.write)
                assert data.getvalue()
                denied("metadata-only account cannot read mod contents",
                       lambda: ftp.retrbinary("RETR " + connection["fixture"]["healthy_file"], lambda _: None))
                denied("metadata-only account cannot list mod contents", lambda: ftp.nlst(connection["fixture"]["mods_root"]))
            with connect("savedonly") as ftp:
                assert any("fixture-save.txt" in name for name in ftp.nlst("/"))
                denied("saved-only account cannot reach library metadata",
                       lambda: ftp.retrbinary("RETR " + connection["fixture"]["library"], lambda _: None))
                denied("saved-only account cannot escape its exposed root",
                       lambda: ftp.retrbinary("RETR /../../ModsUserData/83374/library.json", lambda _: None))
            assert before == tree_hashes(root)
            checks.append("served files unchanged after permission tests")
        finally:
            server.close_all()
            worker.join(timeout=5)
            if worker.is_alive():
                raise RuntimeError("FTP test server did not stop.")
        report = {
            "result": "passed", "protocol": "FTP", "client": "Python ftplib (not the application adapter)",
            "host": connection["host"], "port": connection["port"],
            "pyftpdlib_version": version("pyftpdlib"), "checks": checks,
            "check_count": len(checks), "server_stopped": True,
            "temporary_fixture": True, "real_mod_files_used": False,
            "module_fingerprint": connection["fixture"]["module_fingerprint"],
        }
        if report_path:
            report_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
        print(json.dumps(report, indent=2))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_mutually_exclusive_group(required=True)
    modes.add_argument("--self-test", action="store_true")
    modes.add_argument("--serve", action="store_true")
    parser.add_argument("--host", default="127.0.0.1", help="Loopback by default; supply this PC's LAN address for cross-machine testing.")
    parser.add_argument("--port", type=int, help="Default: random control port for self-test, 2121 for interactive serving.")
    parser.add_argument("--passive-start", type=int, default=30000)
    parser.add_argument("--passive-count", type=int, default=10)
    parser.add_argument("--report", type=Path)
    parser.add_argument("--protocol", choices=("FTP", "FTPS"), default="FTP")
    args = parser.parse_args()
    address = ipaddress.ip_address(args.host)
    if address.is_unspecified or address.is_multicast or not (address.is_loopback or address.is_private):
        parser.error("Bind to a loopback or specific private LAN address.")
    if address.version != 4:
        parser.error("This initial test bed uses IPv4.")
    if not (1024 <= args.passive_start <= 65535 and 1 <= args.passive_count <= 100 and
            args.passive_start + args.passive_count - 1 <= 65535):
        parser.error("Choose a valid unprivileged passive port range.")
    port = args.port if args.port is not None else (0 if args.self_test else 2121)
    if not (0 <= port <= 65535):
        parser.error("Invalid control port.")
    logging.basicConfig(level=logging.ERROR)
    if args.self_test:
        if args.protocol != "FTP":
            parser.error("Use run_adapter_tests.py --protocol FTPS for TLS integration tests.")
        self_test(args.host, port, args.passive_start, args.passive_count, args.report)
    else:
        with testbed(args.host, port, args.passive_start, args.passive_count, args.protocol) as (server, connection, credentials, _):
            print(f"Synthetic {connection['protocol']} test bed: {connection['host']}:{connection['port']}", flush=True)
            print(f"Generated credentials and fixture paths: {credentials}", flush=True)
            print("Accounts: readonly, metadataonly, savedonly. Stop with Ctrl+C. No Windows service is installed.", flush=True)
            try:
                server.serve_forever(timeout=0.25, handle_exit=False)
            except KeyboardInterrupt:
                pass


if __name__ == "__main__":
    main()

# Disposable FTP, FTPS, and SFTP test beds

This Python helper creates an ASA-shaped mod library and tiny generated mod files. It never serves a real client/server directory and is not a Windows service. Python is a test dependency only; the desktop application does not use it.

Create an isolated Python 3.11 environment and install `requirements.txt`:

```powershell
py -3.11 -m venv <test-environment-path>
& <test-environment-path>\Scripts\python.exe -m pip install -r Tests\TransportFixtures\requirements.txt
& <test-environment-path>\Scripts\python.exe Tests\TransportFixtures\ftp_testbed.py --self-test
```

The self-test starts FTP on loopback, exercises control and passive data connections and permission limits with Python's `ftplib`, then closes the listener and removes temporary files. This verifies the test bed independently of the application adapter.

Run the actual .NET application's adapters against each generated server:

```powershell
& <test-environment-path>\Scripts\python.exe Tests\TransportFixtures\run_adapter_tests.py --protocol FTP --report <report-path>.json
& <test-environment-path>\Scripts\python.exe Tests\TransportFixtures\run_adapter_tests.py --protocol FTPS --report <report-path>.json
& <test-environment-path>\Scripts\python.exe Tests\TransportFixtures\run_adapter_tests.py --protocol SFTP --report <report-path>.json
```

These start a temporary loopback server, run `Tests/AsaModDoctor.RegressionTests.csproj` in integration mode, and stop/clean the server afterward. FTPS requires TLS on control and data channels and uses a generated self-signed certificate; the tests check explicit trust and changed-pin rejection. The SFTP fixture uses Paramiko with a generated host key and an encrypted RSA client key. It checks password/key authentication and rejects unknown/changed identities. Keys/certificates/test credentials live outside the served tree and are removed with the temporary fixture.

Integration checks cover source loading/refresh through the application's view model, folder sizes, matching fingerprints, same-size damage, missing folders, restricted accounts, bad credentials, cancellation during transfer, temporary-file cleanup, library changes, and secret-free saved profiles. Deliberate test metadata mutations are restored before checking that served files are unchanged. No live server paths are used.

To leave the fixture running during development:

```powershell
& <test-environment-path>\Scripts\python.exe Tests\TransportFixtures\ftp_testbed.py --serve
```

Default endpoint: `127.0.0.1:2121`; passive data ports: `30000–30009`. The helper prints the path of a generated `connection.json` outside the served root. It contains fresh test-only credentials and the fixture's library/mod paths. Ctrl+C stops the server and removes the fixture and credentials.

Accounts:

| Account | Access |
|---|---|
| `readonly` | Lists/downloads the synthetic server library and mods; cannot upload or delete. |
| `metadataonly` | Reads the library; mod directory listing and file downloads are denied. |
| `savedonly` | Exposes only the synthetic Saved directory; no library or mod access. |

The library includes a healthy WindowsServer build, a same-size damaged copy, and an entry whose folder is missing. It contains no real mod content or sign-in tokens. A spaces/Unicode filename exercises remote path handling.

For cross-machine testing, explicitly pass this PC's LAN address with `--host` and connect from a second machine. Connectivity then also depends on the LAN and any applicable Windows firewall rules for the control and passive ports. This helper does not create firewall rules, router forwards, operating-system users, or persistent services.

`ftp_testbed.py --serve --protocol FTPS` starts the explicit-TLS fixture for manual testing. SFTP is currently launched by the integration controller. These loopback fixtures do not establish cross-machine LAN or internet/NAT compatibility.

Implementation reference: [pyftpdlib tutorial](https://pyftpdlib.readthedocs.io/en/latest/tutorial.html), [permissions API](https://pyftpdlib.readthedocs.io/en/latest/api.html).

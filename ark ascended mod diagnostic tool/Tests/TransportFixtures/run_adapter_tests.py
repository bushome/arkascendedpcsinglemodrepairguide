"""Run the .NET application's remote adapter against a disposable loopback FTP fixture."""
import argparse
import logging
from pathlib import Path
import subprocess
import threading

from ftp_testbed import testbed, tree_hashes


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--report", type=Path, required=True)
    parser.add_argument("--protocol", choices=("FTP", "FTPS", "SFTP"), default="FTP")
    args = parser.parse_args()
    project = Path(__file__).resolve().parents[1] / "AsaModDoctor.RegressionTests.csproj"
    logging.basicConfig(level=logging.ERROR)
    logging.getLogger("paramiko").setLevel(logging.CRITICAL)
    logging.getLogger("pyftpdlib").setLevel(logging.CRITICAL)
    if args.protocol == "SFTP":
        from sftp_testbed import testbed as sftp_testbed
        fixture_context = sftp_testbed()
    else:
        fixture_context = testbed("127.0.0.1", 0, 30000, 10, args.protocol)
    with fixture_context as (server, _, credentials, root):
        before = tree_hashes(root)
        worker = threading.Thread(target=server.serve_forever,
                                  kwargs={"timeout": 0.05, "blocking": True, "handle_exit": False}, daemon=True)
        worker.start()
        try:
            result = subprocess.run(["dotnet", "run", "--project", str(project), "-c", "Release", "--",
                                     "--remote-fixture", str(credentials), "--remote-report", str(args.report)],
                                    check=False, timeout=120)
            if result.returncode:
                if hasattr(server, "events"):
                    print("Fixture authentication events:", server.events, flush=True)
                raise SystemExit(result.returncode)
            if before != tree_hashes(root):
                raise AssertionError("Application adapter modified fixture files.")
        finally:
            server.close_all()
            worker.join(timeout=5)
            if worker.is_alive():
                raise RuntimeError("FTP fixture failed to stop.")


if __name__ == "__main__":
    main()

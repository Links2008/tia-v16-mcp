"""Run two read-only V16 clients against a fresh, synthetic resource history on Windows.

No Codex installation, TIA process, project, simulation, online connection or engineering write.
Requires a V16 combined build and a local Siemens runtime. Runs outside the default test suite.
"""
import argparse
import concurrent.futures
import hashlib
import json
import os
from pathlib import Path
import tempfile
import time

from test_v16_plugin import check_status


def exercise(package, count, scratch):
    resources = scratch / "registry" / "resources"
    resources.mkdir(parents=True)
    originals = {}
    for i in range(count):
        rid = f"{i + 1:032x}"
        record = dict(schema_version=1, resource_id=rid, app_id="siemens-mcp-server", owner_id="f" * 32,
                      owner=dict(host_id="c" * 64, pid=1000001, created="100", executable=str(scratch / "fixture.exe")),
                      label="Isolated completed fixture", kind="native-app", ownership="attached", cleanup_mode="report",
                      state="released", process=None, members=[], containment="app_owned", recovery_barrier="fixture",
                      receipt=None, created_at=100.0, updated_at=200.0)
        data = (json.dumps(record) + "\n").encode()
        (resources / (rid + ".json")).write_bytes(data)
        originals[rid] = hashlib.sha256(data).digest()

    version = json.loads((package / "v16-build.json").read_text(encoding="utf-8-sig"))["pluginVersion"]
    executable = package / "server/SiemensMCPServer.Mcp.exe"
    assert executable.is_file()
    env = dict(os.environ, SIEMENS_MCP_MANAGEMENT_REGISTRY=str(resources.parent))

    def client(index):
        root = scratch / f"client-{index}"
        root.mkdir()
        settings = root / "settings.json"
        settings.write_text("{}", encoding="utf-8")
        transport = dict(command=str(executable), cwd=str(package),
                         args=["--tia-version=V16", "--artifact-root=" + str(root), "--settings-file=" + str(settings)])
        start = time.monotonic()
        check_status(transport, env, False, version)
        return round(time.monotonic() - start, 2)

    with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
        times = list(pool.map(client, [1, 2]))
    finished = 0
    for file in resources.glob("*.json"):
        data = file.read_bytes()
        if file.stem in originals:
            assert originals.pop(file.stem) == hashlib.sha256(data).digest(), "A retained record changed"
        else:
            state = json.loads(data)["state"]
            assert state == "terminated", f"Unexpected test worker state: {state}"
            finished += 1
    assert not originals and finished >= 2, "Missing history or worker records"
    print(f"2 clients passed, {count} retained records unchanged, {finished} workers terminated, seconds {times}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("--records", type=int, default=430)
    args = parser.parse_args()
    if os.name != "nt" or not 1 <= args.records <= 4000:
        parser.error("Use Windows and 1..4000 synthetic history records.")
    with tempfile.TemporaryDirectory(prefix="v16-concurrent-") as folder:
        exercise(args.package.resolve(), args.records, Path(folder).resolve())

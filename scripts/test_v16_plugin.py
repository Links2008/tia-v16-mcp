"""Windows integration test for a built V16 plugin. No TIA launch or project access.

Use --native with a local V16 installation. Add --hosted only when Windows
PowerShell 5.1 x64 already has Openness approval on this machine.
"""
import argparse
import json
import os
from pathlib import Path
import queue
import shutil
import subprocess
import tempfile
import threading


def check_status(transport, env, writes):
    # Discovery alone can succeed even when the first Siemens API binding fails.
    with subprocess.Popen([transport["command"], *transport["args"]], cwd=transport["cwd"],
                          env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          creationflags=subprocess.CREATE_NO_WINDOW) as proc:
        inbox = queue.Queue()

        def drain():
            for line in proc.stdout:
                inbox.put(json.loads(line))
            inbox.put(None)

        threading.Thread(target=drain, daemon=True).start()

        def send(seq, method, **params):
            packet = dict(jsonrpc="2.0", method=method, params=params)
            if seq:
                packet["id"] = seq
            proc.stdin.write((json.dumps(packet) + "\n").encode())
            proc.stdin.flush()
            while seq:
                reply = inbox.get(timeout=30)
                assert reply is not None, "Plugin closed its output stream"
                if reply.get("id") == seq:
                    assert "error" not in reply, reply
                    return reply["result"]

        try:
            send(1, "initialize", protocolVersion="2025-11-25", capabilities={},
                 clientInfo=dict(name="v16-plugin-test", version="1"))
            send(0, "notifications/initialized")
            assert len(send(2, "tools/list")["tools"]) == 83
            for seq, tool in enumerate(("tia_list_versions", "tia_get_status"), 3):
                result = send(seq, "tools/call", name=tool, arguments={})
                assert not result.get("isError"), result
                data = json.loads(result["content"][0]["text"])
                data = data.get("result", data)
                if tool == "tia_list_versions":
                    assert data["selectedEngineeringVersion"] == "V16" and data["writesEnabled"] == writes
                else:
                    assert data["attached"] is False
            proc.stdin.close()
            assert proc.wait(timeout=15) == 0
        finally:
            if proc.poll() is None:
                proc.kill()


def run(root, args):
    home = root / "codex"
    home.mkdir()
    env = dict(os.environ, CODEX_HOME=str(home))
    # Avoid importing PowerShell 7 modules in the Windows PowerShell 5.1 fixture.
    env.pop("PSMODULEPATH", None)
    codex = shutil.which("codex")
    assert codex, "Codex CLI required"
    ps = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    config = home / "config.toml"
    # Exercise Windows PowerShell's ConvertFrom-Json array semantics during upgrades.
    config.write_text('[mcp_servers.fixture]\ncommand = "fixture"\nenabled = false\n', encoding="utf8")

    def cli(*cmd):
        return subprocess.run(cmd, env=env, cwd=root, capture_output=True, timeout=90,
                              creationflags=subprocess.CREATE_NO_WINDOW)

    def install(*flags):
        result = cli(ps, "-NoProfile", "-NonInteractive", "-File", args.package / "Install-Plugin.ps1",
                     "-InstallRoot", root / "插件 test", *flags)
        assert not result.returncode, (result.stdout + result.stderr).decode("utf8", "replace")
        servers = json.loads(cli(codex, "mcp", "list", "--json").stdout)
        assert any(s["name"] == "fixture" for s in servers)
        server, = [s for s in servers if s["name"] == "tia-v16" and s["enabled"]]
        transport = server["transport"]
        assert home in Path(transport["cwd"]).parents
        print("Installed", Path(transport["cwd"]).name, flush=True)
        return transport

    assert install()["args"] == ["--offline"]
    if args.native or args.hosted:
        direct = install("-Mode", "Native")
        assert direct["args"] == ["--tia-version=V16"]
        check_status(direct, env, False)
    if args.hosted:
        hosted = install("-Mode", "Native", "-NativeHost", "PowerShell", "-AllowWrites")
        assert hosted["command"] == "powershell.exe"
        check_status(hosted, env, True)
        upgrade = install("-Mode", "Native")
        assert upgrade["command"] == "powershell.exe" and "--allow-writes" not in upgrade["args"]
        check_status(upgrade, env, False)
        assert install("-Mode", "Native", "-NativeHost", "Direct")["args"] == direct["args"]

    config.write_text('[mcp_servers.tia-v16]\ncommand = "fixture"\n', encoding="utf8")
    before = config.read_bytes()
    blocked = cli(ps, "-NoProfile", "-NonInteractive", "-File", args.package / "Install-Plugin.ps1",
                  "-InstallRoot", root / "conflict")
    assert blocked.returncode and config.read_bytes() == before and not (root / "conflict").exists()
    print("Existing registration preserved")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("--native", action="store_true")
    parser.add_argument("--hosted", action="store_true")
    options = parser.parse_args()
    options.package = options.package.resolve(strict=True)
    with tempfile.TemporaryDirectory(prefix="v16-plugin-", dir=options.package.parent) as tmp:
        run(Path(tmp), options)

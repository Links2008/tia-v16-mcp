"""Windows integration test for a built V16 plugin. No TIA launch or project access.

Use --native with a local V16 installation. Add --hosted only when Windows
PowerShell 5.1 x64 already has Openness approval on this machine.
"""
import argparse
import json
import os
from pathlib import Path
import queue
import re
import shutil
import subprocess
import tempfile
import threading


def check_status(transport, env, writes, version):
    api = (transport.get("env") or {}).get("SIEMENS_MCP_V16_API_DIRECTORY")
    if api:
        env = dict(env, SIEMENS_MCP_V16_API_DIRECTORY=api)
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
                    assert data["v16Adaptation"] == version
                else:
                    assert data["attached"] is False
            # A second process handles stateless work. All consumers must still find the primary's index.
            def read(rid, operation, **args):
                result = send(rid, "tools/call", name="tia_read_extension",
                              arguments=dict(module="plc", operation=operation, argumentsJson=json.dumps(args)))
                assert not result.get("isError"), result
                data = json.loads(result["content"][0]["text"])
                return data.get("result", data)["data"]

            session = "xref_session_v16"
            sid = read(5, session, action="create")["sessionId"]
            table = read(6, "build_tag_table_v16", tableName="Bench",
                         tags=[dict(name="Start", address="%I0.0", dataType="Bool")])
            resources = [dict(deviceId="PLC", path="Tags.xml", xml=table["xml"])]
            assert read(7, session, action="ingest", sessionId=sid, resources=resources)["added"] == 1
            io = read(8, "io_table_audit_v16", sessionId=sid, ioCsv="Name,Address,Type\nStart,I0.0,Bool")
            assert io["plcDeclaredCount"] == 1 and not io["counts"]["missingInPlcDeclarations"]
            assert read(9, "production_safety_audit_v16", sessionId=sid)["sessionId"] == sid
            assert read(10, "generate_plc_docs_v16", sessionId=sid)["summary"]["ioTagCount"] == 1
            assert read(11, "plan_symbol_refactor_v16", sessionId=sid, oldSymbol="Start",
                        newSymbol="Enable")["declarationCount"] == 1
            assert read(12, "build_hmi_from_plc_v16", sessionId=sid, hmiTableName="WinCC",
                        connectionName="Link")["tagCount"] == 1
            assert read(13, session, action="close", sessionId=sid)["closed"]
            proc.stdin.close()
            assert proc.wait(timeout=15) == 0
        finally:
            if proc.poll() is None:
                proc.kill()


def run(root, args):
    package = args.package.resolve()
    info = json.loads((package / "v16-build.json").read_text(encoding="utf-8-sig"))
    version = info["pluginVersion"]
    assert version == info["adaptationVersion"]
    assert isinstance(info["profiles"], list) and info["defaultProfile"] in info["profiles"]
    if "sourceCommit" in info:
        assert re.fullmatch("[0-9a-f]{40,64}", info["sourceCommit"])
        assert isinstance(info.get("sourceModified", False), bool)
    for page in [package / "README.md", *(package / "v16").glob("*.md")]:
        for url in re.findall(r"\]\(([^)]+)\)", page.read_text(encoding="utf-8-sig")):
            if url.startswith(("https:", "http:", "#", "mailto:")):
                continue
            target = (page.parent / url.split("#", 1)[0]).resolve()
            assert target.is_relative_to(package) and target.exists(), (page.name, url)
    home = root / "codex"
    home.mkdir()
    env = dict(os.environ, CODEX_HOME=str(home), LOCALAPPDATA=str(root / "Local"), SIEMENS_MCP_LANG="zh-CN")
    env.pop("SIEMENS_MCP_DISABLE_STAR_PROMPT", None)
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

    hints = []
    def install(*flags):
        result = cli(ps, "-NoProfile", "-NonInteractive", "-File", args.package / "Install-Plugin.ps1",
                     "-InstallRoot", root / "插件 test", *flags)
        assert not result.returncode, (result.stdout + result.stderr).decode("utf8", "replace")
        hints.append("点一下 Star" in result.stdout.decode("utf-8-sig", "replace"))
        servers = json.loads(cli(codex, "mcp", "list", "--json").stdout)
        assert any(s["name"] == "fixture" for s in servers)
        server, = [s for s in servers if s["name"] == "tia-v16" and s["enabled"]]
        transport = server["transport"]
        assert home in Path(transport["cwd"]).parents
        print("Installed", Path(transport["cwd"]).name, flush=True)
        return transport

    offline = install()
    assert offline["args"] == ["--offline"]
    assert "SIEMENS_MCP_V16_API_DIRECTORY" not in (offline.get("env") or {})
    market = root / "插件 test/links2008-tia"
    assert hints == [True] and (root / "Local/TIA-V16-MCP/.star-prompted").is_file()
    initial = (market / ".agents/plugins/marketplace.json").read_bytes()
    copies = set((market / "plugins").iterdir())
    assert install()["cwd"] == offline["cwd"]
    assert (market / ".agents/plugins/marketplace.json").read_bytes() == initial
    assert set((market / "plugins").iterdir()) == copies
    if args.native or args.hosted:
        direct = install("-Mode", "Native")
        assert direct["args"] == ["--tia-version=V16"]
        profile = json.loads((Path(direct["cwd"]) / ".mcp.json").read_text("utf-8"))
        api = profile["mcpServers"]["tia-v16"]["env"]["SIEMENS_MCP_V16_API_DIRECTORY"]
        assert (Path(api) / "Siemens.Engineering.dll").is_file()
        assert "SIEMENS_MCP_V16_API_DIRECTORY" in direct["env"]
        # The CLI may redact environment values in list output. Execute the cached profile.
        direct["env"] = profile["mcpServers"]["tia-v16"]["env"]
        check_status(direct, env, False, version)
    if args.hosted:
        hosted = install("-Mode", "Native", "-NativeHost", "PowerShell", "-AllowWrites")
        assert hosted["command"] == "powershell.exe"
        check_status(hosted, env, True, version)
        upgrade = install("-Mode", "Native")
        assert upgrade["command"] == "powershell.exe" and "--allow-writes" not in upgrade["args"]
        check_status(upgrade, env, False, version)
        assert install("-Mode", "Native", "-NativeHost", "Direct")["args"] == direct["args"]

    assert hints.count(True) == 1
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

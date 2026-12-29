"""Local TLS integration tests. Does not attach to a project or start TIA."""
import argparse
import io
import json
from pathlib import Path
import queue
import secrets
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest import mock

import v16_bridge as bridge

HERE = Path(__file__).resolve().parent


def xref_query():
    root = HERE / "fixtures/v16/crossrefs"
    return {"resources":[{"deviceId":"Panel" if p.stem in ("Screen","Table") else "PLC",
                          "path":p.name,"xml":p.read_text(encoding="utf-8-sig")} for p in sorted(root.glob("*.xml"))],
            "mappings":[{"hmiId":"Panel","connection":"BenchLink","plcId":"PLC"}],"symbol":"BenchMid"}


def probe(cmd, native):
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                            creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))
    replies = queue.Queue()
    def receive():
        for row in proc.stdout:
            replies.put(json.loads(row))
        replies.put(None)
    threading.Thread(target=receive,daemon=True).start()
    def request(rid, method, params):
        packet = {"jsonrpc":"2.0","method":method,"params":params}
        if rid:
            packet["id"] = rid
        proc.stdin.write(bridge.encode(packet))
        proc.stdin.flush()
        if rid:
            response = replies.get(timeout=45)
            if not response or response.get("id") != rid:
                raise RuntimeError("Unexpected reply or EOF")
            return response
    try:
        init_resp = request(1,"initialize",{"protocolVersion":"2025-11-25","capabilities":{},
                "clientInfo":{"name":"v16-bridge-smoke","version":"1"}})
        instr = init_resp["result"].get("instructions", "")
        if native:
            assert "tia_read_extension" in instr, instr
        else:
            assert "siemens_offline_" in instr and "tia_read_extension" not in instr, instr
        request(None,"notifications/initialized",{})
        listed = request(2,"tools/list",{})["result"]["tools"]
        assert {t["name"] for t in listed} == (bridge.NATIVE if native else bridge.OFFLINE)
        for idx,name in enumerate(["tia_attach","tia_save_project","plc_apply_object_plan","tia_retrieve_offline_project","tia_read_extension"], 3):
            denied = request(idx,"tools/call",{"name":name,"arguments":{"module":"plc","operation":"prepare_source"}})
            assert denied["error"]["code"] == -32601, denied
        # 畸形参数必须返回 -32602 而不是崩溃断开整条会话
        bad_params = request(8, "tools/call", None)
        assert bad_params["error"]["code"] == -32602, bad_params
        if native:
            bad_args = request(9, "tools/call", {"name": "tia_read_extension", "arguments": []})
            assert bad_args["error"]["code"] == -32602, bad_args
        query = json.dumps(xref_query())
        op = "static_cross_references_v16"
        args = {"module":"plc","operation":op,"argumentsJson":query} if native else {"operation":op,"input":query}
        name = "tia_read_extension" if native else "siemens_offline_analyze"
        r = request(10,"tools/call",{"name":name,"arguments":args})["result"]
        assert not r.get("isError"), r
        data = r["structuredContent"]["result"]
        if native:
            data = data["data"]
        assert data["staticAnalysisOnly"] and not data["nativeCrossReference"]
        rows = data["page"]["items"]
        assert {row["access"] for row in rows} == {"declaration","read","write","binding"}
        assert next(row for row in rows if row["access"]=="binding")["control"]=="TestValue"
        # 验证分片增量索引会话经由只读 TLS 桥接在 Offline 与 Native（多 Worker 亲和）双模式下均全通
        def call_session(rid, payload, operation="xref_session_v16"):
            encoded = json.dumps(payload)
            sargs = {"module":"plc","operation":operation,"argumentsJson":encoded} if native else {"operation":operation,"input":encoded}
            res = request(rid,"tools/call",{"name":name,"arguments":sargs})["result"]
            assert not res.get("isError"), res
            out = res["structuredContent"]["result"]
            return out["data"] if native else out
        xq = xref_query()
        sid = call_session(11, {"action":"create","mappings":xq["mappings"]})["sessionId"]
        half = len(xq["resources"]) // 2
        call_session(12, {"action":"ingest","sessionId":sid,"resources":xq["resources"][:half]})
        call_session(13, {"action":"ingest","sessionId":sid,"resources":xq["resources"][half:]})
        sq = call_session(14, {"action":"query","sessionId":sid,"symbol":"BenchMid"})
        assert {row["access"] for row in sq["page"]["items"]} == {"declaration","read","write","binding"}
        simp = call_session(15, {"action":"impact","sessionId":sid,"symbol":"BenchMid"})
        assert simp["counts"]["hmiBindings"] >= 1
        audit = call_session(16, {"sessionId":sid, "ioCsv":"Name,Address,Type\nBenchMid,%MW112,Int"}, "io_table_audit_v16")
        assert audit["plcDeclaredCount"] > 0 and audit["counts"]["missingInPlcDeclarations"] == 0
        assert call_session(17, {"sessionId":sid}, "production_safety_audit_v16")["sessionId"] == sid
        assert call_session(18, {"action":"close","sessionId":sid})["closed"]
        print("Verified TLS MCP call, four reference roles, sharded xref session, five denied calls",flush=True)
    finally:
        proc.stdin.close()
        try:
            proc.wait(timeout=15)
        except subprocess.TimeoutExpired:
            proc.terminate()
            proc.wait(timeout=5)
            raise
        proc.stdout.close()
        assert proc.returncode == 0, "Bridge client failed to shut down cleanly."


class BridgeChecks(unittest.TestCase):
    def test_missing_explicit_openssl_can_retry_without_a_partial_directory(self):
        with tempfile.TemporaryDirectory() as temp:
            destination = Path(temp) / "new key"
            with self.assertRaisesRegex(FileNotFoundError, "--openssl"):
                bridge.init(destination, str(Path(temp) / "missing-tool.exe"))
            self.assertFalse(destination.exists())
            with mock.patch.object(bridge, "_create_credentials") as create:
                bridge.init(destination, sys.executable)
                create.assert_called_once()
            self.assertTrue(destination.is_dir())

    def test_failed_generation_rolls_back_just_the_new_files(self):
        def fail(folder, executable):
            (folder / "server.key").write_bytes(b"partial")
            (folder / "server.crt").touch()
            raise subprocess.CalledProcessError(1, executable)

        with tempfile.TemporaryDirectory() as temp:
            destination = Path(temp) / "keys"
            with mock.patch.object(bridge, "_create_credentials", side_effect=fail):
                with self.assertRaises(subprocess.CalledProcessError):
                    bridge.init(destination, sys.executable)
            self.assertFalse(destination.exists())
            destination.mkdir()
            (destination / "token").write_bytes(b"keep")
            with self.assertRaisesRegex(FileExistsError, "--directory"):
                bridge.init(destination, sys.executable)
            self.assertEqual((destination / "token").read_bytes(), b"keep")

    def test_failed_init_preserves_unrelated_files(self):
        def fail(folder, executable):
            (folder / "note").write_bytes(b"untouched")
            (folder / "server.key").touch()
            raise OSError("fixture")

        with tempfile.TemporaryDirectory() as temp:
            destination = Path(temp) / "keys"
            with mock.patch.object(bridge, "_create_credentials", side_effect=fail):
                with self.assertRaisesRegex(OSError, "fixture"):
                    bridge.init(destination, sys.executable)
            self.assertEqual((destination / "note").read_bytes(), b"untouched")
            self.assertFalse((destination / "server.key").exists())

    def test_address_and_framing(self):
        for value in ["0.0.0.0","::","127.0.0.1:1","224.0.0.1","8.8.8.8","localhost"]:
            with self.assertRaises(ValueError):
                bridge.endpoint(value)
        for text in [b'[]\n', b'{"jsonrpc":"2.0","method":"ping","Method":"write"}\n', b'{"jsonrpc":"2.0"}']:
            with self.assertRaises(ValueError):
                bridge.line(io.BytesIO(text))
        self.assertEqual("192.168.56.2",bridge.endpoint("192.168.56.2"))

    def test_wrong_token_and_untrusted_certificate_then_real_mcp(self):
        with tempfile.TemporaryDirectory(prefix="tia-bridge-") as tmp:
            folder = Path(tmp)/"server"
            bridge.init(folder,OPTIONS.openssl)
            with socket.socket() as tmp_sock:
                tmp_sock.bind(("127.0.0.1",0))
                port=tmp_sock.getsockname()[1]
            shared=[sys.executable,"-X","utf8",str(HERE/"v16_bridge.py")]
            auth=["--cert",str(folder/"server.crt"),"--token",str(folder/"token"),"--port",str(port)]
            cmd=shared+["serve","--bind","127.0.0.1","--peer","127.0.0.1","--key",str(folder/"server.key"),
                        "--package",str(OPTIONS.package.resolve()),"--mode",OPTIONS.mode,"--once"]+auth
            server=subprocess.Popen(cmd,stdout=subprocess.DEVNULL,stderr=subprocess.PIPE,
                                    creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))
            try:
                ready=queue.Queue()
                threading.Thread(target=lambda:ready.put(server.stderr.readline()),daemon=True).start()
                self.assertIn(b"ready",ready.get(timeout=10))
                with socket.create_connection(("127.0.0.1",port),timeout=8) as s:
                    with self.assertRaises(ssl.SSLCertVerificationError):
                        ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT).wrap_socket(s,server_hostname=bridge.NAME)
                trusted=ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
                trusted.load_verify_locations(cafile=str(folder/"server.crt"))
                with socket.create_connection(("127.0.0.1",port),timeout=8) as s:
                    with trusted.wrap_socket(s,server_hostname=bridge.NAME) as secure:
                        with self.assertRaises((ConnectionError,ssl.SSLError)):
                            bridge.authenticate(secure,secrets.token_bytes(32))
                probe(shared+["connect","--host","127.0.0.1"]+auth, OPTIONS.mode=="native")
                self.assertEqual(server.wait(timeout=35),0)
            finally:
                if server.poll() is None:
                    server.terminate()
                    server.wait(timeout=10)
                server.stderr.close()

    def test_once_server_exits_cleanly_after_authenticated_client_rst(self):
        import struct
        with tempfile.TemporaryDirectory(prefix="tia-bridge-rst-") as tmp:
            folder = Path(tmp)/"server"
            bridge.init(folder,OPTIONS.openssl)
            with socket.socket() as tmp_sock:
                tmp_sock.bind(("127.0.0.1",0))
                port=tmp_sock.getsockname()[1]
            shared=[sys.executable,"-X","utf8",str(HERE/"v16_bridge.py")]
            auth=["--cert",str(folder/"server.crt"),"--token",str(folder/"token"),"--port",str(port)]
            cmd=shared+["serve","--bind","127.0.0.1","--peer","127.0.0.1","--key",str(folder/"server.key"),
                        "--package",str(OPTIONS.package.resolve()),"--mode",OPTIONS.mode,"--once"]+auth
            server=subprocess.Popen(cmd,stdout=subprocess.DEVNULL,stderr=subprocess.PIPE,
                                    creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))
            try:
                ready=queue.Queue()
                threading.Thread(target=lambda:ready.put(server.stderr.readline()),daemon=True).start()
                self.assertIn(b"ready",ready.get(timeout=10))
                trusted=ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
                trusted.load_verify_locations(cafile=str(folder/"server.crt"))
                raw = socket.create_connection(("127.0.0.1",port),timeout=8)
                secure = None
                try:
                    secure = trusted.wrap_socket(raw,server_hostname=bridge.NAME)
                    bridge.authenticate(secure,bridge.token(folder/"token"))
                    # 使用 SO_LINGER(1, 0) 强制触发 TCP RST，模拟 QEMU guestfwd 关机重置连接。
                    secure.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("hh", 1, 0))
                    secure.close()
                    raw.close()
                except OSError:
                    if secure is not None:
                        secure.close()
                    raw.close()
                self.assertEqual(server.wait(timeout=35), 0)
            finally:
                if server.poll() is None:
                    server.terminate()
                    server.wait(timeout=10)
                server.stderr.close()


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("package",type=Path)
    parser.add_argument("--mode",choices=["native","offline"],required=True)
    parser.add_argument("--openssl")
    OPTIONS=parser.parse_args()
    unittest.main(argv=[sys.argv[0]],verbosity=2)

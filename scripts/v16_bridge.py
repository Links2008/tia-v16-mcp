"""Opt-in, one-client-at-a-time TLS 1.3 bridge for the V16 MCP stdio packages."""
import argparse
from contextlib import suppress
import hmac
import ipaddress
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import ssl
import subprocess
import sys
import threading

LIMIT = 10 * 1024 * 1024
NAME = "tia-v16-bridge"
OFFLINE = {"siemens_offline_catalog", "siemens_offline_describe", "siemens_offline_analyze"}
NATIVE = {"tia_read_extension"}
READS = {"tia_list_versions", "tia_get_api_capabilities", "tia_list_extensions", "tia_list_processes",
         "tia_attach", "tia_detach", "tia_get_status", "tia_find_module_types", "plc_list_targets",
         "tia_read_device_hardware", "plc_read_object", "plc_read_resource", "plc_inspect_advanced",
         "plc_catalog", "plc_read_context",
         "hmi_list_screens", "hmi_list_screen_items", "hmi_read_unified_object", "hmi_list_text_lists",
         "hmi_read_text_list", "hmi_read_object", "hmi_read_classic_resource", "hmi_inspect_and_manage"}
LOCAL = {"plc": {"static_cross_references_v16", "xref_session_v16", "production_safety_audit_v16",
                 "io_table_audit_v16", "baseline_drift_audit_v16", "build_watch_table_v16", "hardware_network_audit_v16",
                 "lint_scl_v16", "compile_lad_dsl_v16", "build_tag_table_v16", "expand_plc_template_v16",
                 "decompile_lad_to_scl_v16", "build_hmi_from_plc_v16", "generate_plc_docs_v16", "plan_symbol_refactor_v16",
                 "inspect_lad_v16", "inspect_source", "trace_lad_v16", "diagnose_lad_v16", "change_impact_lad_v16"},
         "comfort": {"inspect_template_v16", "inspect_screen_drawing", "inspect_screen_items",
                     "inspect_screen_texts", "inspect_screen_layout", "inspect_behaviors",
                     "inspect_references", "inspect_xml", "analyze_script_triggers",
                     "analyze_hmi_references", "validate_hmi_bindings", "reference_impact"}}


def endpoint(address):
    ip = ipaddress.IPv4Address(address)
    if not any(ip in ipaddress.ip_network(cidr) for cidr in
               ("127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")):
        raise ValueError("Use an explicit loopback or private IPv4 address.")
    return str(ip)


def resolve_openssl(requested=None):
    found = shutil.which("openssl" if requested is None else requested)
    if found:
        return found
    # Git for Windows ships OpenSSL outside the usual PATH. Never replace an explicit selection.
    if requested is None and os.name == "nt":
        for var in ("ProgramW6432", "ProgramFiles"):
            root = os.environ.get(var)
            if root and Path(root).is_absolute():
                bundled = Path(root) / "Git/usr/bin/openssl.exe"
                if bundled.is_file():
                    return str(bundled)
    raise FileNotFoundError("OpenSSL 3 not found. 请使用 --openssl 指定 openssl.exe 的完整路径后重试。")


def init(directory, openssl=None):
    if directory.exists() or directory.is_symlink():
        raise FileExistsError("The bridge directory already exists. 请保留原有证书和令牌，选择新的 --directory。")
    executable = resolve_openssl(openssl)
    directory.mkdir(mode=0o700, parents=True, exist_ok=False)
    try:
        _create_credentials(directory, executable)
    except BaseException:
        # Only remove our generated files inside the directory this call just created.
        # Never recurse into other files or change a pre-existing directory.
        for name in ("server.key", "server.crt", "token"):
            with suppress(OSError):
                (directory / name).unlink()
        with suppress(OSError):
            directory.rmdir()
        raise


def _create_credentials(directory, openssl):
    if os.name == "nt":
        system = Path(os.environ["SystemRoot"]) / "System32"
        import csv
        identity = subprocess.check_output([str(system / "whoami.exe"), "/user", "/fo", "csv", "/nh"])
        sid = next(csv.reader([identity.decode("ascii",errors="replace")]))[1]
        if not sid.startswith("S-1-"):
            raise ValueError("Cannot determine Windows SID.")
        subprocess.run([str(system / "icacls.exe"), str(directory), "/inheritance:r",
                        "/grant:r", "*" + sid + ":(OI)(CI)F"], check=True, stdout=subprocess.DEVNULL)
    subprocess.run([openssl, "req", "-new", "-x509", "-newkey", "rsa:3072", "-nodes",
                    "-sha256", "-days", "90", "-subj", "/CN=" + NAME,
                    "-addext", "subjectAltName=DNS:" + NAME, "-keyout", str(directory / "server.key"),
                    "-out", str(directory / "server.crt")], check=True, timeout=60,
                   stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    key = directory / "server.key"
    key.chmod(0o600)
    token = directory / "token"
    token.write_text(secrets.token_hex(32), encoding="ascii")
    token.chmod(0o600)


def token(path):
    secret = bytes.fromhex(path.read_text("ascii").strip())
    if len(secret) != 32:
        raise ValueError("Expected the generated 32-byte secret.")
    return secret


def exact(sock, size):
    data = bytearray()
    while len(data) < size:
        block = sock.recv(size - len(data))
        if not block:
            raise ConnectionError("Peer disconnected.")
        data.extend(block)
    return bytes(data)


def authenticate(sock, secret, server=False):
    if server:
        challenge = secrets.token_bytes(32)
        sock.sendall(challenge)
    else:
        challenge = exact(sock, 32)
    proof = hmac.digest(secret, b"tia-v16-bridge/1\0" + challenge, "sha256")
    if server:
        if not hmac.compare_digest(proof, exact(sock, 32)):
            raise PermissionError("Invalid client authentication.")
        sock.sendall(b"OK")
    else:
        sock.sendall(proof)
        if exact(sock, 2) != b"OK":
            raise PermissionError("Authentication failed.")


def unique(pairs):
    obj = {}
    seen = set()
    for key, value in pairs:
        if key.casefold() in seen:
            raise ValueError("Duplicate JSON key.")
        seen.add(key.casefold())
        obj[key] = value
    return obj


def line(stream):
    data = stream.readline(LIMIT + 1)
    if not data:
        return None
    if len(data) > LIMIT or not data.endswith(b"\n"):
        raise ValueError("Invalid frame.")
    obj = json.loads(data.decode("utf-8"), object_pairs_hook=unique)
    if not isinstance(obj, dict) or obj.get("jsonrpc") != "2.0":
        raise ValueError("Expected one JSON-RPC 2.0 frame.")
    return obj


def encode(obj):
    data = json.dumps(obj, ensure_ascii=False, separators=(",", ":"), allow_nan=False).encode("utf-8") + b"\n"
    if len(data) > LIMIT:
        raise ValueError("Reply exceeds limit.")
    return data


def allowed(request, tools):
    if "result" in request or "error" in request:
        return False, -32600, "Invalid JSON-RPC request frame."
    method = request.get("method")
    if method in {"initialize", "notifications/initialized", "notifications/cancelled", "ping", "tools/list"}:
        return True, 0, ""
    if method != "tools/call":
        return False, -32601, "Blocked by V16 bridge policy."
    if "id" not in request:
        return False, -32600, "tools/call requires an id."
    params = request.get("params")
    if not isinstance(params, dict):
        return False, -32602, "params must be a JSON object."
    name = params.get("name")
    if not isinstance(name, str) or name not in tools:
        return False, -32601, "Blocked by V16 bridge policy."
    if name != "tia_read_extension":
        return True, 0, ""
    args = params.get("arguments")
    if not isinstance(args, dict):
        return False, -32602, "arguments must be a JSON object."
    module = args.get("module")
    operation = args.get("operation")
    if not isinstance(module, str) or not isinstance(operation, str):
        return False, -32602, "module and operation must be strings."
    if operation in LOCAL.get(module, set()):
        return True, 0, ""
    return False, -32601, "Blocked by V16 bridge policy."


def dispatch(sock, args):
    # Authenticate before launching anything. No executable, paths or launch flags from the peer.
    native = args.mode == "native"
    exe = args.package.resolve() / "server" / "SiemensMCPServer.Mcp.exe"
    flags = ["--tia-version=V16"] if native else ["--offline"]
    if not native and not exe.is_file():  # standalone SDK test host / older offline package
        exe = exe.with_name("SiemensMCPServer.Offline.exe")
        flags = []
    tools = (NATIVE | (READS if args.project_reads else set())) if native else OFFLINE
    child = subprocess.Popen([str(exe)] + flags, cwd=exe.parent,
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                             creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    pending = {}
    lock = threading.Lock()

    def send(packet):
        data = encode(packet)
        with lock:
            sock.sendall(data)

    def responses():
        try:
            while True:
                packet = line(child.stdout)
                if packet is None:
                    break
                if "method" in packet:
                    if packet["method"] == "notifications/progress":
                        send(packet)
                    continue
                with lock:
                    method = pending.pop(packet.get("id"), None)
                if method is None:
                    raise ValueError("Unexpected reply.")
                if method == "tools/list" and "result" in packet:
                    result = packet["result"]
                    result["tools"] = [tool for tool in result["tools"] if tool["name"] in tools]
                if method == "initialize" and "result" in packet:
                    result = packet["result"]
                    result["capabilities"] = {"tools": {}}
                    result["instructions"] = (
                        "Read-only TLS bridge (native). Use tia_read_extension with module=plc for static_cross_references_v16, xref_session_v16, production_safety_audit_v16, io_table_audit_v16, baseline_drift_audit_v16, inspect_lad_v16, trace_lad_v16, diagnose_lad_v16, and change_impact_lad_v16."
                        if native else
                        "Read-only TLS bridge (offline). Call siemens_offline_catalog, siemens_offline_describe, then siemens_offline_analyze (including production_safety_audit_v16, io_table_audit_v16, baseline_drift_audit_v16, and xref_session_v16)."
                    )
                try:
                    send(packet)
                except ValueError:
                    rid_reply = packet.get("id")
                    if rid_reply is not None:
                        send({"jsonrpc": "2.0", "id": rid_reply, "error": {"code": -32000, "message": "Response exceeds the 10 MiB TLS bridge frame limit; reduce page size or pass includeInspection=false."}})
        except (OSError, ValueError, TypeError, RecursionError):
            pass
        finally:
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass

    output = threading.Thread(target=responses, daemon=True)
    output.start()
    try:
        with sock.makefile("rb") as incoming:
            while True:
                packet = line(incoming)
                if packet is None:
                    break
                rid = packet.get("id")
                if "id" in packet and type(rid) not in (str, int):
                    raise ValueError("Invalid request ID.")
                ok, err_code, err_msg = allowed(packet, tools)
                if not ok:
                    if rid is not None:
                        send({"jsonrpc": "2.0", "id": rid, "error": {"code": err_code, "message": err_msg}})
                    continue
                frame = encode(packet)
                # 离线宿主单帧硬上限为 8 MiB，在桥接层拦截避免冲断底层子进程 stdio 管道。
                if not native and len(frame) > 8 * 1024 * 1024:
                    if rid is not None:
                        send({"jsonrpc": "2.0", "id": rid, "error": {"code": -32600, "message": "Frame exceeds offline 8 MiB limit."}})
                    continue
                if rid is not None:
                    with lock:
                        if len(pending) >= 32 or rid in pending:
                            raise ValueError("Too many requests or duplicate request ID.")
                        pending[rid] = packet["method"]
                child.stdin.write(frame)
                child.stdin.flush()
    finally:
        try:
            child.stdin.close()
        except BrokenPipeError:
            pass
        try:
            child.wait(timeout=25)
        except subprocess.TimeoutExpired:
            child.terminate()
            child.wait(timeout=10)
        output.join(3)
        child.stdout.close()


def serve(args):
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_3
    context.load_cert_chain(str(args.cert), str(args.key))
    secret = token(args.token)
    with socket.socket() as listener:
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        listener.bind((args.bind, args.port))
        listener.listen(2)
        print("ready", listener.getsockname()[1], file=sys.stderr, flush=True)
        while True:
            stream, peer = listener.accept()
            with stream:
                if peer[0] != args.peer:
                    continue
                authenticated = False
                try:
                    stream.settimeout(25)
                    with context.wrap_socket(stream, server_side=True) as secure:
                        authenticate(secure, secret, server=True)
                        authenticated = True
                        secure.settimeout(args.idle)
                        dispatch(secure, args)
                except (ValueError, TypeError, KeyError, AttributeError, OSError, RecursionError):
                    print("Session rejected or disconnected.", file=sys.stderr, flush=True)
                finally:
                    # 只要会话已完成认证，即便对端通过 RST 强制断开（如 QEMU 关机），--once 也应干净退出。
                    if authenticated and args.once:
                        return


def connect(args):
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.minimum_version = ssl.TLSVersion.TLSv1_3
    context.load_verify_locations(cafile=str(args.cert))
    pinned = ssl.PEM_cert_to_DER_cert(args.cert.read_text("ascii"))
    with socket.create_connection((args.host,args.port), timeout=20) as raw:
        with context.wrap_socket(raw,server_hostname=NAME) as secure:
            if not hmac.compare_digest(pinned,secure.getpeercert(binary_form=True)):
                raise ssl.SSLError("Server pin mismatch.")
            authenticate(secure, token(args.token))
            secure.settimeout(args.idle)
            eof = threading.Event()
            pending_lock = threading.Lock()
            pending_ids = set()

            def close_transport():
                try:
                    secure.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass

            def outgoing():
                try:
                    with os.fdopen(os.dup(sys.stdin.fileno()), "rb", buffering=65536) as reader:
                        while True:
                            packet = line(reader)
                            if packet is None:
                                eof.set()
                                break
                            rid = packet.get("id")
                            if rid is not None and "method" in packet:
                                with pending_lock:
                                    pending_ids.add(rid)
                            secure.sendall(encode(packet))
                except (ValueError, OSError):
                    eof.set()
                    close_transport()
                    return
                # 仅在没有未收完的在途响应时立刻关闭连接，避免流水线客户端关闭 stdin 撕毁尾包。
                with pending_lock:
                    no_pending = len(pending_ids) == 0
                if no_pending:
                    close_transport()
            threading.Thread(target=outgoing,daemon=True).start()
            try:
                with secure.makefile("rb") as reader:
                    while True:
                        packet = line(reader)
                        if packet is None:
                            break
                        sys.stdout.buffer.write(encode(packet))
                        sys.stdout.buffer.flush()
                        rid = packet.get("id")
                        if rid is not None and ("result" in packet or "error" in packet):
                            with pending_lock:
                                pending_ids.discard(rid)
                                done = eof.is_set() and len(pending_ids) == 0
                            if done:
                                close_transport()
                                break
            except OSError:
                if not eof.is_set():
                    raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_subparsers(dest="command", required=True)
    setup = modes.add_parser("init")
    setup.add_argument("--directory", type=Path, required=True)
    setup.add_argument("--openssl", help="OpenSSL 3 executable. Defaults to PATH or Git for Windows.")
    server = modes.add_parser("serve")
    client = modes.add_parser("connect")
    for p in [server,client]:
        p.add_argument("--cert", type=Path, required=True)
        p.add_argument("--token", type=Path, required=True)
        p.add_argument("--port", type=int, required=True)
        p.add_argument("--idle", type=int, default=300)
    server.add_argument("--bind", type=endpoint, required=True)
    server.add_argument("--peer", type=endpoint, required=True)
    server.add_argument("--key", type=Path, required=True)
    server.add_argument("--package", type=Path, required=True)
    server.add_argument("--mode", choices=["native","offline"],required=True)
    server.add_argument("--once", action="store_true")
    server.add_argument("--project-reads", action="store_true")
    client.add_argument("--host", type=endpoint, required=True)
    args = parser.parse_args()
    if args.command == "init":
        try:
            init(args.directory, args.openssl)
        except (OSError, ValueError) as ex:
            parser.error(str(ex))
        except subprocess.SubprocessError:
            parser.error("Bridge initialization failed. 请检查目录权限和 OpenSSL 3 路径，使用 --openssl 指定可执行文件。")
        return
    if not 1<=args.port<=65535 or not 10<=args.idle<=3600:
        parser.error("Use port 1..65535 and timeout 10..3600.")
    if args.command=="serve":
        serve(args)
    else:
        connect(args)


if __name__ == "__main__":
    main()

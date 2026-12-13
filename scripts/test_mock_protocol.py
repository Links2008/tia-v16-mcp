"""通过真实 MCP stdio 验证模拟后端；全部工程和合成 XML 仅存在于测试工作区。"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import queue
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from urllib.parse import unquote
import xml.etree.ElementTree as ET

from test_v16_protocol import LAD, SCREEN, TABLE

EXE = None
ARTIFACT_ROOT = None
CALLS = []
PROCESSES = []


class MockClient:
    def __init__(self, workspace, allow_writes=True, panel=None):
        command = [str(EXE), "--mock", "--workspace", str(workspace)]
        if panel is not None:
            command.extend(["--panel", panel])
        if allow_writes:
            command.append("--allow-writes")
        self.process = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
        PROCESSES.append(self.process.pid)
        self.messages, self.stderr, self.next_id = queue.Queue(), [], 0
        self.closed = False

        def read():
            try:
                for line in self.process.stdout:
                    self.messages.put(json.loads(line))
            except Exception as error:
                self.messages.put(error)
            finally:
                self.messages.put(None)

        threading.Thread(target=read, daemon=True).start()
        threading.Thread(target=lambda: self.stderr.extend(self.process.stderr), daemon=True).start()
        try:
            initialized = self.send("initialize", {"protocolVersion": "2025-11-25", "capabilities": {},
                "clientInfo": {"name": "v16-mock-end-to-end", "version": "1.0"}})
            assert "mock" in initialized["serverInfo"]["name"].lower(), initialized
            self.send("notifications/initialized", {}, notification=True)
        except Exception:
            try:
                self.close()
            except Exception:
                pass
            raise

    def send(self, method, params, notification=False):
        started = time.monotonic()
        self.next_id += 1
        packet = {"jsonrpc": "2.0", "method": method, "params": params}
        if not notification:
            packet["id"] = self.next_id
        self.process.stdin.write((json.dumps(packet, ensure_ascii=False) + "\n").encode("utf-8"))
        self.process.stdin.flush()
        if notification:
            return None
        deadline = time.monotonic() + 30
        while True:
            try:
                message = self.messages.get(timeout=max(.01, deadline - time.monotonic()))
            except queue.Empty:
                raise AssertionError("模拟 MCP 响应超时：" + b"".join(self.stderr).decode("utf-8", "replace"))
            if isinstance(message, Exception):
                raise message
            if message is None:
                raise AssertionError("模拟 MCP 提前关闭：" + b"".join(self.stderr).decode("utf-8", "replace"))
            if message.get("id") == self.next_id:
                result = message.get("result", {"isError": True, "content": [{"text": json.dumps(message.get("error"), ensure_ascii=False)}]})
                if method == "tools/call":
                    CALLS.append({"pid": self.process.pid, "tool": params["name"], "isError": bool(result.get("isError")),
                        "roundTripSeconds": round(time.monotonic() - started, 6)})
                return result

    def raw(self, name, **arguments):
        result = self.send("tools/call", {"name": name, "arguments": arguments})
        if not result.get("isError"):
            envelope = result["structuredContent"]["result"]
            assert envelope["backend"] == "mock" and envelope["simulation"] is True, envelope
            assert envelope["nativeCompileVerified"] is False, envelope
        return result

    def call(self, name, **arguments):
        reply = self.raw(name, **arguments)
        assert not reply.get("isError"), reply
        envelope = reply["structuredContent"]["result"]
        assert envelope["backend"] == "mock" and envelope["simulation"] is True, envelope
        assert envelope["nativeCompileVerified"] is False, envelope
        return envelope["data"]

    def close(self):
        if self.closed:
            return
        self.closed = True
        self.process.stdin.close()
        try:
            self.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.process.kill()  # 只结束本测试创建的确切进程。
            self.process.wait(timeout=5)
            raise AssertionError("模拟 MCP 未在 stdin EOF 后退出")
        finally:
            self.process.stdout.close()
            self.process.stderr.close()
        assert self.process.returncode == 0, (self.process.returncode, self.stderr)


class MockProtocolTests(unittest.TestCase):
    def setUp(self):
        self.scratch = tempfile.TemporaryDirectory(prefix="mock-protocol-", dir=ARTIFACT_ROOT)
        self.addCleanup(self.scratch.cleanup)
        self.workspace = Path(self.scratch.name) / "model"
        self.workspace.mkdir()
        self.clients = []
        self.client = self.start()
        self.attach()

    def start(self, allow_writes=True):
        client = MockClient(self.workspace, allow_writes)
        self.clients.append(client)
        self.addCleanup(client.close)
        return client

    def attach(self):
        processes = self.client.call("tia_list_processes")
        self.assertEqual(1, len(processes))
        selected = processes[0]
        self.project_path = selected["projectPath"]
        self.assertTrue(Path(self.project_path).resolve().is_relative_to(self.workspace.resolve()))
        self.assertTrue(self.project_path.endswith(".json"), self.project_path)
        status = self.client.call("tia_attach", processId=selected["processId"], expectedProjectPath=self.project_path)
        self.assertTrue(status["attached"])
        self.hmi_id = status["hmis"][0]["hmiId"]
        self.plc_id = self.client.call("plc_list_targets")["plcs"][0]["plcId"]

    def read(self, family, path=""):
        key = "plcId" if family == "plc" else "hmiId"
        return self.client.call(family + "_read_object", **{key: self.plc_id if family == "plc" else self.hmi_id, "path": path})

    def find_path(self, family, final_component):
        pending, visited = [""], set()
        while pending and len(visited) < 100:
            path = pending.pop(0)
            if path in visited:
                continue
            visited.add(path)
            for child in self.read(family, path)["state"]["children"]:
                if unquote(child["path"].split("/")[-1]) == final_component:
                    return child["path"]
                pending.append(child["path"])
        self.fail("未从工具返回的子树中发现 " + final_component)

    def extension(self, module, operation, arguments):
        return self.client.call("tia_read_extension", module=module, operation=operation,
            argumentsJson=json.dumps(arguments, ensure_ascii=False))

    def apply(self, family, plan, tool=None):
        result = self.client.call(tool or family + "_apply_object_plan", planId=plan["planId"], candidateSha256=plan["candidateSha256"])
        self.assertEqual("applied", result["state"])
        return result

    def assert_error(self, response, marked=True):
        self.assertTrue(response.get("isError"), response)
        if marked:
            self.assertIn("[模拟]", " ".join(item.get("text", "") for item in response.get("content", [])))

    def build_lad(self, name="FC_ProtocolLad", number=20):
        return self.extension("plc", "build_lad_v16", {"xml": LAD,
            "expectedSha256": hashlib.sha256(LAD.encode()).hexdigest(), "name": name, "number": number,
            "networks": [{"networkId": "A", "symbols": [
                {"accessUid": "21", "expectedComponents": ["Start"], "components": ["StartButton"]},
                {"accessUid": "22", "expectedComponents": ["Motor"], "components": ["MotorRun"]}]}]})

    def import_lad(self, xml, overwrite=False):
        path = self.find_path("plc", "p:Blocks")
        plan = self.client.call("plc_preview_xml_import", plcId=self.plc_id, path=path,
            expectedFingerprint=self.read("plc", path)["fingerprint"], candidateXml=xml, overwrite=overwrite)
        self.apply("plc", plan)
        name = next(child for child in ET.fromstring(xml) if child.tag.startswith("SW.Blocks.")).find("./AttributeList/Name").text
        result = self.client.call("plc_read_resource", plcId=self.plc_id, path=self.find_path("plc", "n:" + name))
        self.assertEqual(name, next(child for child in ET.fromstring(result["xml"]) if child.tag.startswith("SW.Blocks.")).find("./AttributeList/Name").text)
        return result

    def generate_scl(self, source_name, code):
        plan = self.client.call("plc_preview_generate_source", plcId=self.plc_id,
            expectedFingerprint=self.read("plc")["fingerprint"], sourceName=source_name,
            sourceLanguage="SCL", sourceCode=code, allowBlockReplacement=True)
        self.apply("plc", plan)
        return plan

    def inventory(self):
        screens, tables, tags = [], [], []
        for kind, final in (("screen", "p:Screens"), ("table", "p:TagTables")):
            path = self.find_path("hmi", final)
            for child in self.read("hmi", path)["state"]["children"]:
                resource = self.client.call("hmi_read_classic_resource", hmiId=self.hmi_id, path=child["path"])
                node = next(item for item in ET.fromstring(resource["xml"]) if item.tag.startswith("Hmi."))
                name = node.find("./AttributeList/Name").text
                if kind == "screen":
                    screens.append({"name": name, "number": int(node.find("./AttributeList/Number").text)})
                else:
                    tables.append(name)
                    tags.extend(tag.find("./AttributeList/Name").text for tag in node.iter("Hmi.Tag.Tag"))
        return screens, tables, tags

    def build_hmi_package(self):
        # 在已有合成夹具中加入文字控件原型，不把它当作原生 V16 导出。
        screen = ET.fromstring(SCREEN)
        layer = screen.find(".//Hmi.Screen.ScreenLayer/ObjectList")
        layer.append(ET.fromstring('''<Hmi.Screen.Button ID="3" CompositionName="ScreenItems"><AttributeList><Name>PrototypeButton</Name><Left>120</Left><Top>20</Top><Width>100</Width><Height>40</Height></AttributeList><ObjectList><MultilingualText ID="4" CompositionName="Text"><ObjectList><MultilingualTextItem ID="5"><AttributeList><Culture>zh-CN</Culture><Text>启动</Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText></ObjectList></Hmi.Screen.Button>'''))
        screens, tables, tags = self.inventory()
        def edit(path, before, after):
            return {"xPath": path, "expectedValue": before, "newValue": after}
        return self.extension("comfort", "build_screen_package_v16", {
            "templateDeviceType": "TP700 Comfort",
            "target": {"deviceType": "TP700 Comfort", "width": 800, "height": 480,
                "existingScreens": screens, "existingTagTables": tables, "existingTagNames": tags},
            "package": {"resources": [
                {"kind": "screen", "templateXml": ET.tostring(screen, encoding="unicode"), "name": "ProtocolScreen",
                    "keepTemplateMembers": False, "edits": [edit("//Hmi.Screen.Screen/AttributeList/Number", "1", "2")],
                    "members": [{"prototype": "PrototypeField", "name": "ProtocolField", "edits": [edit("//Tag/Name", "PrototypeTag", "ProtocolCount")]},
                        {"prototype": "PrototypeButton", "name": "ProtocolButton"}]},
                {"kind": "tagTable", "templateXml": TABLE.replace("<Name>PLC</Name>", "<Name>PLC_Connection</Name>"),
                    "name": "ProtocolTags", "keepTemplateMembers": False,
                    "members": [{"prototype": "PrototypeTag", "name": "ProtocolCount"}]}],
                "plcSymbols": [{"connection": "PLC_Connection", "symbol": "Counter", "dataType": "Int"}]}})

    def write_package(self, package, name="incoming"):
        destination = self.workspace / name
        destination.mkdir()
        for file in package["files"]:
            target = (destination / file["path"]).resolve()
            self.assertTrue(target.is_relative_to(destination.resolve()))
            data = file["content"].encode("utf-8")
            self.assertEqual(hashlib.sha256(data).hexdigest(), file["sha256"])
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
        return destination

    def import_hmi(self):
        package = self.build_hmi_package()
        self.assertFalse(package["nativeCompileVerified"])
        destination = self.write_package(package)
        plan = self.client.call("hmi_preview_import_bundle", hmiId=self.hmi_id, path="",
            expectedFingerprint=self.read("hmi")["fingerprint"], sourceDirectory=str(destination), overwrite=False)
        self.apply("hmi", plan)
        path = self.find_path("hmi", "n:ProtocolScreen")
        resource = self.client.call("hmi_read_classic_resource", hmiId=self.hmi_id, path=path)
        self.assertIn("ProtocolCount", resource["xml"])
        self.assertIn("ProtocolButton", resource["xml"])
        return path, resource

    def compile_ok(self, family):
        result = self.client.call(family + "_compile", **{family + "Id": self.plc_id if family == "plc" else self.hmi_id})
        self.assertTrue(result["simulation"])
        self.assertFalse(result["nativeCompileVerified"])
        self.assertEqual("Success", result["state"], result)
        self.assertEqual(0, result["errors"], result)
        return result

    def read_screen(self, path):
        return self.client.call("hmi_read_classic_resource", hmiId=self.hmi_id, path=path)

    def preview_extension(self, operation, path, resource, arguments):
        return self.client.call("tia_preview_extension", module="comfort", operation=operation,
            targetId=self.hmi_id, path=path, expectedFingerprint=resource["fingerprint"],
            argumentsJson=json.dumps(arguments, ensure_ascii=False))

    def test_complete_workflow_and_process_restart_persistence(self):
        versions = self.client.call("tia_list_versions")
        self.assertEqual(["V16-MOCK"], versions["compatibleEngineeringVersions"])
        self.assertEqual("V16-MOCK", self.client.call("tia_select_version", version="V16-MOCK")["selectedEngineeringVersion"])
        advertised = {tool["name"] for tool in self.client.send("tools/list", {})["tools"]}
        self.assertTrue({"tia_verify_coupled_scenarios", "hmi_read_interactions", "hmi_preview_interactions",
                         "hmi_apply_interactions", "hmi_verify_scenarios", "tia_verify_scenarios",
                         "tia_export_handover", "tia_verify_handover"} <= advertised)
        self.assertTrue({"tia_attach", "plc_preview_xml_import", "plc_preview_generate_source", "hmi_preview_import_bundle",
            "tia_preview_extension", "tia_save_project", "tia_reopen_project", "tia_detach"} <= advertised)
        modules = self.client.call("tia_list_extensions")["modules"]
        comfort = next(module for module in modules if module["module"] == "comfort")
        previews = {operation["name"] for operation in comfort["operations"] if operation["route"] == "classicXml" and operation["preview"]}
        self.assertTrue({"arrange_screen_items", "edit_screen_texts", "rebind_references"} <= previews)
        generated = self.build_lad()
        readback = self.import_lad(generated["xml"])
        parsed = ET.fromstring(readback["xml"])
        network = parsed.find(".//SW.Blocks.CompileUnit")
        access = next(node for node in network.iter() if node.tag.endswith("}Access")
            and any(item.get("Name") == "StartButton" for item in node.iter()))
        edited = self.extension("plc", "edit_lad_v16", {"xml": readback["xml"],
            "expectedSha256": hashlib.sha256(readback["xml"].encode()).hexdigest(),
            "networks": [{"networkId": network.get("ID"), "symbols": [{"accessUid": access.get("UId"),
                "expectedComponents": ["StartButton"], "components": ["StopButton"]}]}]})
        lad_final = self.import_lad(edited["xml"], overwrite=True)["xml"]
        self.assertIn("StopButton", lad_final)
        code = 'FUNCTION "FC_ProtocolScl" : Void\nBEGIN\n// 初始说明\nEND_FUNCTION'
        self.generate_scl("ProtocolSource", code)
        code = code.replace("初始说明", "修改后的中文说明")
        self.generate_scl("ProtocolSource2", code)
        scl_path = self.find_path("plc", "n:FC_ProtocolScl")
        self.assertEqual(code, self.client.call("plc_read_resource", plcId=self.plc_id, path=scl_path)["sourceCode"])
        screen_path, resource = self.import_hmi()
        layout = self.extension("comfort", "inspect_screen_layout", {"xml": resource["xml"]})
        selection = next(row["selection"] for row in layout["items"] if row["name"] == "ProtocolField")
        plan = self.preview_extension("arrange_screen_items", screen_path, resource,
            {"action": "move", "items": [selection], "deltaX": 25, "deltaY": 10})
        self.apply("hmi", plan, "tia_apply_extension_plan")
        resource = self.read_screen(screen_path)
        self.assertEqual("35", ET.fromstring(resource["xml"]).find(".//Hmi.Screen.IOField/AttributeList/Left").text)
        texts = self.extension("comfort", "inspect_screen_texts", {"xml": resource["xml"], "culture": "zh-CN"})
        text = next(row for row in texts["runs"] if row["text"] == "启动")
        plan = self.preview_extension("edit_screen_texts", screen_path, resource,
            {"edits": [{"selection": text["selection"], "newText": "模拟启动"}]})
        self.apply("hmi", plan, "tia_apply_extension_plan")
        screen_final = self.read_screen(screen_path)["xml"]
        self.assertIn("模拟启动", screen_final)
        self.compile_ok("plc"); self.compile_ok("hmi")
        saved = self.client.call("tia_save_project", expectedProjectPath=self.project_path)
        self.assertTrue(saved["projectSaved"])
        self.assertTrue(Path(self.project_path).is_file())
        self.client.call("tia_reopen_project", expectedProjectPath=self.project_path)
        self.assertEqual(screen_final, self.read_screen(screen_path)["xml"])
        self.client.call("tia_detach"); self.attach()
        self.assertEqual(screen_final, self.read_screen(screen_path)["xml"])
        self.client.close(); self.client = self.start(); self.attach()
        self.assertEqual(screen_final, self.read_screen(self.find_path("hmi", "n:ProtocolScreen"))["xml"])
        self.assertEqual(lad_final, self.client.call("plc_read_resource", plcId=self.plc_id, path=self.find_path("plc", "n:FC_ProtocolLad"))["xml"])
        self.assertEqual(code, self.client.call("plc_read_resource", plcId=self.plc_id, path=self.find_path("plc", "n:FC_ProtocolScl"))["sourceCode"])
        self.assert_error(self.client.raw("tia_apply_extension_plan", planId=plan["planId"], candidateSha256=plan["candidateSha256"]))

    def test_missing_write_flag_blocks_apply_compile_and_save(self):
        self.client.close(); self.client = self.start(allow_writes=False); self.attach()
        before = self.read("plc")["fingerprint"]
        code = 'FUNCTION "ReadonlyProbe" : Void\nBEGIN\nEND_FUNCTION'
        plan = self.client.call("plc_preview_generate_source", plcId=self.plc_id, expectedFingerprint=before,
            sourceName="ReadonlySource", sourceLanguage="SCL", sourceCode=code, allowBlockReplacement=True)
        self.assert_error(self.client.raw("plc_apply_object_plan", planId=plan["planId"], candidateSha256=plan["candidateSha256"]))
        self.assert_error(self.client.raw("plc_compile", plcId=self.plc_id))
        self.assert_error(self.client.raw("hmi_compile", hmiId=self.hmi_id))
        self.assert_error(self.client.raw("tia_save_project", expectedProjectPath=self.project_path))
        self.assertEqual(before, self.read("plc")["fingerprint"])

    def test_stale_fingerprint_and_duplicate_apply_are_rejected(self):
        path = self.find_path("hmi", "n:Main")
        resource = self.read_screen(path)
        old = ET.fromstring(resource["xml"]).find(".//Hmi.Screen.IOField/AttributeList/Left").text
        def preview(delta, fingerprint):
            return self.client.raw("hmi_preview_classic_xml_edits", hmiId=self.hmi_id, path=path,
                expectedFingerprint=fingerprint, edits=[{"xPath": "//Hmi.Screen.IOField/AttributeList/Left",
                    "expectedValue": old, "newValue": str(int(old) + delta)}])
        self.assert_error(preview(1, "0" * 64))
        first_reply, second_reply = preview(1, resource["fingerprint"]), preview(2, resource["fingerprint"])
        self.assertFalse(first_reply.get("isError"), first_reply); self.assertFalse(second_reply.get("isError"), second_reply)
        first, second = first_reply["structuredContent"]["result"]["data"], second_reply["structuredContent"]["result"]["data"]
        self.assert_error(self.client.raw("hmi_apply_classic_xml_edits", planId=first["planId"], candidateSha256="0" * 64))
        self.assertEqual(resource["xml"], self.read_screen(path)["xml"])
        self.apply("hmi", first, "hmi_apply_classic_xml_edits")
        after = self.read_screen(path)
        self.assert_error(self.client.raw("hmi_apply_classic_xml_edits", planId=second["planId"], candidateSha256=second["candidateSha256"]))
        self.assert_error(self.client.raw("hmi_apply_classic_xml_edits", planId=first["planId"], candidateSha256=first["candidateSha256"]))
        self.assertEqual(after["xml"], self.read_screen(path)["xml"])
        self.assertEqual(str(int(old) + 1), ET.fromstring(after["xml"]).find(".//Hmi.Screen.IOField/AttributeList/Left").text)

    def test_bad_binding_is_reported_and_repair_restores_structural_compile(self):
        path, resource = self.import_hmi()
        def change(before, after, snapshot):
            plan = self.client.call("hmi_preview_classic_xml_edits", hmiId=self.hmi_id, path=path,
                expectedFingerprint=snapshot["fingerprint"], edits=[{"xPath": "//Hmi.Screen.IOField/LinkList/Tag/Name",
                    "expectedValue": before, "newValue": after}])
            self.apply("hmi", plan, "hmi_apply_classic_xml_edits")
        change("ProtocolCount", "MissingTag", resource)
        result = self.client.call("hmi_compile", hmiId=self.hmi_id)
        self.assertEqual("Error", result["state"])
        self.assertGreater(result["errors"], 0)
        self.assertFalse(result["nativeCompileVerified"])
        self.assertIn("MissingTag", json.dumps(result["messages"], ensure_ascii=False))
        change("MissingTag", "ProtocolCount", self.read_screen(path))
        self.compile_ok("hmi")

    def test_mixed_invalid_bundle_is_atomic(self):
        package = self.build_hmi_package()
        directory = self.write_package(package, "invalid-bundle")
        index = json.loads((directory / "export-index.json").read_text(encoding="utf-8"))
        screen = next(row for row in index["entries"] if row["nativeType"].endswith("Hmi.Screen.Screen"))
        (directory / screen["sourceDirectory"] / "payload.xml").write_text(
            '<Document><Engineering version="V16"/><Hmi.Screen.Unknown/></Document>', encoding="utf-8")
        before = self.read("hmi")["fingerprint"]
        reply = self.client.raw("hmi_preview_import_bundle", hmiId=self.hmi_id, path="",
            expectedFingerprint=before, sourceDirectory=str(directory), overwrite=False)
        if reply.get("isError"):
            self.assert_error(reply)
        else:
            plan = reply["structuredContent"]["result"]["data"]
            self.assert_error(self.client.raw("hmi_apply_object_plan", planId=plan["planId"], candidateSha256=plan["candidateSha256"]))
        self.assertEqual(before, self.read("hmi")["fingerprint"])
        tables = self.read("hmi", self.find_path("hmi", "p:TagTables"))["state"]["children"]
        self.assertFalse(any(unquote(row["path"].split("/")[-1]) == "n:ProtocolTags" for row in tables))

    def test_external_source_edit_export_reimport_keeps_source_and_block_independent(self):
        source_name, block_name = "ProtocolExternalSource", "FC_ExternalProtocol"
        original = 'FUNCTION "' + block_name + '" : Void\nBEGIN\n// 已生成块的原始内容\nEND_FUNCTION'
        changed = original.replace("已生成块的原始内容", "仅修改外部源，未重新生成块")
        self.generate_scl(source_name, original)
        source_path = self.find_path("plc", "n:" + source_name)
        block_path = self.find_path("plc", "n:" + block_name)
        snapshot = self.read("plc", source_path)
        plan = self.client.call("plc_preview_object_edits", plcId=self.plc_id, path=source_path,
            expectedFingerprint=snapshot["fingerprint"], edits=[{"attribute": "SourceCode", "expectedValue": original, "newValue": changed}])
        self.apply("plc", plan)

        def verify_independent_contents():
            source = self.client.call("plc_read_resource", plcId=self.plc_id, path=source_path)
            block = self.client.call("plc_read_resource", plcId=self.plc_id, path=block_path)
            self.assertEqual(changed, source["sourceCode"])
            self.assertEqual(original, block["sourceCode"])
            source_state = self.read("plc", source_path)["state"]
            self.assertEqual("Siemens.Engineering.SW.ExternalSources.ExternalSource", source_state["nativeType"])
            self.assertEqual(source_name, next(row["value"] for row in source_state["attributes"] if row["name"] == "Name"))

        verify_independent_contents()
        exported = self.client.call("plc_export_objects", plcId=self.plc_id, path="")
        self.assertTrue(exported["complete"])
        self.assertTrue(Path(exported["artifactDirectory"]).resolve().is_relative_to(self.workspace.resolve()))
        plan = self.client.call("plc_preview_import_bundle", plcId=self.plc_id, path="",
            expectedFingerprint=self.read("plc")["fingerprint"], sourceDirectory=exported["artifactDirectory"], overwrite=True)
        self.apply("plc", plan)
        verify_independent_contents()
        self.client.call("tia_save_project", expectedProjectPath=self.project_path)
        self.client.call("tia_reopen_project", expectedProjectPath=self.project_path)
        verify_independent_contents()

    def test_unknown_instruction_operation_and_tool_never_report_success(self):
        self.assert_error(self.client.raw("tia_read_extension", module="comfort", operation="not_implemented", argumentsJson="{}"))
        self.assert_error(self.client.raw("not_a_real_tool"), marked=False)
        self.assert_error(self.client.raw("tia_select_version", version="V999"))
        unknown = self.build_lad(name="UnknownLad", number=22)["xml"].replace('Name="Contact"', 'Name="AlienInstruction"')
        self.assertIn("AlienInstruction", unknown)
        path = self.find_path("plc", "p:Blocks")
        reply = self.client.raw("plc_preview_xml_import", plcId=self.plc_id, path=path,
            expectedFingerprint=self.read("plc", path)["fingerprint"], candidateXml=unknown, overwrite=False)
        if reply.get("isError"):
            self.assert_error(reply)
        else:
            self.apply("plc", reply["structuredContent"]["result"]["data"])
            compiled = self.client.call("plc_compile", plcId=self.plc_id)
            self.assertEqual("Error", compiled["state"])
            self.assertGreater(compiled["errors"], 0)
            self.assertIn("AlienInstruction", json.dumps(compiled["messages"], ensure_ascii=False))

    def test_audit_duplicate_fields_and_error_message_budget(self):
        duplicate = '{"name":"first","name":"second","language":"SCL","code":"FUNCTION X : Void\\nBEGIN\\nEND_FUNCTION","allowBlockReplacement":false}'
        self.assert_error(self.client.raw("tia_read_extension", module="plc", operation="inspect_source", argumentsJson=duplicate))
        response = self.client.raw("plc_read_object", plcId=self.plc_id, path="x" * 9000)
        self.assert_error(response)
        self.assertLessEqual(len(response["content"][0]["text"]), 2048)

    def test_audit_external_save_conflict_preserves_disk_and_can_reload(self):
        self.client.call("tia_save_project", expectedProjectPath=self.project_path)
        path = Path(self.project_path)
        state = json.loads(path.read_text(encoding="utf-8"))
        state["name"] = "外部编辑必须保留"
        external = json.dumps(state, ensure_ascii=False)
        path.write_text(external, encoding="utf-8")
        self.assert_error(self.client.raw("tia_save_project", expectedProjectPath=self.project_path))
        self.assertEqual(external, path.read_text(encoding="utf-8"))
        self.client.call("tia_reopen_project", expectedProjectPath=self.project_path)
        self.client.call("tia_save_project", expectedProjectPath=self.project_path)
        self.assertEqual(state["name"], json.loads(path.read_text(encoding="utf-8"))["name"])

    def test_audit_corrupt_saved_resource_is_not_loaded_or_reset(self):
        self.client.call("tia_save_project", expectedProjectPath=self.project_path)
        self.client.close()
        path = Path(self.project_path)
        state = json.loads(path.read_text(encoding="utf-8"))
        state["resources"][0]["path"] = "p:BlockGroup/p:Blocks/n:ForgedIdentity"
        invalid = json.dumps(state, ensure_ascii=False)
        path.write_text(invalid, encoding="utf-8")
        with self.assertRaises(AssertionError):
            self.start()
        self.assertEqual(invalid, path.read_text(encoding="utf-8"))

    def test_audit_screen_size_and_duplicate_number_fail_before_import(self):
        path = self.find_path("hmi", "p:Screens")
        original = self.read_screen(self.find_path("hmi", "n:Main"))["xml"]
        before = self.read("hmi", path)["fingerprint"]
        for index, (width, number) in enumerate((("1280", "2"), ("800", "1"), ("800", "01"))):
            root = ET.fromstring(original)
            fields = root.find("./Hmi.Screen.Screen/AttributeList")
            fields.find("Name").text = "RejectedScreen"
            fields.find("Width").text = width
            fields.find("Number").text = number
            directory = self.workspace / f"audit-screen-{index}"
            directory.mkdir()
            (directory / "payload.xml").write_text(ET.tostring(root, encoding="unicode"), encoding="utf-8")
            self.assert_error(self.client.raw("hmi_preview_import", hmiId=self.hmi_id, path=path,
                expectedFingerprint=before, sourceDirectory=str(directory), overwrite=False))
            self.assertEqual(before, self.read("hmi", path)["fingerprint"])

    def test_mock_cli_requires_explicit_opt_in(self):
        result = subprocess.run([str(EXE), "--workspace", str(self.workspace / "not-started")],
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0, timeout=15)
        self.assertNotEqual(0, result.returncode)
        self.assertIn(b"--mock", result.stdout + result.stderr)
        self.assertFalse((self.workspace / "not-started").exists())
        relative = subprocess.run([str(EXE), "--mock", "--workspace", "relative-model"], cwd=self.workspace,
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0, timeout=15)
        self.assertNotEqual(0, relative.returncode)
        self.assertFalse((self.workspace / "relative-model").exists())


def main():
    global EXE, ARTIFACT_ROOT
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="真实 stdio 模拟工程回归；不会连接 Siemens 或实体 PLC。")
    parser.add_argument("executable", type=Path)
    parser.add_argument("--artifacts", type=Path, help="临时测试工作区的父目录；结束时删除各临时工程。")
    parser.add_argument("--report", type=Path, help="保存测试摘要与工具调用计数。")
    options = parser.parse_args()
    EXE = options.executable.resolve()
    if not EXE.is_file():
        parser.error("模拟后端可执行文件不存在：" + str(EXE))
    if options.artifacts:
        ARTIFACT_ROOT = options.artifacts.resolve()
        ARTIFACT_ROOT.mkdir(parents=True, exist_ok=True)
    started = time.monotonic()
    result = unittest.TextTestRunner(verbosity=2).run(unittest.defaultTestLoader.loadTestsFromTestCase(MockProtocolTests))
    summary = {"backend": "mock", "simulation": True, "nativeCompileVerified": False,
        "testsRun": result.testsRun, "failures": len(result.failures), "errors": len(result.errors),
        "passed": result.wasSuccessful(), "elapsedSeconds": round(time.monotonic() - started, 3),
        "toolCalls": len(CALLS), "toolRoundTripSeconds": round(sum(row["roundTripSeconds"] for row in CALLS), 3),
        "serverSessions": len(PROCESSES), "screenshots": 0,
        "failureDetails": [{"test": str(test), "details": details} for test, details in result.failures + result.errors],
        "calls": CALLS,
        "scope": "真实进程与 MCP 协议的模拟工程流程；不是 Siemens 原生编译、PLC 扫描执行、HMI 渲染或实体设备验收。"}
    if options.report:
        target = options.report.resolve()
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({key: value for key, value in summary.items() if key not in ("calls", "failureDetails")}, ensure_ascii=False))
    return 0 if result.wasSuccessful() else 1


if __name__ == "__main__":
    raise SystemExit(main())

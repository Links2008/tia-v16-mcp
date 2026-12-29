"""用真实 MCP 进程验证 V16 功能；下列 XML 全部是合成测试数据。"""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import unittest
import xml.etree.ElementTree as ET
import test_offline_protocol as protocol

LAD = """<Document><Engineering version="V16"/><SW.Blocks.FC ID="0"><AttributeList><Name>Template</Name><Number>10</Number><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList><ObjectList><SW.Blocks.CompileUnit ID="A" CompositionName="CompileUnits"><AttributeList><NetworkSource><FlgNet xmlns="http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4"><Parts><Access Scope="GlobalVariable" UId="21"><Symbol><Component Name="Start"/></Symbol></Access><Access Scope="GlobalVariable" UId="22"><Symbol><Component Name="Motor"/></Symbol></Access><Part Name="Contact" UId="23"/><Part Name="Coil" UId="24"/></Parts><Wires><Wire UId="25"><Powerrail/><NameCon UId="23" Name="in"/></Wire><Wire UId="26"><IdentCon UId="21"/><NameCon UId="23" Name="operand"/></Wire><Wire UId="27"><NameCon UId="23" Name="out"/><NameCon UId="24" Name="in"/></Wire><Wire UId="28"><IdentCon UId="22"/><NameCon UId="24" Name="operand"/></Wire></Wires></FlgNet></NetworkSource><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList></SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FC></Document>"""
SCREEN = """<Document><Engineering version="V16"/><Hmi.Screen.Screen ID="0"><AttributeList><Name>PrototypeScreen</Name><Number>1</Number><Width>800</Width><Height>480</Height></AttributeList><ObjectList><Hmi.Screen.ScreenLayer ID="1" CompositionName="Layers"><AttributeList><Name>Layer</Name></AttributeList><ObjectList><Hmi.Screen.IOField ID="2" CompositionName="ScreenItems"><AttributeList><Name>PrototypeField</Name><Left>10</Left><Top>20</Top><Width>80</Width><Height>30</Height></AttributeList><LinkList><Tag TargetID="@OpenLink"><Name>PrototypeTag</Name></Tag></LinkList></Hmi.Screen.IOField></ObjectList></Hmi.Screen.ScreenLayer></ObjectList></Hmi.Screen.Screen></Document>"""
TABLE = """<Document><Engineering version="V16"/><Hmi.Tag.TagTable ID="0"><AttributeList><Name>PrototypeTable</Name></AttributeList><ObjectList><Hmi.Tag.Tag ID="1" CompositionName="Tags"><AttributeList><Name>PrototypeTag</Name><LogicalAddress/></AttributeList><LinkList><Connection TargetID="@OpenLink"><Name>PLC</Name></Connection><ControllerTag TargetID="@OpenLink"><Name>Counter</Name></ControllerTag><DataType TargetID="@OpenLink"><Name>Int</Name></DataType><HmiDataType TargetID="@OpenLink"><Name>Int</Name></HmiDataType></LinkList></Hmi.Tag.Tag></ObjectList></Hmi.Tag.TagTable></Document>"""


class V16ProtocolTests(protocol.OfflineProtocolTests):
    def invoke(self, operation, payload):
        return self.success(self.analyze(json.dumps(payload, ensure_ascii=False), operation))

    def test_xml_transport_reassembles_full_unicode_tables(self):
        def collect(operation, data):
            index, pieces = 0, []
            request = dict(data)
            while True:
                result = self.invoke(operation, dict(request, xmlChunkIndex=index))
                self.assertNotIn("xml", result)
                chunk = result["xmlChunk"]
                part = chunk["text"].encode("utf8")
                self.assertEqual(index, chunk["index"])
                self.assertEqual(hashlib.sha256(part).hexdigest(), chunk["chunkSha256"])
                self.assertEqual(result["sha256"], request.setdefault("expectedXmlSha256", result["sha256"]))
                pieces.append(part)
                if chunk["nextIndex"] is None:
                    break
                index = chunk["nextIndex"]
                self.assertEqual(len(pieces), index)
                self.assertLess(index, 32)
            self.assertEqual(len(pieces), chunk["count"])
            self.assertGreater(len(pieces), 1)
            xml = b"".join(pieces)
            self.assertEqual(len(xml), chunk["totalUtf8Bytes"])
            self.assertEqual(request["expectedXmlSha256"], hashlib.sha256(xml).hexdigest())
            return ET.fromstring(xml)

        data = dict(tableName="Signals", tags=[
            dict(name=f"Point{i}", address=f"%MW{2*i}", dataType="Int", comment="测试🚈\r\n&<>" * 12)
            for i in range(1024)])
        self.error(self.analyze(json.dumps(data), "build_tag_table_v16"), "xmlChunkIndex")
        tags = list(collect("build_tag_table_v16", data).iter("SW.Tags.PlcTag"))
        self.assertEqual(1024, len(tags))
        self.assertEqual("Point1023", tags[-1].findtext("AttributeList/Name"))
        watch = dict(tableName="W", entries=[dict(name=f'"Point{i}"', comment="中文" * 100) for i in range(512)])
        self.assertEqual(512, len(list(collect("build_watch_table_v16", watch).iter(
            "SW.WatchAndForceTables.PlcWatchTableEntry"))))

    def test_256_devices_have_complete_sources_tags_and_watches(self):
        op = "expand_plc_template_v16"
        data = dict(pattern="device_array", groupName="LineA", devices=[
            dict(name=f"D{i}", diRun=f"M{i}.0", diFault=f"M{i}.1", doCmd=f"M{i}.2") for i in range(256)])
        self.error(self.analyze(json.dumps(data), op), "outputPart")
        sources = self.invoke(op, dict(data, outputPart="sources"))
        self.assertEqual(768, sources["tagCount"])
        self.assertIn("D255", sources["sources"][-1]["code"])
        names = []
        for index in range(2):
            watch = self.invoke(op, dict(data, outputPart="watchEntries", watchPageIndex=index))
            self.assertEqual(512, len(watch["watchEntries"]))
            self.assertEqual(index == 0, watch["watchPage"]["hasMore"])
            rebuilt = self.invoke("build_watch_table_v16",
                                  dict(tableName=watch["watchTableName"], entries=watch["watchEntries"], xmlChunkIndex=0))
            direct = self.invoke(op, dict(data, outputPart="watchTableXml", watchPageIndex=index, xmlChunkIndex=0))
            self.assertEqual(direct["sha256"], rebuilt["sha256"])
            names.extend(x["name"] for x in watch["watchEntries"] if x["kind"] == "tag")
        self.assertEqual(768, len(set(names)))
        self.assertIn('"DB_LineA_Data".D255.CmdOut', names)

    def test_document_pages_pin_the_snapshot(self):
        op = "generate_plc_docs_v16"
        table = self.invoke("build_tag_table_v16",
                            dict(tableName="Main", csv="\n".join(f"Item{i:03d},M{i}.0" for i in range(37))))
        request = dict(resources=[dict(deviceId="CPU", path="T.xml", xml=table["xml"])],
                       projectName="Line & <test>", includeHtml=True, maxTableRows=10)
        found = []
        while True:
            result = self.invoke(op, request)
            self.assertEqual(37, result["summary"]["ioTagCount"])
            self.assertEqual(result["selectionSha256"], request.setdefault("expectedSelectionSha256", result["selectionSha256"]))
            html = result["html"]
            self.assertNotIn("<test>", html)
            self.assertNotIn("<pre>", html)
            self.assertIn("<thead>", html)
            self.assertIn('aria-labelledby="tags"', html)
            self.assertIn('href="#start"', html)
            self.assertIn('id="start"', html)
            self.assertNotIn("<script", html.lower())
            found.extend(t for t in html.split("<td>") if t.startswith("Item"))
            if not result["page"]["hasMore"]:
                break
            request["offset"] = result["page"]["nextOffset"]
            self.assertLess(request["offset"], 37)
        self.assertEqual([f"Item{i:03d}" for i in range(37)], sorted(v.split("<")[0] for v in found))
        request["resources"][0]["path"] = "Other.xml"
        self.error(self.analyze(json.dumps(request), op), "expectedSelectionSha256")

    def test_live_evidence_replay_is_separate_from_cpu_or_safety_acceptance(self):
        folder = Path(__file__).resolve().parents[1] / "docs/v16"
        report = json.loads((folder / "validation-1.3.0.json").read_text("utf-8"))
        evidence = json.loads((folder / "cpu-matrix.json").read_text("utf-8"))["items"]
        known = {"OrderNumber:" + r["orderNumber"] + "/" + r["firmware"] for r in evidence
                 if r["engineering"] == "failsafe" or r["simulation"] == "firmware_ineligible"}
        self.assertEqual(49, len(known))
        self.assertEqual(49, len(report["items"]))
        self.assertEqual(known, {r["typeIdentifier"] for r in report["items"]})
        inputs = Path(__file__).parent / "fixtures/v16/field/cpu"
        code = (inputs / "Main-logic.scl").read_text(encoding="utf-8-sig")
        xml = (inputs / "CheckNetwork.xml").read_text(encoding="utf-8-sig")
        targets, total, f_count = set(), 0, 0
        for row in report["items"]:
            cpu = row["typeIdentifier"]
            self.assertEqual("not_run", row["originalSimulation"])
            self.assertTrue(row["archiveRetrieved"] and row["reopened"] and row["hardwareMatched"])
            plan = self.invoke("plan_plcsim_v16", {"typeIdentifier": cpu})
            self.assertEqual(row["route"], plan["route"])
            self.assertFalse(plan["runtimeVerified"])
            if row["route"] == "f_read_only":
                f_count += 1
                self.assertTrue(row["failSafeActivation"])
                self.assertTrue(row["sourcePreviewBlocked"] and row["simulationPreviewBlocked"])
                self.assertIsNone(row["simulationObservation"])
                self.assertEqual("blocked", plan["verdict"])
                diagnostic = self.invoke("diagnose_plcsim_v16", {"typeIdentifier": cpu, "stage": "compile",
                                                                  "message": row["diagnostic"]})
                self.assertIn("openness_f_restriction", [d["reason"] for d in diagnostic["findings"]])
                review = self.invoke("review_f_standard_v16", {"typeIdentifier": cpu, "xml": xml})
                self.assertEqual("reviewed_read_only", review["verdict"])
                self.assertEqual(["Coil", "Contact"], review["structure"]["parts"])
                self.assertFalse(review["safetyProgramVerified"])
                continue
            run = row["logicOnly"]
            target = run["typeIdentifier"]
            self.assertNotEqual(cpu, target)
            self.assertEqual(target, plan["logicOnlyTarget"])
            targets.add(target)
            candidate = self.invoke("plan_plcsim_v16", {"typeIdentifier": cpu, "logicOnlyTarget": target,
                "code": code.replace("13040", str(run["expectedCode"])), "xml": xml})
            self.assertEqual("requires_native_compile", candidate["verdict"])
            self.assertTrue(candidate["sourceCompileRequired"] and candidate["separateProjectRequired"])
            result = self.invoke("verify_plcsim_readback_v16", {"typeIdentifier": cpu, "observedTypeIdentifier": target,
                "expectedCode": run["expectedCode"], "samples": run["observations"]})
            self.assertTrue(result["passed"])
            self.assertFalse(result["runtimeVerified"])
            self.assertEqual(["0001", "0001"], result["patterns"])
            total += result["checks"]
        self.assertEqual((12, 168, 28), (len(targets), total, f_count))

    def test_cpu_catalog_matches_published_observations(self):
        path = Path(__file__).resolve().parents[1] / "docs/v16/cpu-matrix.json"
        evidence = json.loads(path.read_text("utf-8"))["items"]
        catalog = self.invoke("cpu_catalog_v16", {})
        self.assertEqual(91, catalog["count"])
        rows = {row["orderNumber"]: row for row in catalog["items"]}
        self.assertEqual(len(rows), len(evidence))
        codes = set()
        for row in evidence:
            actual = rows.pop(row["orderNumber"])
            for field in ("model", "engineering", "simulation", "firmwareOptions"):
                self.assertEqual(row[field], actual[field])
            key = "OrderNumber:" + row["orderNumber"] + "/" + row["firmware"]
            self.assertEqual(key, actual["selectedTypeIdentifier"])
            if row["engineering"] != "passed":
                self.assertIn(row["engineering"], ("failsafe", "redundant"))
                self.assertEqual("not_run", row["simulation"])
                self.assertNotIn("observation", row)
                continue
            self.assertEqual(row["markerBytes"], actual["markerBytes"])
            self.assertEqual(0, row["errors"])
            self.assertEqual(row["markerBytes"], row["probes"]["firstByteRejected"])
            self.assertEqual(row["markerBytes"] - 1, row["probes"]["lastByteAccepted"])
            probes = row["probes"]
            bad = f"%M{probes['firstByteRejected']}.0"
            code = f"a : LInt; b : WString; c : WChar; x := %M{probes['lastByteAccepted']}.0; y := {bad};"
            checked = self.invoke("check_cpu_compatibility_v16", {"typeIdentifier": key, "code": code})
            expected = {"unsupported_data_type:" + name.upper() for name in ("LInt", "WString", "WChar") if not probes[name]}
            expected.add("marker_out_of_range:" + bad)
            self.assertEqual(expected, set(checked["issues"]), key)
            if row["simulation"] == "firmware_ineligible":
                self.assertEqual("S7-1200", actual["family"])
                self.assertIn(row["firmware"], ("V2.2", "V3.0"))
                self.assertNotIn("observation", row)
                continue
            self.assertEqual("passed", row["simulation"])
            self.assertEqual(row["simulationProfile"], actual["simulationProfile"])
            self.assertEqual(row["simulationProfile"], checked["cpu"]["simulationProfile"])
            obs = row["observation"]
            self.assertTrue(obs["benchPass"])
            self.assertEqual(0, obs["downloadErrors"])
            self.assertEqual(2, len(set(obs["benchTicks"])))
            self.assertNotIn(obs["benchCode"], codes)
            codes.add(obs["benchCode"])
        self.assertFalse(rows)
        self.assertEqual(39, len(codes))

    def test_cpu_identification_and_target_checks(self):
        small = "OrderNumber:6ES7 211-1AE40-0XB0/V4.4"
        large = "OrderNumber:6ES7 511-1AK02-0AB0/V2.8"
        rows = self.invoke("cpu_catalog_v16", {"family": "S7-1200", "query": "1211C"})["items"]
        self.assertIn(small, [row["selectedTypeIdentifier"] for row in rows])
        hardware = {"items": [{"classification": "CPU", "typeIdentifier": small}]}
        review = self.invoke("check_cpu_compatibility_v16", {"hardware": hardware, "code": "x : LINT;"})
        self.assertEqual("blocked", review["verdict"])
        self.assertIn("unsupported_data_type:LINT", review["issues"])
        code = 'FUNCTION "Example" : Void\nVAR_TEMP\n x : LInt;\nEND_VAR\nBEGIN\n #x := 1;\nEND_FUNCTION'
        for payload in ({"code": code}, {"files": [{"name": "Example.scl", "language": "SCL", "code": code}]}):
            self.error(self.analyze(json.dumps(dict(payload, targetCpu=small)), "lint_scl_v16"), "unsupported_data_type:LINT")
            result = self.invoke("lint_scl_v16", dict(payload, targetCpu=large))
            self.assertEqual("requires_native_compile", result["cpuReview"]["verdict"])
        digest = hashlib.sha256(LAD.encode()).hexdigest()
        symbols = [{"accessUid": "21", "expectedComponents": ["Start"], "components": ["Enable"]}]
        base = {"xml": LAD, "expectedSha256": digest, "networks": [{"networkId": "A", "symbols": symbols}]}
        for operation, args in [
            ("edit_lad_v16", base),
            ("build_lad_v16", dict(base, name="FC_Test", number=33)),
            ("build_tag_table_v16", {"tableName": "Bench", "tags": [{"name": "Test", "address": "%M0.0", "dataType": "Bool"}]}),
            ("expand_plc_template_v16", {"pattern": "permissive_monitor", "conditions": ["Ready", "Valid"]}),
            ("compile_lad_dsl_v16", {"blockType": "FC", "name": "Sample", "number": 22,
                "interface": {"input": [{"name": "Start", "dataType": "Bool"}], "output": [{"name": "Result", "dataType": "Bool"}]},
                "networks": [{"condition": {"op": "contact", "symbol": "#Start"}, "actions": [{"op": "coil", "symbol": "#Result"}]}]})
        ]:
            with self.subTest(operation=operation):
                description = json.loads(self.call("siemens_offline_describe", operation=operation)["content"][0]["text"])
                self.assertIn("targetCpu", description["inputSchema"]["properties"])
                result = self.invoke(operation, dict(args, targetCpu=small))
                self.assertEqual(small, result["cpuReview"]["cpu"]["typeIdentifier"])
                self.assertFalse(result["cpuReview"]["nativeCompileVerified"])
                self.error(self.analyze(json.dumps(dict(args, targetCpu="S7-1200")), operation), "unknown_cpu_or_firmware")

    def test_second_batch_templates_over_stdio(self):
        files = sorted((Path(__file__).parent / "fixtures/v16/lad").glob("*.xml"))
        self.assertEqual(18, len(files))
        for file in files:
            with self.subTest(template=file.name):
                xml = file.read_text(encoding="utf-8-sig")
                before = self.invoke("inspect_lad_v16", {"xml": xml})
                net, = before["networks"]
                self.assertTrue(net["templateEditable"])
                change = {"networkId": net["networkId"], "texts": [
                    {"field": "Title", "culture": "zh-CN", "expectedText": "", "text": "测试 " + file.stem}]}
                if file.stem == "Array":
                    index, = net["indices"]
                    change["indices"] = [{**index, "expectedValue": index["value"], "value": 2}]
                edited = self.invoke("edit_lad_v16", {"xml": xml, "expectedSha256": before["sha256"],
                    "networks": [change], "declarations": [
                        {"action": "add", "section": "Temp", "name": "SampleValue", "dataType": "DInt"}]})
                self.assertFalse(edited["nativeCompileVerified"])
                self.assertEqual("测试 " + file.stem, edited["inspection"]["networks"][0]["texts"][0]["text"])
                self.assertIn("SampleValue", edited["xml"])
                if file.stem == "Array":
                    self.assertEqual(2, edited["inspection"]["networks"][0]["indices"][0]["value"])

    def test_interface_only_changes_require_exact_type_and_reject_used_members(self):
        xml = (Path(__file__).parent / "fixtures/v16/lad/Move.xml").read_text(encoding="utf-8-sig")
        def edit(source, declaration):
            return self.analyze(json.dumps({"xml": source, "expectedSha256": hashlib.sha256(source.encode()).hexdigest(),
                "networks": [], "declarations": [declaration]}), "edit_lad_v16")
        member = {"section": "Temp", "name": "Scratch"}
        first = self.success(edit(xml, {**member, "action": "add", "dataType": "Int"}))["xml"]
        second = self.success(edit(first, {**member, "action": "setType", "expectedDataType": "Int", "dataType": "DInt"}))["xml"]
        self.assertTrue(edit(second, {**member, "action": "remove", "expectedDataType": "Int"}).get("isError"))
        final = self.success(edit(second, {**member, "action": "remove", "expectedDataType": "DInt"}))
        self.assertNotIn("Scratch", final["xml"])
        self.assertTrue(edit(xml, {"action": "remove", "section": "Input", "name": "ValueA",
                                   "expectedDataType": "Int"}).get("isError"))

    def test_field_review_operations_over_stdio(self):
        changed = LAD.replace('Name="Start"', 'Name="Ready"')
        review = self.invoke("compare_lad_networks_v16", {"beforeXml": LAD, "afterXml": changed})
        self.assertIn("[ ] Ready", review["html"])
        raw = {"xml": LAD, "expectedSha256": hashlib.sha256(LAD.encode()).hexdigest(),
               "deviceId": "PLC1", "target": {"components": ["Motor"]},
               "columns": {"start": {"components": ["Start"]}, "motor": {"components": ["Motor"]}},
               "csv": "timeMs,start,motor\n0,0,0\n50,1,0\n100,1,1"}
        trace = self.invoke("replay_lad_trace_v16", raw)
        self.assertEqual(["blocked", "condition_disagrees", "active"],
                         [f["diagnostic"]["status"] for f in trace["frames"]])
        template = self.invoke("expand_plc_template_v16", {"pattern": "permissive_monitor",
                               "conditions": ["Ready", "Available"]})
        bench = template["bench"]
        result = self.invoke("verify_plcsim_cases_v16", {"cases": bench["cases"],
            "expectedPlanSha256": bench["planSha256"], "observations": [
                {"index": 1, "actual": {"AllPresent": True, "FirstMissing": 0}},
                {"index": 2, "actual": {"AllPresent": False, "FirstMissing": 1}},
                {"index": 3, "actual": {"AllPresent": False, "FirstMissing": 2}}]})
        self.assertTrue(result["passed"])
        self.assertFalse(result["runtimeVerified"])

    def test_readme_payload_and_replay_fixture(self):
        base = Path(__file__).resolve().parent / "fixtures" / "v16"
        xml = (base / "Logic_LAD.xml").read_text(encoding="utf-8-sig")
        payload = json.loads((base / "replay.json").read_text(encoding="utf-8"))
        trace = self.invoke("replay_lad_trace_v16", dict(payload, xml=xml,
                            expectedSha256=hashlib.sha256(xml.encode()).hexdigest()))
        self.assertEqual(["blocked", "condition_disagrees", "active", "unknown"],
                         [f["diagnostic"]["status"] for f in trace["frames"]])
        for name in ("README.md", "README.en.md"):
            text = (base.parents[2] / name).read_text(encoding="utf-8-sig")
            example = json.loads(text.split("```json", 1)[1].split("```", 1)[0])
            result = self.success(self.call("siemens_offline_analyze", **example))
            self.assertIn("StartPB", result["xml"])
            self.assertFalse(result["nativeCompileVerified"])

    def test_v16_catalog_describes_all_added_operations(self):
        catalog = json.loads(self.call("siemens_offline_catalog")["content"][0]["text"])
        self.assertEqual("V16", catalog["targetVersion"])
        self.assertEqual(52, len(catalog["operations"]))
        sample = (Path(__file__).parent / "fixtures/v16/Logic_LAD.xml").read_text(encoding="utf-8-sig")
        refs = self.invoke("static_cross_references_v16", {"resources":[{"deviceId":"cpu","path":"Logic_LAD","xml":sample}]})
        self.assertTrue(refs["staticAnalysisOnly"])
        self.assertEqual({"EnableTest":"read", "SampleValid":"read", "Accepted":"write"},
                         {r["symbol"]:r["access"] for r in refs["page"]["items"] if r["language"]=="LAD"})
        for operation in ("plan_plcsim_v16", "review_f_standard_v16", "diagnose_plcsim_v16", "verify_plcsim_readback_v16", "cpu_catalog_v16", "check_cpu_compatibility_v16", "read_io_workbook_v16", "compare_lad_networks_v16", "replay_lad_trace_v16", "verify_plcsim_cases_v16", "inspect_lad_v16", "build_lad_v16", "edit_lad_v16", "inspect_source", "inspect_template_v16", "build_screen_package_v16", "inspect_screen_drawing", "xref_session_v16", "production_safety_audit_v16", "io_table_audit_v16", "baseline_drift_audit_v16", "build_watch_table_v16", "hardware_network_audit_v16", "lint_scl_v16", "compile_lad_dsl_v16", "build_tag_table_v16", "expand_plc_template_v16", "decompile_lad_to_scl_v16", "build_hmi_from_plc_v16", "generate_plc_docs_v16", "plan_symbol_refactor_v16"):
            response = self.call("siemens_offline_describe", operation=operation)
            self.assertFalse(response.get("isError"), response)

    def test_drawing_preview_is_available_through_the_closed_offline_route(self):
        result = self.invoke("inspect_screen_drawing", {"xml": SCREEN, "culture": "zh-CN"})
        self.assertTrue(result["previewAvailable"])
        self.assertFalse(result["nativeRenderVerified"])
        self.assertEqual(hashlib.sha256(SCREEN.encode()).hexdigest(), result["sourceSha256"])
        svg = ET.fromstring(result["svg"])
        self.assertEqual("0 0 800 480", svg.get("viewBox"))
        self.assertFalse(list(svg.iter("{http://www.w3.org/2000/svg}script")))

    def test_static_cross_reference_joins_real_export_shapes(self):
        demo = Path(__file__).parent / "fixtures/v16/crossrefs"
        docs = [{"deviceId": "Panel" if f.stem in ("Screen","Table") else "PLC",
                 "path": f.name, "xml": f.read_text("utf-8-sig")} for f in sorted(demo.glob("*.xml"))]
        query = {"resources": docs, "mappings":[{"plcId":"PLC","hmiId":"Panel","connection":"BenchLink"}],
                 "symbol":"BenchMid"}
        result = self.invoke("static_cross_references_v16", query)
        rows = result["page"]["items"]
        self.assertTrue(result["staticAnalysisOnly"])
        self.assertFalse(result["nativeCrossReference"])
        self.assertEqual({"declaration","read","write","binding"}, {r["access"] for r in rows})
        binding, = [r for r in rows if r["access"] == "binding"]
        self.assertEqual(("TestValue","mapped","%MW112"),(binding["control"],binding["status"],binding["controllerSymbol"]))
        self.assertEqual(4, result["page"]["totalItems"])
        self.assertTrue(self.invoke("static_cross_references_v16", {**query, "maxItems":1})["page"]["hasMore"])
        self.assertFalse(any(r["access"] == "binding" for r in self.invoke("static_cross_references_v16",
                             {**query,"mappings":[]})["page"]["items"]))

    def test_sharded_xref_session_over_stdio(self):
        demo = Path(__file__).parent / "fixtures/v16/crossrefs"
        docs = [{"deviceId": "Panel" if f.stem in ("Screen","Table") else "PLC",
                 "path": f.name, "xml": f.read_text("utf-8-sig")} for f in sorted(demo.glob("*.xml"))]
        created = self.invoke("xref_session_v16", {"action":"create","mappings":[{"plcId":"PLC","hmiId":"Panel","connection":"BenchLink"}]})
        sid = created["sessionId"]
        try:
            mid = len(docs) // 2
            b1 = self.invoke("xref_session_v16", {"action":"ingest","sessionId":sid,"resources":docs[:mid]})
            b2 = self.invoke("xref_session_v16", {"action":"ingest","sessionId":sid,"resources":docs[mid:]})
            self.assertEqual(len(docs), b2["totalResources"])
            queried = self.invoke("xref_session_v16", {"action":"query","sessionId":sid,"symbol":"BenchMid"})
            self.assertEqual({"declaration","read","write","binding"}, {r["access"] for r in queried["page"]["items"]})
            impact = self.invoke("xref_session_v16", {"action":"impact","sessionId":sid,"symbol":"BenchMid"})
            self.assertGreaterEqual(impact["counts"]["hmiBindings"], 1)
            summary = self.invoke("xref_session_v16", {"action":"summary","sessionId":sid})
            self.assertEqual(len(docs), summary["resourceCount"])
        finally:
            self.assertTrue(self.invoke("xref_session_v16", {"action":"close","sessionId":sid})["closed"])

    def test_lad_generation_edit_and_stale_hash_over_real_stdio(self):
        inspected = self.invoke("inspect_lad_v16", {"xml": LAD})
        self.assertFalse(inspected["nativeCompileVerified"])
        payload = {"xml": LAD, "expectedSha256": hashlib.sha256(LAD.encode()).hexdigest(), "name": "FC_Demo", "number": 20,
                   "networks": [{"networkId": "A", "symbols": [{"accessUid": "21", "expectedComponents": ["Start"], "components": ["启动"]}]}]}
        result = self.invoke("build_lad_v16", payload)
        self.assertEqual("FC_Demo", ET.fromstring(result["xml"]).find("./SW.Blocks.FC/AttributeList/Name").text)
        self.assertIn("启动", result["xml"])
        self.assertEqual(hashlib.sha256(result["xml"].encode()).hexdigest(), result["sha256"])
        self.assertFalse(result["nativeCompileVerified"])
        edit = {"xml": LAD, "expectedSha256": "0" * 64, "networks": [{"networkId": "A"}]}
        self.error(self.analyze(json.dumps(edit), "edit_lad_v16"), "已变化")

    def test_scl_read_only_check_does_not_require_replacement(self):
        code = 'FUNCTION "FC_Demo" : Void\nBEGIN\n// 中文代码说明\nEND_FUNCTION'
        result = self.invoke("inspect_source", {"name": "Demo", "language": "SCL", "code": code, "allowBlockReplacement": False})
        self.assertEqual(code, result["source"]["code"])
        self.assertFalse(result["source"]["allowBlockReplacement"])

    def test_hmi_package_and_wrong_version_over_real_stdio(self):
        def edit(path, before, after):
            return {"xPath": path, "expectedValue": before, "newValue": after}
        device = "TP700 Comfort / 6AV2124-0GC01-0AX0"
        payload = {"templateDeviceType": device,
            "target": {"deviceType": device, "width": 800, "height": 480, "existingScreens": [], "existingTagTables": [], "existingTagNames": []},
            "package": {"resources": [
                {"kind": "screen", "templateXml": SCREEN, "name": "操作画面", "keepTemplateMembers": False,
                 "edits": [edit("//Hmi.Screen.Screen/AttributeList/Number", "1", "2")],
                 "members": [{"prototype": "PrototypeField", "name": "计数显示", "edits": [edit("//Tag/Name", "PrototypeTag", "Count")]}],
                 "grids": [{"names": ["计数显示"], "grid": {"region": {"left": 24, "top": 40, "width": 200, "height": 100}}}]},
                {"kind": "tagTable", "templateXml": TABLE, "name": "运行变量", "keepTemplateMembers": False,
                 "members": [{"prototype": "PrototypeTag", "name": "Count"}]}],
                "plcSymbols": [{"connection": "PLC", "symbol": "Counter", "dataType": "Int"}]}}
        result = self.invoke("build_screen_package_v16", payload)
        self.assertEqual("tia-comfort-package-v1", result["format"])
        self.assertFalse(result["nativeCompileVerified"])
        self.assertFalse(result["nativeImportAccepted"])
        for file in result["files"]:
            self.assertEqual(hashlib.sha256(file["content"].encode()).hexdigest(), file["sha256"])
        invalid = {"xml": SCREEN.replace('version="V16"', 'version="V17"'), "declaredDeviceType": device}
        self.error(self.analyze(json.dumps(invalid), "inspect_template_v16"), "V16")


class CombinedPackageTests(unittest.TestCase):
    def test_single_payload(self):
        root = protocol.EXE.parent
        binaries = [p for p in root.rglob("*") if p.suffix.lower() in {".dll", ".exe"}]
        self.assertEqual({p.name for p in binaries if p.suffix.lower() == ".exe"},
                         {"SiemensMCPServer.Mcp.exe", "SiemensMCPServer.ExtensionWorker.exe"})
        self.assertFalse(any(p.name.lower().startswith("siemens.engineering") for p in binaries))
        self.assertFalse((root / "coreclr.dll").exists())
        self.assertEqual(len(binaries), len({hashlib.sha256(p.read_bytes()).digest() for p in binaries}))
        registry = json.loads((root / "extensions/active.json").read_text("utf-8-sig"))
        self.assertEqual(registry, {name: "shared/" + name for name in ("plc", "comfort", "project")})

    def test_reject_mixed_profiles(self):
        for arg in ("--allow-writes", "--tia-version=V16"):
            result = subprocess.run([str(protocol.EXE), "--offline", arg], input=b"",
                                    capture_output=True, timeout=15, creationflags=subprocess.CREATE_NO_WINDOW)
            self.assertEqual(result.returncode, 1)
            self.assertIn(b"--offline cannot be combined", result.stderr)
            self.assertEqual(result.stdout, b"")


def load_tests(loader, tests, pattern):
    suite = loader.loadTestsFromTestCase(V16ProtocolTests)
    if protocol.EXE and protocol.EXE.name.lower() == "siemensmcpserver.mcp.exe":
        suite.addTests(loader.loadTestsFromTestCase(CombinedPackageTests))
    return suite


if __name__ == "__main__":
    protocol.EXE = Path(sys.argv.pop(1)).resolve()
    unittest.main(verbosity=2)

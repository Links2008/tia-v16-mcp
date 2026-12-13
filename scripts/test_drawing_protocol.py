"""验证真实 MCP 的画面网格生成、诊断、编辑、预览及版本交接。"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import shutil
import time
import xml.etree.ElementTree as ET
import test_mock_protocol as protocol


def template(source):
    document = ET.fromstring(source)
    screen = document.find("Hmi.Screen.Screen")
    screen.find("AttributeList/Name").text = "DrawingTemplate"
    screen.find("AttributeList/Number").text = "2"
    screen.find("AttributeList/BackColor").text = "239,243,247"
    layer = screen.find("ObjectList/Hmi.Screen.ScreenLayer/ObjectList")
    layer.clear()
    next_id = 2

    def item(kind, name, bounds, text=None, background=None, foreground="33,49,61", tag=None):
        nonlocal next_id
        node = ET.SubElement(layer, "Hmi.Screen." + kind, ID=f"{next_id:X}", CompositionName="ScreenItems")
        next_id += 1
        attributes = ET.SubElement(node, "AttributeList")
        fields = dict(zip(["Left", "Top", "Width", "Height"], bounds))
        fields["Name"] = name
        if text is not None:
            fields["Text"] = text
        if background is not None:
            fields["BackColor"] = background
        fields["ForeColor"] = foreground
        for key, value in fields.items():
            ET.SubElement(attributes, key).text = str(value)
        if tag:
            link = ET.SubElement(ET.SubElement(node, "LinkList"), "Tag", TargetID="@OpenLink")
            ET.SubElement(link, "Name").text = tag
        return node

    item("Rectangle", "FeedbackPanel", (24, 116, 456, 260), background="249,251,252")
    item("Rectangle", "CommandPanel", (500, 116, 276, 260), background="249,251,252")
    item("TextField", "Title", (24, 14, 430, 48), "循环泵组")
    item("TextField", "Subtitle", (24, 66, 430, 24), "控制与反馈")
    item("TextField", "DemoLabel", (620, 24, 156, 28), "演示工程")
    item("TextField", "FeedbackHeading", (44, 132, 240, 28), "过程反馈")
    item("TextField", "CommandHeading", (520, 132, 232, 28), "操作命令")
    item("TextField", "CountLabel", (44, 190, 180, 26), "累计次数")
    item("TextField", "RunLabel", (44, 258, 180, 26), "运行反馈")
    item("TextField", "Instruction", (24, 402, 752, 32), "启动前确认许可，停机后再复位。")
    rule = item("Line", "Separator", (24, 96, 752, 0), foreground="171,187,199")
    for name, value in {"StartLeft": 24, "StartTop": 96, "EndLeft": 776, "EndTop": 96}.items():
        ET.SubElement(rule.find("AttributeList"), name).text = str(value)
    item("Button", "ButtonPrototype", (520, 184, 104, 48), "启动", "31,88,91", "249,252,250", "Motor_Run")
    item("IOField", "FieldPrototype", (256, 176, 200, 52), background="255,255,255", tag="Count")
    return ET.tostring(document, encoding="unicode")


def specification(source, grids):
    def edit(path, old, new):
        return {"xPath": path, "expectedValue": old, "newValue": new}

    screen = ET.fromstring(source)
    scaffold = [node.findtext("AttributeList/Name") for node in screen.findall(".//*[@CompositionName='ScreenItems']")
                if node.findtext("AttributeList/Name") not in ("ButtonPrototype", "FieldPrototype")]
    members = [{"prototype": name, "name": name, "edits": []} for name in scaffold]
    members.extend([
        {"prototype": "FieldPrototype", "name": "CountDisplay", "edits": []},
        {"prototype": "FieldPrototype", "name": "RunDisplay", "edits": [edit("//Tag/Name", "Count", "Motor_Run"),
             edit("//Top", "176", "192"), edit("//Left", "256", "270")]},
        {"prototype": "ButtonPrototype", "name": "Run", "edits": []},
        {"prototype": "ButtonPrototype", "name": "Stop", "edits": [
            edit("//Text", "启动", "停止"), edit("//Left", "520", "560"), edit("//Top", "184", "200"),
            edit("//BackColor", "31,88,91", "251,233,228"), edit("//ForeColor", "249,252,250", "142,45,30")]},
        {"prototype": "ButtonPrototype", "name": "Reset", "edits": [
            edit("//Text", "启动", "复位"), edit("//Left", "520", "600"), edit("//Top", "184", "220"),
            edit("//BackColor", "31,88,91", "227,235,241"), edit("//ForeColor", "249,252,250", "33,49,61")]}
    ])
    resource = {
        "templatePath": "p:ScreenFolder/p:Screens/n:DrawingTemplate", "name": "QualityPanel",
        "keepTemplateMembers": False, "members": members, "edits": [edit("//Hmi.Screen.Screen/AttributeList/Number", "2", "3")]
    }
    if grids:
        resource["grids"] = [
            {"names": ["CountDisplay", "RunDisplay"], "grid": {"region": {"left": 256, "top": 176, "width": 200, "height": 144}, "gap": 16}},
            {"names": ["Run", "Stop", "Reset"], "grid": {"region": {"left": 520, "top": 184, "width": 232, "height": 160}, "columns": 2, "gap": 16}}
        ]
    return {"resources": [resource]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("--root", type=Path, required=True)
    args = parser.parse_args()
    root = args.root.resolve()
    root.mkdir(parents=True, exist_ok=False)
    protocol.EXE = args.executable.resolve()
    started = time.monotonic()
    report = {"passed": False, "checks": {}}
    client = protocol.MockClient(root / "model")

    def inspect(xml):
        return client.call("tia_read_extension", module="comfort", operation="inspect_screen_drawing",
                           argumentsJson=json.dumps({"xml": xml, "culture": "zh-CN"}, ensure_ascii=False))

    def generate(spec):
        return client.call("hmi_preview_generate_package", hmiId="HMI_1",
                           expectedContentVersion=client.call("tia_get_status")["contentVersion"],
                           specificationJson=json.dumps(spec, ensure_ascii=False))

    def payload(preview):
        files = list(Path(preview["sourceDirectory"]).rglob("payload.xml"))
        assert len(files) == 1
        return files[0].read_text(encoding="utf-8")

    try:
        process = client.call("tia_list_processes")[0]
        project = process["projectPath"]
        client.call("tia_attach", processId=process["processId"], expectedProjectPath=project)
        source = template(client.call("hmi_read_classic_resource", hmiId="HMI_1", path="p:ScreenFolder/p:Screens/n:Main")["xml"])
        input_directory = root / "model" / "drawing-template"
        input_directory.mkdir()
        (input_directory / "payload.xml").write_text(source, encoding="utf-8")
        group = "p:ScreenFolder/p:Screens"
        state = client.call("hmi_read_object", hmiId="HMI_1", path=group)
        preview = client.call("hmi_preview_import", hmiId="HMI_1", path=group, expectedFingerprint=state["fingerprint"],
                              sourceDirectory=str(input_directory), overwrite=False)
        client.call("hmi_apply_object_plan", planId=preview["planId"], candidateSha256=preview["candidateSha256"])
        original_status = client.call("tia_get_status")
        unarranged = generate(specification(source, False))
        before = inspect(payload(unarranged))
        assert before["issueCounts"]["overlap"] >= 3
        arranged_spec = specification(source, True)
        arranged = generate(arranged_spec)
        after_xml = payload(arranged)
        after = inspect(after_xml)
        assert all(value == 0 for value in after["issueCounts"].values()), after["issues"]
        assert client.call("tia_get_status") == original_status
        drawing = arranged["drawingPreviews"][0]
        assert hashlib.sha256(Path(drawing["svgPath"]).read_bytes()).hexdigest() == drawing["svgSha256"]
        assert drawing["sourceSha256"] == hashlib.sha256(after_xml.encode("utf-8")).hexdigest()
        bad = copy.deepcopy(arranged_spec)
        bad["resources"][0]["grids"][1]["grid"]["region"]["width"] = 120
        assert client.raw("hmi_preview_generate_package", hmiId="HMI_1", expectedContentVersion=original_status["contentVersion"],
                          specificationJson=json.dumps(bad)).get("isError")
        assert client.raw("hmi_apply_object_plan", planId=arranged["planId"], candidateSha256="0" * 64).get("isError")
        client.call("hmi_apply_object_plan", planId=arranged["planId"], candidateSha256=arranged["candidateSha256"])
        path = group + "/n:QualityPanel"
        readback = client.call("hmi_read_classic_resource", hmiId="HMI_1", path=path)
        assert readback["xml"] == after_xml
        report["checks"]["gridPreviewBindingsAndAtomicApply"] = True

        def layout(xml):
            return client.call("tia_read_extension", module="comfort", operation="inspect_screen_layout",
                               argumentsJson=json.dumps({"xml": xml}))["items"]

        def change(resource, arguments):
            pending = client.call("tia_preview_extension", module="comfort", operation="arrange_screen_items", targetId="HMI_1",
                                  path=path, expectedFingerprint=resource["fingerprint"], argumentsJson=json.dumps(arguments))
            client.call("tia_apply_extension_plan", planId=pending["planId"], candidateSha256=pending["candidateSha256"])
            return client.call("hmi_read_classic_resource", hmiId="HMI_1", path=path)

        rows = layout(readback["xml"])
        readback = change(readback, {"action": "move", "items": [next(r["selection"] for r in rows if r["name"] == "Reset")], "deltaX": 12, "deltaY": 0})
        rows = layout(readback["xml"])
        selected = [r["selection"] for r in rows if r["name"] in ("Run", "Reset")]
        readback = change(readback, {"action": "align", "items": selected,
                                    "anchorXPath": next(r["xPath"] for r in rows if r["name"] == "Run"), "alignment": "left"})
        rows = layout(readback["xml"])
        readback = change(readback, {"action": "move", "items": [next(r["selection"] for r in rows if r["name"] == "Reset")], "deltaX": 12, "deltaY": 0})
        rows = layout(readback["xml"])
        ordered = [next(r["selection"] for r in rows if r["name"] == name) for name in ("Run", "Stop", "Reset")]
        readback = change(readback, {"action": "grid", "items": ordered,
                                    "grid": {"region": {"left": 520, "top": 184, "width": 232, "height": 160}, "columns": 2, "gap": 16}})
        assert all(value == 0 for value in inspect(readback["xml"])["issueCounts"].values())
        report["checks"]["existingMoveAlignmentAndLiveGridWork"] = True
        client.call("plc_compile", plcId="PLC_1")
        assert client.call("hmi_compile", hmiId="HMI_1")["state"] == "Success"
        client.call("tia_save_project", expectedProjectPath=project)
        client.call("tia_reopen_project", expectedProjectPath=project)
        assert client.call("hmi_read_classic_resource", hmiId="HMI_1", path=path)["xml"] == readback["xml"]
        client.call("plc_compile", plcId="PLC_1")
        client.call("hmi_compile", hmiId="HMI_1")
        client.call("tia_save_project", expectedProjectPath=project)
        package = client.call("tia_export_handover", expectedProjectPath=project)
        assert client.call("tia_verify_handover", archivePath=package["archivePath"], expectedArchiveSha256=package["sha256"], compareCurrentProject=True)["workspaceMatch"]
        report["checks"]["saveReopenAndVersionedHandover"] = True
        for name, data in [("before.svg", before["svg"]), ("after.svg", after["svg"]), ("画面模板.xml", source), ("优化后画面.xml", readback["xml"])]:
            (root / name).write_text(data, encoding="utf-8")
        for name, data in [("before-report.json", before), ("after-report.json", after), ("网格生成规格.json", arranged_spec)]:
            (root / name).write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
        shutil.copy2(package["archivePath"], root / "绘制优化交接示例.zip")
        report["package"] = package
        report["beforeIssues"] = before["issueCounts"]
        report["afterIssues"] = after["issueCounts"]
    finally:
        client.close()

    readonly = protocol.MockClient(root / "model", allow_writes=False)
    try:
        assert readonly.call("tia_read_extension", module="comfort", operation="inspect_screen_drawing",
                             argumentsJson=json.dumps({"xml": after_xml}))["previewAvailable"]
        assert readonly.call("tia_verify_handover", archivePath=package["archivePath"], expectedArchiveSha256=package["sha256"], compareCurrentProject=False)["integrityVerified"]
        report["checks"]["readonlyDrawingAndReceiving"] = True
    finally:
        readonly.close()
    report.update(passed=True, toolCalls=len(protocol.CALLS), calls=protocol.CALLS, elapsedSeconds=time.monotonic() - started,
                  assemblySha256=hashlib.sha256(protocol.EXE.with_suffix(".dll").read_bytes()).hexdigest())
    (root / "drawing-protocol.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({k: v for k, v in report.items() if k != "calls"}, ensure_ascii=False))


if __name__ == "__main__":
    main()

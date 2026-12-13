"""用真实 MCP 进程验收经典 Comfort 面板、成组生成与联动交接。"""
import argparse
import copy
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import time
import xml.etree.ElementTree as ET

import test_coupled_protocol as coupled
import test_mock_protocol as mock
import test_offline_protocol as offline

SCREENS = "p:ScreenFolder/p:Screens"
MAIN = SCREENS + "/n:Main"
TEMPLATE = SCREENS + "/n:GroupTemplate"
PANEL_SIZES = {
    "KP400": (480, 272), "KTP400": (480, 272), "KP700": (800, 480), "TP700": (800, 480),
    "KP900": (800, 480), "TP900": (800, 480), "KP1200": (1280, 800), "TP1200": (1280, 800),
    "KP1500": (1280, 800), "TP1500": (1280, 800), "TP1900": (1366, 768), "TP2200": (1920, 1080),
}


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def write_json(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def attach(client):
    process = client.call("tia_list_processes")[0]
    client.call("tia_attach", processId=process["processId"], expectedProjectPath=process["projectPath"])
    return Path(process["projectPath"])


def drawing(client, xml):
    return client.call("tia_read_extension", module="comfort", operation="inspect_screen_drawing",
                       argumentsJson=json.dumps({"xml": xml, "culture": "zh-CN"}, ensure_ascii=False))


def set_fields(node, **values):
    attributes = node.find("AttributeList")
    for field, value in values.items():
        element = attributes.find(field)
        if element is None:
            element = ET.SubElement(attributes, field)
        element.text = str(value)


def grouped_template(xml, width, include_event=False):
    document = ET.fromstring(xml)
    screen = document.find("Hmi.Screen.Screen")
    set_fields(screen, Name="GroupTemplate", Number=4, BackColor="237,242,245")
    items = screen.find("ObjectList/Hmi.Screen.ScreenLayer/ObjectList")
    field, button = list(items)
    items.clear()
    set_fields(field, Left=0, Top=14, BackColor="227,237,241")
    set_fields(button, Left=0, Top=50, Height=46, BackColor="33,95,99", ForeColor="247,250,251")
    button.find("AttributeList/Name").tag = "ObjectName"
    if include_event:
        event = ET.SubElement(ET.SubElement(button, "ObjectList"), "Hmi.Event.Event", ID="8", CompositionName="Events")
        ET.SubElement(ET.SubElement(event, "AttributeList"), "Name").text = "Press"
        ET.SubElement(ET.SubElement(event, "LinkList"), "Owner", TargetID="#3")
    group = ET.SubElement(items, "Hmi.Screen.Group", ID="6", CompositionName="ScreenItems")
    ET.SubElement(group, "AttributeList")
    set_fields(group, Name="PumpModule", Left=width - 360, Top=116)
    nested = ET.SubElement(ET.SubElement(group, "ObjectList"), "Hmi.Screen.Group", ID="7", CompositionName="ScreenItems")
    ET.SubElement(nested, "AttributeList")
    set_fields(nested, Name="FeedbackBox", Left=6, Top=2)
    ET.SubElement(nested, "ObjectList").extend([field, button])
    return document


def build_spec(width):
    def edit(path, old, new):
        return {"xPath": path, "expectedValue": old, "newValue": new}

    root = "/Document/Hmi.Screen.Group/AttributeList/"
    buttons = "//Hmi.Screen.Button/AttributeList/Text"
    field_tag = "//Hmi.Screen.IOField/LinkList/Tag/Name"

    def module(name, button_name, left, label, tag):
        edits = [edit(root + "Left", str(width - 360), str(left)), edit(buttons, "启动", label)]
        if tag != "Count":
            edits.append(edit(field_tag, "Count", tag))
        return {"prototype": "PumpModule", "name": name, "childNames": {
            "FeedbackBox": name + "_Feedback", "PrototypeField": name + "_Value", "PrototypeButton": button_name},
            "edits": edits}

    resources = [
        {"templatePath": TEMPLATE, "name": "Operation", "keepTemplateMembers": False,
         "edits": [edit("//Hmi.Screen.Screen/AttributeList/Number", "4", "2")],
         "members": [module("PumpCommand", "Run", width - 360, "启动泵组", "Command")]},
        {"templatePath": TEMPLATE, "name": "Second", "keepTemplateMembers": False,
         "edits": [edit("//Hmi.Screen.Screen/AttributeList/Number", "4", "3")],
         "members": [module("PumpStatus", "Status", width - 180, "查看运行", "Motor_Run"),
                     module("PumpStop", "Stop", width - 360, "停止泵组", "Command")]},
    ]
    tags = coupled.interaction.generation()["resources"][2]
    tags["members"][1]["edits"][0]["newValue"] = "Permit"
    return {"resources": resources + [tags]}


def prepare_plc(client):
    table = "p:TagTableGroup/p:TagTables"
    tags = ET.fromstring(client.call("plc_read_resource", plcId="PLC_1", path=table + "/n:DefaultTags")["xml"])
    permit = next(t for t in tags.findall(".//SW.Tags.PlcTag") if t.findtext("AttributeList/Name") == "StartButton")
    set_fields(permit, Name="Permit")
    tags.find(".//SW.Tags.PlcTagTable/ObjectList").append(ET.fromstring(
        '<SW.Tags.PlcTag ID="5" CompositionName="Tags"><AttributeList><Name>HmiCommand</Name>'
        '<DataType>Bool</DataType><LogicalAddress>%M0.0</LogicalAddress></AttributeList></SW.Tags.PlcTag>'))
    lad = coupled.lad(client.call("plc_read_resource", plcId="PLC_1", path=coupled.BLOCK)["xml"])
    for target, xml in [(table, ET.tostring(tags, encoding="unicode")), ("p:BlockGroup/p:Blocks", lad)]:
        before = client.call("plc_read_object", plcId="PLC_1", path=target)
        plan = client.call("plc_preview_xml_import", plcId="PLC_1", path=target, expectedFingerprint=before["fingerprint"],
                           candidateXml=xml, overwrite=True)
        client.call("plc_apply_object_plan", planId=plan["planId"], candidateSha256=plan["candidateSha256"])


def require_error(response, *pieces):
    assert response.get("isError"), response
    message = " ".join(item.get("text", "") for item in response["content"])
    assert all(piece in message for piece in pieces), message


def require_panel_startup_error(workspace, model, message):
    result = subprocess.run([str(mock.EXE), "--mock", "--workspace", str(workspace), "--panel", model],
                            stdin=subprocess.DEVNULL, capture_output=True, timeout=15,
                            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
    encodings = ("utf-8", "mbcs") if os.name == "nt" else ("utf-8",)
    assert result.returncode != 0 and any(message in result.stderr.decode(encoding, "replace") for encoding in encodings), result.stderr


def check_panels(root):
    rows = []
    for model, (width, height) in PANEL_SIZES.items():
        client = mock.MockClient(root / model, allow_writes=False, panel=model)
        try:
            if model == "KP400":
                capabilities = client.call("tia_get_api_capabilities")
                assert {row["model"]: (row["width"], row["height"]) for row in capabilities["supportedPanels"]} == PANEL_SIZES
            attach(client)
            panel = client.call("tia_get_status")["hmis"][0]
            assert (panel["panelModel"], panel["width"], panel["height"]) == (model, width, height)
            xml = client.call("hmi_read_classic_resource", hmiId="HMI_1", path=MAIN)["xml"]
            preview = drawing(client, xml)
            assert (preview["canvas"]["width"], preview["canvas"]["height"]) == (width, height)
            rows.append({"model": model, "width": width, "height": height, "sourceSha256": preview["sourceSha256"]})
        finally:
            client.close()
    return rows


def exercise_group_project(root, model, width, height):
    workspace = root / "project"
    client = mock.MockClient(workspace, panel=model)
    try:
        project = attach(client)
        main_xml = client.call("hmi_read_classic_resource", hmiId="HMI_1", path=MAIN)["xml"]
        template = grouped_template(main_xml, width)
        staging = workspace / "input"
        staging.mkdir()
        payload = staging / "payload.xml"
        inventory = client.call("hmi_read_object", hmiId="HMI_1", path=SCREENS)
        args = {"hmiId": "HMI_1", "path": SCREENS, "expectedFingerprint": inventory["fingerprint"],
                "sourceDirectory": str(staging), "overwrite": False}
        fields = template.find("Hmi.Screen.Screen/AttributeList")
        fields.find("Width").text = str(width + 1)
        payload.write_text(ET.tostring(template, encoding="unicode"), encoding="utf-8")
        require_error(client.raw("hmi_preview_import", **args), "画面尺寸", model)
        fields.find("Width").text = str(width)
        template_xml = ET.tostring(template, encoding="unicode")
        payload.write_text(template_xml, encoding="utf-8")
        plan = client.call("hmi_preview_import", **args)
        client.call("hmi_apply_object_plan", planId=plan["planId"], candidateSha256=plan["candidateSha256"])
        prepare_plc(client)

        version = client.call("tia_get_status")["contentVersion"]
        spec = build_spec(width)

        def preview(value, reject=False):
            call = client.raw if reject else client.call
            return call("hmi_preview_generate_package", hmiId="HMI_1", expectedContentVersion=version,
                        specificationJson=json.dumps(value, ensure_ascii=False))

        invalid = copy.deepcopy(spec)
        del invalid["resources"][0]["members"][0]["childNames"]["PrototypeField"]
        require_error(preview(invalid, reject=True), "原名与新名映射")
        invalid = copy.deepcopy(spec)
        invalid["resources"][0]["members"][0]["edits"][0]["newValue"] = str(width - 100)
        require_error(preview(invalid, reject=True), "超出画面")
        assert client.call("tia_get_status")["contentVersion"] == version
        plan = preview(spec)
        assert (plan["target"]["width"], plan["target"]["height"]) == (width, height) and plan["validation"]["valid"]
        assert len(plan["drawingPreviews"]) == 2
        artifacts = {entry["path"]: entry for entry in plan["drawingPreviews"]}
        assert all(entry["previewAvailable"] for entry in artifacts.values())
        client.call("hmi_apply_object_plan", planId=plan["planId"], candidateSha256=plan["candidateSha256"])
        readback = client.call("hmi_read_classic_resource", hmiId="HMI_1", path=coupled.SECOND)["xml"]
        screen = ET.fromstring(readback)
        buttons = screen.findall(".//Hmi.Screen.Button")
        assert [button.findtext("AttributeList/ObjectName") for button in buttons] == ["Status", "Stop"]
        assert len({button.get("ID") for button in buttons}) == len(buttons)
        assert [item.findtext("LinkList/Tag/Name") for item in screen.findall(".//Hmi.Screen.IOField")] == ["Motor_Run", "Command"]
        rendered = drawing(client, readback)
        assert rendered["renderedGroups"] == 4 and rendered["renderedItems"] == 4 and not any(rendered["issueCounts"].values())
        assert (rendered["canvas"]["width"], rendered["canvas"]["height"]) == (width, height)
        artifact = artifacts[coupled.SECOND]
        assert artifact["sourceSha256"] == rendered["sourceSha256"]
        assert digest(Path(artifact["svgPath"])) == artifact["svgSha256"] == hashlib.sha256(rendered["svg"].encode()).hexdigest()
        positions = [int(rect.get("x")) for rect in ET.fromstring(rendered["svg"]).findall(
            ".//{http://www.w3.org/2000/svg}g/{http://www.w3.org/2000/svg}rect") if rect.get("rx") == "4"]
        assert positions == [width - 174, width - 354], positions

        program = coupled.program()
        version = client.call("tia_get_status")["contentVersion"]
        plan = client.call("hmi_preview_interactions", hmiId="HMI_1", expectedContentVersion=version,
                           programJson=json.dumps(program), replaceExisting=False)
        client.call("hmi_apply_interactions", planId=plan["planId"], candidateSha256=plan["candidateSha256"])
        assert client.call("plc_compile", plcId="PLC_1")["state"] == "Success"
        assert client.call("hmi_compile", hmiId="HMI_1")["state"] == "Success"
        client.call("tia_save_project", expectedProjectPath=str(project))
        version = client.call("tia_get_status")["contentVersion"]
        saved = digest(project)
        assert client.call("tia_reopen_project", expectedProjectPath=str(project))["contentVersion"] == version
        assert client.call("hmi_read_classic_resource", hmiId="HMI_1", path=coupled.SECOND)["xml"] == readback
        suite = coupled.specification()
        request = {"plcId": "PLC_1", "hmiId": "HMI_1", "path": coupled.BLOCK, "expectedContentVersion": version,
                   "scenariosJson": json.dumps(suite, ensure_ascii=False)}
        result = client.call("tia_verify_coupled_scenarios", **request)
        assert result["passed"] and result["executedSteps"] == 20 and result["executedScans"] == 22
        archive = client.call("tia_export_handover", expectedProjectPath=str(project))
        assert digest(project) == saved
    finally:
        client.close()

    receiver = mock.MockClient(workspace, allow_writes=False)
    try:
        assert attach(receiver) == project
        status = receiver.call("tia_get_status")
        assert status["hmis"][0]["panelModel"] == model and status["contentVersion"] == version
        assert receiver.call("tia_verify_coupled_scenarios", **request) == result
        proof = receiver.call("tia_verify_handover", archivePath=archive["archivePath"],
                              expectedArchiveSha256=archive["sha256"], compareCurrentProject=True)
        assert proof["workspaceMatch"] and proof["coupledScenarioReplayVerified"]
    finally:
        receiver.close()
    assert digest(project) == saved
    require_panel_startup_error(workspace, "TP700" if model != "TP700" else "TP1200", "启动时选择的面板")
    assert digest(project) == saved
    example = root / "sample"
    example.mkdir()
    shutil.copyfile(project, example / project.name)
    shutil.copyfile(archive["archivePath"], example / "工程交接.zip")
    (example / "控件组模板.xml").write_text(template_xml, encoding="utf-8")
    (example / "运行页.xml").write_text(readback, encoding="utf-8")
    (example / "运行页.svg").write_text(rendered["svg"], encoding="utf-8")
    write_json(example / "生成参数.json", spec)
    write_json(example / "模拟事件.json", program)
    write_json(example / "回放场景.json", suite)
    return {"model": model, "width": width, "height": height, "replaySteps": result["executedSteps"],
            "virtualScans": result["executedScans"], "contentVersion": version, "projectSha256": saved,
            "svgSha256": digest(example / "运行页.svg"), "handoverSha256": archive["sha256"]}


def exercise_offline(executable, root):
    offline.EXE = executable
    offline.OfflineProtocolTests.setUpClass()
    try:
        client = offline.OfflineProtocolTests()
        xml = grouped_template(offline_screen(), 800, include_event=True)
        set_fields(xml.find(".//Hmi.Screen.Group"), Left=0, Top=0)
        set_fields(xml.find(".//Hmi.Screen.Group/ObjectList/Hmi.Screen.Group"), Left=0, Top=0)
        # 使用原型字段和同包标签表验证同一份离线生成契约。
        field_link = xml.find(".//Hmi.Screen.IOField/LinkList/Tag/Name")
        field_link.text = "PrototypeTag"
        tag_xml = mock.TABLE
        payload = {
            "templateDeviceType": "TP700 Comfort",
            "target": {"deviceType": "TP700 Comfort", "width": 800, "height": 480, "existingScreens": [],
                       "existingTagTables": [], "existingTagNames": []},
            "package": {"plcSymbols": [{"connection": "PLC", "symbol": "Counter", "dataType": "Int"}], "resources": [
                {"kind": "screen", "name": "OfflineGroup", "keepTemplateMembers": False,
                 "templateXml": ET.tostring(xml, encoding="unicode"), "members": [
                     {"prototype": "PumpModule", "name": "Module", "childNames": {
                         "FeedbackBox": "Feedback", "PrototypeField": "CountValue", "PrototypeButton": "Button"}}]},
                {"kind": "tagTable", "name": "Tags", "keepTemplateMembers": True, "templateXml": tag_xml}]}}
        success = client.success(client.analyze(json.dumps(payload, ensure_ascii=False), "build_screen_package_v16"))
        assert success["validation"]["valid"] and not success["nativeImportAccepted"]
        generated = ET.fromstring(next(file["content"] for file in success["files"] if "<Hmi.Screen.Screen " in file["content"]))
        button = generated.find(".//Hmi.Screen.Button")
        assert button.findtext("AttributeList/ObjectName") == "Button"
        assert button.find("ObjectList/Hmi.Event.Event/LinkList/Owner").get("TargetID") == "#" + button.get("ID")
        set_fields(xml.find(".//Hmi.Screen.Group"), Left=1)
        payload["package"]["resources"][0]["templateXml"] = ET.tostring(xml, encoding="unicode")
        require_error(client.analyze(json.dumps(payload, ensure_ascii=False), "build_screen_package_v16"), "非零组坐标")
        write_json(root / "offline-proof.json", {"passed": True, "nativeImportAccepted": False,
                                                "nonzeroGroupOffsetRejected": True, "toolCalls": 2})
    finally:
        offline.OfflineProtocolTests.close()


def offline_screen():
    document = ET.fromstring(mock.SCREEN)
    items = document.find(".//Hmi.Screen.ScreenLayer/ObjectList")
    button = ET.SubElement(items, "Hmi.Screen.Button", ID="3", CompositionName="ScreenItems")
    ET.SubElement(button, "AttributeList")
    set_fields(button, Name="PrototypeButton", Left=10, Top=80, Width=120, Height=46, Text="启动")
    return ET.tostring(document, encoding="unicode")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mock", type=Path, required=True)
    parser.add_argument("--offline", type=Path, required=True)
    parser.add_argument("--root", type=Path, required=True)
    args = parser.parse_args()
    root = args.root.resolve()
    root.mkdir(parents=True, exist_ok=False)
    mock.EXE = args.mock.resolve()
    started = time.monotonic()
    bad_workspace = root / "unsupported-model"
    require_panel_startup_error(bad_workspace, "MTP700", "未知的经典 Comfort 模拟面板型号")
    assert not bad_workspace.exists()
    panels = check_panels(root / "panels")
    representatives = {}
    for model in ("KTP400", "TP700", "TP1200", "TP1900", "TP2200"):
        representatives[model] = exercise_group_project(root / model, model, *PANEL_SIZES[model])
        print(f"{model} 生成、编译、回放、交接通过", flush=True)
    exercise_offline(args.offline.resolve(), root)
    report = {"passed": True, "simulation": True, "nativeCompileVerified": False, "panelDiscovery": panels,
              "fullWorkflows": representatives, "mockAssemblySha256": digest(mock.EXE.with_suffix(".dll")),
              "offlineAssemblySha256": digest(args.offline.resolve().with_suffix(".dll")),
              "mockToolCalls": len(mock.CALLS), "offlineToolCalls": 2,
              "toolRoundTripSeconds": sum(call["roundTripSeconds"] for call in mock.CALLS),
              "elapsedSeconds": time.monotonic() - started, "screenshots": 0}
    write_json(root / "panel-support.json", report)
    print(json.dumps(report, ensure_ascii=False))


if __name__ == "__main__":
    main()

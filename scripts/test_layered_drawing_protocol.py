"""通过模拟 MCP 进程验收控件组、图层、附件和只读保护。"""
import argparse
import base64
import hashlib
from io import BytesIO
import json
from pathlib import Path
import time
import xml.etree.ElementTree as ET

from PIL import Image, ImageDraw, PngImagePlugin
import test_mock_protocol as protocol


def make_fixture(source):
    document = ET.fromstring(source)
    screen = document.find("Hmi.Screen.Screen")
    screen.find("AttributeList/Name").text = "LayeredPumpOverview"
    screen.find("AttributeList/Number").text = "2"
    screen.find("AttributeList/BackColor").text = "239,243,247"
    layers = screen.find("ObjectList")
    layers.clear()
    next_id = 1

    def item(parent, kind, name, bounds=None, **fields):
        nonlocal next_id
        node = ET.SubElement(parent, f"Hmi.Screen.{kind}", ID=f"{next_id:X}",
                             CompositionName="Layers" if kind == "ScreenLayer" else "ScreenItems")
        next_id += 1
        attributes = ET.SubElement(node, "AttributeList")
        if bounds:
            fields.update(zip(("Left", "Top", "Width", "Height"), bounds))
        for key, value in {"Name": name, **fields}.items():
            ET.SubElement(attributes, key).text = str(value)
        return node

    front = ET.SubElement(item(layers, "ScreenLayer", "操作与图像", Index=5), "ObjectList")
    back = ET.SubElement(item(layers, "ScreenLayer", "标题与底层", Index=1), "ObjectList")
    item(back, "TextField", "Title", (24, 18, 728, 44), Text="循环泵站 · 分层预览")
    item(back, "TextField", "Subtitle", (24, 64, 728, 28), Text="模拟工程　/　800 × 480 画布")
    item(back, "Line", "HeaderRule", (24, 98, 752, 0), StartLeft=24, StartTop=98, EndLeft=776, EndTop=98)
    item(back, "TextField", "LayerCaption", (24, 397, 470, 32), Text="图层叠放检查　/　蓝绿色块位于橙色块上方")
    item(back, "Rectangle", "BackPlate", (650, 390, 96, 42), BackColor="218,124,83")
    outer = ET.SubElement(item(front, "Group", "设备卡片组", (24, 116, 752, 236)), "ObjectList")
    item(outer, "Rectangle", "Card", (0, 0, 752, 236), BackColor="249,251,252")
    item(outer, "TextField", "Section", (16, 12, 680, 28), Text="现场图与设备状态")
    inner = ET.SubElement(item(outer, "Group", "图像行", (16, 56, 700, 176)), "ObjectList")
    row = ET.SubElement(item(inner, "Group", "结构分组"), "ObjectList")
    for column, (label, path) in enumerate([("泵组示意", r"assets\pump.png"), ("驱动柜", "assets/drive.jpg"),
                                             ("复用泵组图片", "assets/pump-copy.png"), ("缺失附件", "assets/missing.png")]):
        left = column * 180
        image = item(row, "GraphicView", label, (left, 0, 160, 112))
        ET.SubElement(image.find("AttributeList"), "Graphic", external="path").text = path
        item(row, "TextField", label + "标题", (left, 118, 160, 28), Text=label)
    item(row, "Line", "GroupRule", (0, 162, 700, 0), StartLeft=0, StartTop=162, EndLeft=700, EndTop=162)
    item(front, "Rectangle", "FrontPlate", (676, 402, 80, 42), BackColor="34,95,103")
    return ET.tostring(document, encoding="unicode")


def make_images():
    pump = Image.new("RGB", (160, 96), "#e4f0ee")
    draw = ImageDraw.Draw(pump)
    draw.line((18, 48, 142, 48), fill="#25465a", width=9)
    draw.ellipse((52, 19, 108, 76), fill="#0d7d75")
    draw.polygon([(73, 35), (73, 61), (92, 48)], fill="white")
    drive = Image.new("RGB", (160, 96), "#cedee9")
    draw = ImageDraw.Draw(drive)
    draw.rectangle((44, 16, 116, 79), fill="#315a78")
    for x in (60, 80, 100):
        draw.ellipse((x - 4, 33, x + 4, 41), fill="#e9f4f7")
    png, jpeg = BytesIO(), BytesIO()
    pump.save(png, format="PNG")
    drive.save(jpeg, format="JPEG", quality=94, progressive=True)
    return png.getvalue(), jpeg.getvalue()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("--root", type=Path, required=True)
    args = parser.parse_args()
    root = args.root.resolve()
    root.mkdir(parents=True, exist_ok=False)
    protocol.EXE = args.executable.resolve()
    started = time.monotonic()
    client = protocol.MockClient(root / "model")
    screen_path = "p:ScreenFolder/p:Screens/n:Main"

    def inspect_request(**arguments):
        return {"module": "comfort", "operation": "inspect_screen_drawing",
                "argumentsJson": json.dumps({"xml": xml, "attachments": attachments, **arguments}, ensure_ascii=False)}

    try:
        process = client.call("tia_list_processes")[0]
        project = Path(process["projectPath"])
        client.call("tia_attach", processId=process["processId"], expectedProjectPath=str(project))
        original = client.call("hmi_read_classic_resource", hmiId="HMI_1", path=screen_path)
        status = client.call("tia_get_status")
        saved = project.read_bytes() if project.is_file() else None
        xml = make_fixture(original["xml"])
        png, jpeg = make_images()
        files = {"assets/pump.png": png, "assets/drive.jpg": jpeg, "assets/pump-copy.png": png}
        attachments = [{"path": path, "base64": base64.b64encode(data).decode("ascii")} for path, data in files.items()]
        full = client.call("tia_read_extension", **inspect_request())
        layers = full["layers"]
        assert [layer["index"] for layer in layers] == [1, 5]
        assert full["renderedGroups"] == 3 and full["renderedItems"] == 17 and full["embeddedImages"] == 2, full
        assert full["layerOrder"] == "index" and full["issueCounts"]["missingAttachment"] == 1
        assert full["issueCounts"]["overlap"] == 1 and full["placeholderShapes"] == 1, full["issues"]
        assert full["projectChanged"] is False and full["nativeRenderVerified"] is False
        assert full["sourceSha256"] == hashlib.sha256(xml.encode()).hexdigest()
        for row in full["attachments"]:
            assert row["sha256"] == hashlib.sha256(files[row["path"]]).hexdigest()
            assert row["used"] and (row["width"], row["height"]) == (160, 96)
        drawing = ET.fromstring(full["svg"])
        ns = {"s": "http://www.w3.org/2000/svg"}
        images = drawing.findall(".//s:image", ns)
        assert len(images) == 2 and len(drawing.findall(".//s:use", ns)) == 3
        assert all(image.get("href").startswith(("data:image/png;base64,", "data:image/jpeg;base64,")) for image in images)
        assert {line.get("y1") for line in drawing.findall(".//s:line", ns)} == {"98", "334"}
        assert not drawing.findall(".//s:script", ns) and not drawing.findall(".//s:foreignObject", ns)
        bottom, top = [client.call("tia_read_extension", **inspect_request(layerXPath=layer["xPath"])) for layer in layers]
        assert bottom["embeddedImages"] == 0 and not any(a["used"] for a in bottom["attachments"])
        assert top["embeddedImages"] == 2 and top["issueCounts"]["overlap"] == 0
        fallback = client.call("tia_read_extension", **inspect_request(xml=xml.replace("<Index>1</Index>", "<Index>5</Index>")))
        assert fallback["layerOrder"] == "xml" and [layer["name"] for layer in fallback["layers"]] == [layers[1]["name"], layers[0]["name"]]

        bad_reference = xml.replace("assets/missing.png", "file:///outside.png")
        unsupported = client.call("tia_read_extension", **inspect_request(xml=bad_reference))
        assert unsupported["issueCounts"]["unsupportedImageReference"] == 1 and "file:///" not in unsupported["svg"]

        large = BytesIO()
        metadata = PngImagePlugin.PngInfo()
        metadata.add_text("Comment", "x" * (92 * 1024))
        Image.new("RGB", (1, 1)).save(large, "PNG", pnginfo=metadata)
        large_b64 = base64.b64encode(large.getvalue()).decode("ascii")
        rejects = [
            {"layerXPath": "//Hmi.Screen.ScreenLayer"},
            {"attachments": attachments + [{"path": "ASSETS\\PUMP.PNG", "base64": attachments[0]["base64"]}]},
            {"attachments": [{"path": "../outside.png", "base64": attachments[0]["base64"]}]},
            {"attachments": [{"path": f"{i}.png", "base64": large_b64} for i in range(3)]},
            {"xml": "<!DOCTYPE Document [<!ENTITY x SYSTEM 'file:///outside'>]>" + xml.replace("泵组示意", "&x;")},
        ]
        for invalid in rejects:
            rejected = client.raw("tia_read_extension", **inspect_request(**invalid))
            assert rejected.get("isError"), invalid.keys()

        draft = root / "model" / "import-rejected"
        (draft / "assets").mkdir(parents=True)
        (draft / "payload.xml").write_text(xml, encoding="utf-8")
        for name, data in {**files, "assets/missing.png": png}.items():
            (draft / name).write_bytes(data)
        collection = "p:ScreenFolder/p:Screens"
        current = client.call("hmi_read_object", hmiId="HMI_1", path=collection)
        rejected = client.raw("hmi_preview_import", hmiId="HMI_1", path=collection,
                              expectedFingerprint=current["fingerprint"], sourceDirectory=str(draft), overwrite=False)
        assert rejected.get("isError") and "sidecar" in str(rejected), rejected
        assert client.call("tia_get_status") == status
        readback = client.call("hmi_read_classic_resource", hmiId="HMI_1", path=screen_path)
        assert all(readback[key] == original[key] for key in ("xml", "fingerprint", "files"))
        assert (project.read_bytes() if project.is_file() else None) == saved
    finally:
        client.close()

    readonly = protocol.MockClient(root / "model", allow_writes=False)
    try:
        assert readonly.call("tia_read_extension", **inspect_request())["svg"] == full["svg"]
    finally:
        readonly.close()

    (root / "assets").mkdir()
    for name, data in files.items():
        (root / name).write_bytes(data)
    (root / "画面.xml").write_text(xml, encoding="utf-8")
    for name, preview in {"完整分层": full, "底层": bottom, "操作与图像层": top}.items():
        (root / f"{name}.svg").write_text(preview["svg"], encoding="utf-8")
        (root / f"{name}.json").write_text(json.dumps({k: v for k, v in preview.items() if k != "svg"}, ensure_ascii=False, indent=2), encoding="utf-8")
    payload = json.loads(inspect_request()["argumentsJson"])
    (root / "预览参数.json").write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
    report = {
        "passed": True, "simulation": True, "nativeRenderVerified": False, "projectUnchanged": True,
        "contentVersion": status["contentVersion"], "sourceSha256": full["sourceSha256"],
        "embeddedImages": full["embeddedImages"], "renderedItems": full["renderedItems"], "renderedGroups": full["renderedGroups"],
        "expectedRejectedCalls": len(rejects) + 1, "toolCalls": len(protocol.CALLS), "calls": protocol.CALLS,
        "elapsedSeconds": time.monotonic() - started,
        "assemblySha256": hashlib.sha256(protocol.EXE.with_suffix(".dll").read_bytes()).hexdigest(),
        "svgSha256": hashlib.sha256(full["svg"].encode()).hexdigest(),
    }
    (root / "layered-protocol.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({key: value for key, value in report.items() if key != "calls"}, ensure_ascii=False))


if __name__ == "__main__":
    main()

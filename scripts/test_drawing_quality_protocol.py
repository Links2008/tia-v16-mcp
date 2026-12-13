"""对照 0.13.0，并通过模拟、离线及扩展进程验证绘制修复。"""
import argparse
import base64
import hashlib
from io import BytesIO
import json
import os
from pathlib import Path
import subprocess
import time
import xml.etree.ElementTree as ET

from PIL import Image
import test_mock_protocol as mock
import test_offline_protocol as offline


BROKEN = {
    "bad-png.png": "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAAA0lEQVT////5dGiwAAAAAElFTkSuQmCC",
    "bad-deflate.png": "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAB0lEQVR4nP8B4AD2c5G0MAAAAABJRU5ErkJggg==",
    "bad-adler.png": "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGPgcnRLAQAB4AAAX0DiHAAAAABJRU5ErkJggg==",
    "bad-jpeg.jpg": "/9j/wAALCAABAAEBAREA/9oACAEBAAA/AAD/2Q==",
}
LINES = ["启泵前确认许可", "检查驱动柜状态", "报警时先停机"]


def quality_fixture(reference):
    document = ET.fromstring(reference["xml"])
    screen = document.find("Hmi.Screen.Screen")
    base = next(layer.find("ObjectList") for layer in screen.findall("ObjectList/Hmi.Screen.ScreenLayer")
                if layer.findtext("AttributeList/Index") == "1")
    fields = {node.findtext("AttributeList/Name"): node.find("AttributeList")
              for node in base.findall("Hmi.Screen.TextField")}
    fields["Title"].find("Text").text = "循环泵站 · 多行预览"
    caption = fields["LayerCaption"]
    for key, value in {"Top": 366, "Height": 106, "Width": 372}.items():
        caption.find(key).text = str(value)
    text = caption.find("Text")
    text.clear()
    body = ET.SubElement(text, "body")
    first = ET.SubElement(body, "p")
    first.text = LINES[0]
    ET.SubElement(first, "br").tail = LINES[1]
    ET.SubElement(body, "p").text = LINES[2]

    narrow = ET.SubElement(base, "Hmi.Screen.TextField", ID="FF", CompositionName="ScreenItems")
    attributes = ET.SubElement(narrow, "AttributeList")
    for key, value in {"Name": "NarrowCaption", "Left": 420, "Top": 377, "Width": 112, "Height": 55,
                       "Text": "较窄的控件会裁切这行超长文字\n下方保留分行", "BackColor": "249,251,252"}.items():
        ET.SubElement(attributes, key).text = str(value)

    pump = next(asset for asset in reference["attachments"] if asset["path"] == "assets/pump.png")
    with Image.open(BytesIO(base64.b64decode(pump["base64"]))) as source:
        image = source.convert("RGBA")
        pixels = image.load()
        old_fill = pixels[10, 10]
        for y in range(image.height):
            for x in range(image.width):
                if pixels[x, y] == old_fill:
                    pixels[x, y] = (43, 147, 132, 96)
        stream = BytesIO()
        image.save(stream, "PNG")
    encoded = base64.b64encode(stream.getvalue()).decode("ascii")
    attachments = [dict(asset, base64=encoded) if asset["path"] in ("assets/pump.png", "assets/pump-copy.png") else asset
                   for asset in reference["attachments"]]
    return {"xml": ET.tostring(document, encoding="unicode"), "attachments": attachments}


def inspect(client, payload, raw=False):
    call = client.raw if raw else client.call
    return call("tia_read_extension", module="comfort", operation="inspect_screen_drawing",
                argumentsJson=json.dumps(payload, ensure_ascii=False))


def bad_payload(reference, path, base64_data):
    xml = reference["xml"].replace(r"assets\pump.png", path, 1)
    assert xml != reference["xml"]
    return {"xml": xml, "attachments": [{"path": path, "base64": base64_data}]}


def check_worker(path, payloads, expected_svg):
    requests = [json.dumps({"id": i, "operation": "inspect_screen_drawing", "input": payload}, ensure_ascii=False)
                for i, payload in enumerate(payloads)]
    result = subprocess.run([str(path), "--module=comfort"], input=("\n".join(requests) + "\n").encode(),
                            capture_output=True, timeout=30,
                            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
    assert result.returncode == 0, result.stderr.decode("utf-8", "replace")
    replies = [json.loads(line) for line in result.stdout.splitlines()]
    assert len(replies) == len(payloads)
    assert replies[0]["result"]["svg"] == expected_svg
    assert all(reply.get("error") for reply in replies[1:])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("baseline", "mock", "offline", "worker", "reference", "root"):
        parser.add_argument("--" + name, type=Path, required=True)
    args = parser.parse_args()
    started = time.monotonic()
    root = args.root.resolve()
    root.mkdir(parents=True, exist_ok=False)
    reference = json.loads(args.reference.read_text(encoding="utf-8"))
    quality = quality_fixture(reference)
    malformed = [bad_payload(reference, key, value) for key, value in BROKEN.items()]

    mock.EXE = args.baseline.resolve()
    baseline = mock.MockClient(root / "baseline-model", allow_writes=False)
    try:
        baseline_wire = inspect(baseline, reference, raw=True)
        before = baseline_wire["structuredContent"]["result"]["data"]
        layer = before["layers"][0]["xPath"]
        lower = {**reference, "layerXPath": layer}
        before_layer = inspect(baseline, lower)
        assert inspect(baseline, malformed[0])["embeddedImages"] == 1
    finally:
        baseline.close()

    mock.EXE = args.mock.resolve()
    candidate = mock.MockClient(root / "candidate-model", allow_writes=False)
    try:
        candidate_wire = inspect(candidate, reference, raw=True)
        assert baseline_wire["content"] == candidate_wire["content"]
        after = candidate_wire["structuredContent"]["result"]["data"]
        after_layer = inspect(candidate, lower)
        for old, new in ((before, after), (before_layer, after_layer)):
            for key in ("svg", "issueCounts", "issues", "attachments", "layers"):
                assert old[key] == new[key], key
        new = inspect(candidate, quality)
        assert new["embeddedImages"] == 2 and new["issueCounts"]["missingAttachment"] == 1
        assert not new["projectChanged"] and not new["nativeRenderVerified"]
        ns = {"s": "http://www.w3.org/2000/svg"}
        drawing = ET.fromstring(new["svg"])
        assert any([span.text for span in caption.findall("s:tspan", ns)] == LINES
                   for caption in drawing.findall(".//s:text", ns))
        for payload in malformed:
            assert inspect(candidate, payload, raw=True).get("isError")
    finally:
        candidate.close()

    offline.EXE = args.offline.resolve()
    offline.OfflineProtocolTests.setUpClass()
    try:
        client = offline.OfflineProtocolTests()
        reply = client.success(client.analyze(json.dumps(quality, ensure_ascii=False), "inspect_screen_drawing"))
        assert reply["svg"] == new["svg"]
        for payload in malformed:
            assert client.analyze(json.dumps(payload), "inspect_screen_drawing").get("isError")
    finally:
        offline.OfflineProtocolTests.close()
    check_worker(args.worker.resolve(), [quality, *malformed], new["svg"])

    renders = {"reference-full": before, "candidate-full": after, "reference-layer": before_layer,
               "candidate-layer": after_layer, "quality-full": new}
    for key, result in renders.items():
        (root / f"{key}.svg").write_text(result["svg"], encoding="utf-8")
    (root / "预览参数.json").write_text(json.dumps(quality, ensure_ascii=False, indent=2), encoding="utf-8")
    (root / "画面.xml").write_text(quality["xml"], encoding="utf-8")
    report = {
        "passed": True, "simulation": True, "nativeRenderVerified": False,
        "legacySvgIdentical": True, "offlineAndWorkerMatch": True, "brokenAssetsRejectedPerHost": len(malformed),
        "preservedLines": LINES, "expectedOverlapCount": new["issueCounts"]["overlap"],
        "mockCalls": len(mock.CALLS), "offlineCalls": 1 + len(malformed), "workerCalls": 1 + len(malformed),
        "mockRoundTripSeconds": sum(call["roundTripSeconds"] for call in mock.CALLS),
        "elapsedSeconds": time.monotonic() - started,
        "mockAssemblySha256": hashlib.sha256(mock.EXE.with_suffix(".dll").read_bytes()).hexdigest(),
        "offlineAssemblySha256": hashlib.sha256(offline.EXE.with_suffix(".dll").read_bytes()).hexdigest(),
        "workerAssemblySha256": hashlib.sha256(args.worker.read_bytes()).hexdigest(),
        "svgHashes": {key: hashlib.sha256(result["svg"].encode()).hexdigest() for key, result in renders.items()},
    }
    (root / "quality-protocol.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False))


if __name__ == "__main__":
    main()

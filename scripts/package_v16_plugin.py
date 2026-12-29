"""Stage the Codex marketplace and portable MCP manifests in a clean Build-V16 output."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import zipfile


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def stage(root, version, archive=None):
    repo = Path(__file__).resolve().parents[1]
    if len(version) > 64 or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?", version):
        raise ValueError("Expected a plugin version such as 1.0.1-local.1")
    info = json.loads((root / "v16-build.json").read_text("utf-8-sig"))
    if info.get("adaptationVersion") != version:
        raise ValueError("Rebuild the server with the same PluginVersion as the package")
    if info["targetVersion"] != "V16" or (root / "plugin.json").exists():
        raise ValueError("Expected a fresh Build-V16 directory")
    if archive and (archive.exists() or Path(str(archive) + ".sha256").exists() or
                    archive == root or root in archive.parents or archive.suffix.lower() != ".zip"):
        raise ValueError("Choose a new ZIP outside the build directory")
    binaries = {f.relative_to(root).as_posix() for f in root.rglob("*") if f.suffix.lower() == ".exe"}
    if binaries != {"server/SiemensMCPServer.Mcp.exe", "server/SiemensMCPServer.ExtensionWorker.exe"}:
        raise ValueError("Expected only the bundled MCP host and extension worker")
    if any(x.name.lower().startswith("siemens.engineering") for x in root.rglob("*")):
        raise ValueError("Siemens assemblies cannot be packaged")
    # Keep offline fixtures local. Source-only files are available in the repository.
    def repo_link(match):
        target = match[1]
        relative = target.split("#", 1)[0]
        if (root / relative).exists():
            return "](../" + target + ")"
        if not (repo / relative).is_file():
            raise ValueError("Invalid repository link in a V16 manual: " + target)
        return "](https://github.com/Links2008/tia-v16-mcp/blob/main/" + target + ")"

    for page in (root / "v16").glob("*.md"):
        original = page.read_text("utf-8")
        markdown = re.sub(r"\]\(\.\./\.\./([^)]+)\)", repo_link, original)
        if markdown != original:
            page.write_text(markdown, encoding="utf-8")
    template = repo / "plugin-v16"
    for file in ("README.md", "Install-Plugin.ps1", "Start-LocalV16.ps1", "skills/tia-v16/SKILL.md"):
        (root / file).parent.mkdir(exist_ok=True, parents=True)
        shutil.copyfile(template / file, root / file)
    launcher = root / "Start-LocalV16.ps1"
    server_hash = hashlib.sha256((root / "server/SiemensMCPServer.Mcp.exe").read_bytes()).hexdigest()
    adapter_hash = hashlib.sha256((root / "V16PluginHost.dll").read_bytes()).hexdigest()
    launcher.write_text(launcher.read_text(encoding="utf-8-sig").replace("@SERVER_SHA256@", server_hash)
                        .replace("@ADAPTER_SHA256@", adapter_hash),
                        encoding="utf-8-sig")
    readme = root / "README.md"
    readme.write_text(readme.read_text(encoding="utf-8").replace("../docs/v16/", "v16/"), encoding="utf-8")
    (root / "assets").mkdir()
    shutil.copyfile(repo / "assets/siemens-plc/siemens_plc_icon_128x128.png", root / "assets/tia.png")
    label = "博途 V16 工程助手"
    interface = dict(displayName=label, shortDescription="检查 PLC 程序、生成梯形图和变量表，复核 WinCC 工程。",
                     developerName="Links2008", category="Productivity", brandColor="#008781",
                     composerIcon="./assets/tia.png", logo="./assets/tia.png",
                     defaultPrompt=["检查 PLC 地址重叠和变量引用", "列出当前的博途 V16 工具"])
    identity = dict(name="tia-v16", version=version, description="适用于 TIA Portal V16 的 PLC 与 WinCC MCP 插件")
    overlay = dict(requires_local_executor=True, interface=interface)
    schema = "https://agent-plugins.org/schemas/1.0.0/"
    write_json(root / "plugin.json", {"$schema": schema + "plugin.schema.json", **identity,
               "repository": "https://github.com/Links2008/tia-v16-mcp", "license": "MIT",
               "extensions": {"com.openai": overlay}})
    write_json(root / ".codex-plugin/plugin.json", dict(**identity, **overlay, skills="./skills/", mcpServers="./.mcp.json"))
    command = dict(command="./server/SiemensMCPServer.Mcp.exe", cwd="./",
                   args=["--offline" if info["defaultProfile"] == "Offline" else "--tia-version=V16"])
    write_json(root / "mcp.json", {"$schema": schema + "mcp.schema.json",
               "mcpServers": {"tia-v16": dict(type="stdio", **command)}})
    write_json(root / ".mcp.json", {"mcpServers": {"tia-v16": command}})
    write_json(root / ".agents/plugins/marketplace.json", dict(name="links2008-tia",
               interface=dict(displayName="Links2008 · TIA Portal"), plugins=[dict(name="tia-v16",
               source=dict(source="local", path="./"), category="Productivity",
               policy=dict(installation="AVAILABLE", authentication="ON_INSTALL"))]))
    info["pluginVersion"] = version
    write_json(root / "v16-build.json", info)
    files = sorted(f for f in root.rglob("*") if f.is_file())
    write_json(root / "plugin-files.json", [dict(path=f.relative_to(root).as_posix(),
               sha256=hashlib.sha256(f.read_bytes()).hexdigest()) for f in files if f.name != "Install-Plugin.ps1"])
    if archive:
        archive.parent.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(archive, "x", zipfile.ZIP_DEFLATED) as package:
            for file in files + [root / "plugin-files.json"]:
                package.write(file, file.relative_to(root).as_posix())
        digest = hashlib.sha256(archive.read_bytes()).hexdigest()
        Path(str(archive) + ".sha256").write_text(f"{digest}  {archive.name}\n", encoding="ascii")
        print(f"{digest}  {archive}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("root", type=Path)
    parser.add_argument("version")
    parser.add_argument("--zip", type=Path)
    args = parser.parse_args()
    stage(args.root.resolve(), args.version, args.zip.resolve() if args.zip else None)

"""只用临时目录核对 V16 诊断；不启动博途，不连接设备。"""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[1] / "build" / "Test-V16Environment.ps1"
POWERSHELL = shutil.which("pwsh.exe") or "powershell.exe"


class EnvironmentTests(unittest.TestCase):
    def check_environment(self, root):
        result = subprocess.run(
            [POWERSHELL, "-NoProfile", "-File", str(SCRIPT), "-InstallRoot", str(root), "-Json"],
            capture_output=True, timeout=30,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
        )
        self.assertEqual(0, result.returncode, result.stderr.decode("utf-8", errors="replace"))
        return json.loads(result.stdout.decode("utf-8-sig"))

    def test_missing_installation_reports_unavailable_without_creating_files(self):
        with tempfile.TemporaryDirectory(prefix="tia-v16-check-") as temp:
            root = Path(temp) / "不存在的 博途 V16"
            result = self.check_environment(root)
            self.assertFalse(root.exists())
            self.assertFalse(result["readyForBuild"])
            self.assertFalse(result["nativeCompileVerified"])
            self.assertIn("TIA_NOT_FOUND", [x["code"] for x in result["issues"]])

    def test_text_diagnostic_creates_no_installation_marker_or_files(self):
        # On machines with V16 installed this exercises the success branch, too.
        with tempfile.TemporaryDirectory(prefix="v16-status-") as temp:
            env = dict(os.environ, LOCALAPPDATA=temp)
            env.pop("SIEMENS_MCP_DISABLE_STAR_PROMPT", None)
            result = subprocess.run([POWERSHELL, "-NoProfile", "-NonInteractive", "-File", str(SCRIPT)],
                                    env=env, capture_output=True, timeout=30,
                                    creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
            self.assertEqual(0, result.returncode, result.stderr.decode("utf-8", errors="replace"))
            self.assertNotIn(b"github.com", result.stdout)
            self.assertFalse((Path(temp) / "TIA-V16-MCP").exists())

    def test_empty_installation_reports_both_missing_api_files(self):
        with tempfile.TemporaryDirectory(prefix="tia-v16-check-") as temp:
            result = self.check_environment(Path(temp))
            self.assertIn("PORTAL_EXE_MISSING", [item["code"] for item in result["issues"]])
            self.assertFalse(result["portalExecutableFound"])
            self.assertEqual(2, len(result["assemblies"]))
            self.assertTrue(all(not a["validV16Assembly"] for a in result["assemblies"]))
            self.assertFalse(result["readyForBuild"])

    def test_fake_dlls_cannot_pass_and_are_never_modified(self):
        with tempfile.TemporaryDirectory(prefix="tia-v16-check-") as temp:
            root = Path(temp)
            api = root / "PublicAPI" / "V16"
            api.mkdir(parents=True)
            files = [api / "Siemens.Engineering.dll", api / "Siemens.Engineering.Hmi.dll"]
            for file in files:
                file.write_bytes(b"synthetic fixture, not a managed assembly")
            before = [hashlib.sha256(f.read_bytes()).hexdigest() for f in files]
            result = self.check_environment(root)
            self.assertFalse(result["readyForBuild"])
            self.assertTrue(all(a["exists"] for a in result["assemblies"]))
            self.assertTrue(all(not a["validV16Assembly"] for a in result["assemblies"]))
            self.assertEqual(before, [hashlib.sha256(f.read_bytes()).hexdigest() for f in files])

    def test_native_build_and_start_stop_before_launch_when_v16_is_missing(self):
        with tempfile.TemporaryDirectory(prefix="tia-v16-guard-") as temp:
            root = Path(temp)
            for script_name, extra in (("Build-V16.ps1", ["-Destination", str(root / "build")]),
                                       ("Start-V16.ps1", ["-PackageRoot", str(root / "package")])):
                result = subprocess.run(
                    [POWERSHELL, "-NoProfile", "-File", str(SCRIPT.parent / script_name),
                     "-Mode", "Native", "-InstallRoot", str(root / "missing"), *extra],
                    capture_output=True, timeout=30,
                    creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
                )
                self.assertNotEqual(0, result.returncode)
                self.assertIn("Openness", result.stderr.decode("utf-8", errors="replace"))
            self.assertEqual([], list(root.iterdir()))


if __name__ == "__main__":
    unittest.main()

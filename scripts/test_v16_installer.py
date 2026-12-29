"""Exercise the standalone installer with a local ZIP. Never call GitHub or touch a real client profile."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import tomllib
import unittest
import zipfile

REPO = Path(__file__).resolve().parents[1]
ASSET = "Siemens-V16-MCP-1.3.1-test-win-x64.zip"
PS = "powershell.exe"
FIXTURE = r"""
param([string]$Client, [string]$Mode, [switch]$AllowWrites)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
Set-Location -LiteralPath $env:V16_FIXTURE
function Invoke-RestMethod {
    param($Uri,$Headers)
    [IO.File]::WriteAllText((Join-Path $env:V16_FIXTURE 'queried'), 'fixture')
    [pscustomobject]@{ tag_name = 'v1.3.1-test'; assets = @(
        [pscustomobject]@{ name = $env:V16_ASSET; browser_download_url = 'zip' },
        [pscustomobject]@{ name = 'SHA256SUMS.txt'; browser_download_url = 'sum' }
    )}
}
function Invoke-WebRequest {
    param($Uri,$OutFile,[switch]$UseBasicParsing)
    if ($Uri -notin @('zip','sum')) { throw 'Unexpected fixture request' }
    if ($env:V16_MUTATE -and $Uri -eq 'zip') {
        [IO.File]::WriteAllText($env:V16_MUTATE, 'theme = "new user setting"')
    }
    $file = Join-Path $env:V16_FIXTURE $Uri
    if ($OutFile) { [IO.File]::Copy($file, $OutFile) }
    else { [pscustomobject]@{ Content = [IO.File]::ReadAllText($file) } }
}
$lock = $null
try {
    if ($env:V16_LOCK) {
        $lock = [IO.File]::Open($env:V16_LOCK, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    }
    & $env:V16_SCRIPT -Client $Client -Mode $Mode -InstallDir $env:V16_TARGET -AllowWrites:$AllowWrites -NoStarPrompt:($env:V16_SHOW_HINT -ne "1")
} finally { if ($lock) { $lock.Dispose() } }
"""


@unittest.skipUnless(os.name == "nt", "Windows installer")
class InstallerTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="tia installer ü ")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.user = self.root / "user"
        self.home = self.root / "Codex 目录"
        self.home.mkdir()
        self.target = self.root / "安装 $1 & tools"
        self.toml = self.home / "config.toml"
        self.cursor = self.user / ".cursor" / "mcp.json"
        self.cursor.parent.mkdir(parents=True)
        (self.root / "fixture.ps1").write_text(FIXTURE, encoding="utf-8-sig")
        self.env = dict(os.environ, V16_SCRIPT=str(REPO / "install.ps1"), V16_FIXTURE=str(self.root),
                        V16_ASSET=ASSET, V16_TARGET=str(self.target), CODEX_HOME=str(self.home),
                        USERPROFILE=str(self.user), LOCALAPPDATA=str(self.user / "Local"),
                        APPDATA=str(self.user / "Roaming"), TMP=str(self.root), TEMP=str(self.root))
        self.env.pop("PSMODULEPATH", None)
        self.package()

    def package(self, ready=True):
        with zipfile.ZipFile(self.root / "zip", "w") as z:
            z.writestr("server/SiemensMCPServer.Mcp.exe", b"fixture - never executed")
            z.writestr("server/settings.json", "{}")
            z.writestr("Test-V16Environment.ps1", "param([switch]$Json)\n'" + json.dumps(dict(
                readyForBuild=ready, portalExecutableFound=ready, opennessGroup="present",
                publicApiDirectory="D:/Portal V16/PublicAPI/V16", issues=[])) + "'")
        self.digest = hashlib.sha256((self.root / "zip").read_bytes()).hexdigest()
        (self.root / "sum").write_text(f"{self.digest}  {ASSET}\r\n", encoding="ascii")

    def install(self, client, mode="offline", writes=False, success=True):
        cmd = [PS, "-NoProfile", "-NonInteractive", "-File",
               self.root / "fixture.ps1", client, mode]
        if writes:
            cmd.append("-AllowWrites")
        result = subprocess.run(cmd, env=self.env, cwd=self.user, stdin=subprocess.DEVNULL, timeout=35,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW)
        message = result.stdout.decode("utf-8-sig", "replace")
        self.assertEqual(result.returncode == 0, success, message)
        return message

    def test_success_hint_is_optional_localized_and_shown_only_once(self):
        marker = self.user / "Local/TIA-V16-MCP/.star-prompted"
        self.env.update(V16_SHOW_HINT="1", SIEMENS_MCP_LANG="en", SIEMENS_MCP_DISABLE_STAR_PROMPT="1")
        self.assertNotIn("Star", self.install("none"))
        self.assertFalse(marker.exists())
        self.env.pop("SIEMENS_MCP_DISABLE_STAR_PROMPT")
        self.assertNotIn("Star", self.install("none", writes=True, success=False))
        self.assertFalse(marker.exists())
        message = self.install("none")
        self.assertIn("Star on GitHub", message)
        self.assertEqual(message.count("https://github.com/Links2008/tia-v16-mcp"), 1)
        self.assertTrue(marker.is_file())
        self.assertNotIn("Star", self.install("none"))
        self.assertEqual(tomllib.loads(message[message.index("[mcp_servers.tia-v16]"):])["mcp_servers"]["tia-v16"]["args"], [])

    def test_both_standalone_scripts_share_the_same_first_install_hint(self):
        def helper(script):
            text = (REPO / script).read_text(encoding="utf-8-sig")
            return text.split("function Show-FirstInstallStarPrompt {", 1)[1].split("\n}\n", 1)[0]
        self.assertEqual(helper("install.ps1"), helper("plugin-v16/Install-Plugin.ps1"))

    def test_offline_write_flag_fails_before_query_for_every_client(self):
        for client in ["codex", "none", "cursor", "codex-plugin"]:
            with self.subTest(client=client):
                self.install(client, writes=True, success=False)
        self.assertFalse((self.root / "queried").exists())
        self.assertFalse(self.target.exists())

    def test_printed_config_is_valid_toml_and_relative_paths_follow_shell_location(self):
        self.env["V16_TARGET"] = ".\\" + self.target.name
        message = self.install("none", "native", writes=True)
        snippet = message[message.index("[mcp_servers.tia-v16]"):]
        data = tomllib.loads(snippet)["mcp_servers"]["tia-v16"]
        self.assertEqual(["--tia-version=V16", "--allow-writes"], data["args"])
        # PowerShell can expand an 8.3 TEMP alias when resolving a relative path.
        command = Path(data["command"])
        expected = self.target / "server/SiemensMCPServer.Mcp.exe"
        self.assertTrue(command.is_absolute() and command.is_file())
        self.assertEqual(expected.resolve(strict=True), command.resolve(strict=True))
        self.assertTrue(command.samefile(expected))
        self.assertFalse((self.user / "Local/TIA-V16-MCP/.star-prompted").exists())

    def test_codex_honors_home_quotes_comments_bom_arrays_and_other_tables(self):
        raw = '''# 测试
notes = """user text
[mcp_servers.tia-v16]
command = "inside text"
"""
[  "mcp_servers" . 'tia-v16' ]  # retained
  "command" = 'old' # user comment
args = [
    "--old", # old args
]
enabled = false
startup_timeout_sec = 75
[mcp_servers.tia-v16.env]
LANG = "中文"
[mcp_servers.other]
command = "untouched"
'''
        before = raw.encode("utf-8-sig")
        self.toml.write_bytes(before)
        self.install("codex", "native", writes=True)
        data = self.toml.read_bytes()
        self.assertTrue(data.startswith(b"\xef\xbb\xbf"))
        self.assertNotIn(b"\r", data)
        self.assertIn(b"# user comment", data)
        obj = tomllib.loads(data.decode("utf-8-sig"))
        self.assertIn('command = "inside text"', obj["notes"])
        new = obj["mcp_servers"]["tia-v16"]
        self.assertEqual(self.target / "server/SiemensMCPServer.Mcp.exe", Path(new["command"]))
        self.assertEqual(["--tia-version=V16", "--allow-writes"], new["args"])
        self.assertFalse(new["enabled"])
        self.assertEqual(new["startup_timeout_sec"], 75)
        self.assertEqual(new["env"], {"LANG": "中文"})
        self.assertEqual(obj["mcp_servers"]["other"]["command"], "untouched")
        self.assertFalse((self.user / ".codex/config.toml").exists())
        self.assertEqual(before, next(self.home.glob("config.toml.bak.*")).read_bytes())
        self.install("codex")
        self.assertNotIn("--allow-writes", self.toml.read_text(encoding="utf-8-sig"))
        self.assertEqual(2, len(list(self.home.glob("config.toml.bak.*"))))
        current = self.toml.read_bytes()
        self.install("codex")
        self.assertEqual(current, self.toml.read_bytes())
        self.assertEqual(2, len(list(self.home.glob("config.toml.bak.*"))))

    def test_codex_insert_and_preserve_crlf_and_no_final_newline(self):
        before = b'[mcp_servers.tia-v16]\r\nenabled = true\r\n[other]\r\nvalue = 8'
        self.toml.write_bytes(before)
        self.install("codex")
        result = self.toml.read_bytes()
        self.assertNotIn(b"\n", result.replace(b"\r\n", b""))
        obj = tomllib.loads(result.decode())
        self.assertEqual(8, obj["other"]["value"])
        self.assertTrue(obj["mcp_servers"]["tia-v16"]["enabled"])
        self.assertEqual([], obj["mcp_servers"]["tia-v16"]["args"])

    def test_ambiguous_or_unreadable_configuration_prevents_installation(self):
        for raw in [b"[mcp_servers.tia-v16]\nurl='http://localhost'\n", b"mcp_servers = { 'tia-v16' = {} }\n",
                    b"[mcp_servers.tia-v16]\nargs = [\n", b"[mcp_servers.tia-v16]\n[mcp_servers.tia-v16]\n", b"#\xff"]:
            self.toml.write_bytes(raw)
            with self.subTest(raw=raw):
                self.install("codex", success=False)
                self.assertEqual(raw, self.toml.read_bytes())
                self.assertFalse(self.target.exists())
                self.assertFalse(list(self.home.glob("*.bak.*")))

    def test_json_update_keeps_unrelated_bytes_deep_values_and_target_options(self):
        deep = "untouched text with braces {} ] and comma ,"
        for _ in range(24):
            deep = {"nested": [deep]}
        other = json.dumps(dict(深层=deep, date="2026-12-28T12:13:14.123+03:00"), ensure_ascii=False)
        original = '{"unrelated": ' + other + ', "mcpServers":{"other": { "command" : "foo" }, "tia-v16":' \
                   '{"enabled":false,"env":{"TEST":"ok"},"command":"old","args":["--allow-writes"]}}}'
        self.cursor.write_text(original, encoding="utf-8")
        self.install("cursor")
        raw = self.cursor.read_text(encoding="utf-8")
        self.assertIn(other, raw)
        self.assertIn('{ "command" : "foo" }', raw)
        new = json.loads(raw)["mcpServers"]["tia-v16"]
        self.assertFalse(new["enabled"])
        self.assertEqual(new["env"], {"TEST": "ok"})
        self.assertEqual([], new["args"])
        self.assertEqual(self.target / "server/SiemensMCPServer.Mcp.exe", Path(new["command"]))
        self.assertEqual(original, next(self.cursor.parent.glob("*.bak.*")).read_text(encoding="utf-8"))

    def test_empty_json_missing_fields_and_non_object_conflicts(self):
        for raw in ('{"mcpServers":[]}', '[]', '{"mcpServers":{"tia-v16":{"url":"http://example.invalid"}}}',
                    '{"mcpServers":{"tia-v16":null}}', '{"mcpServers":{},"mcpServers":{}}'):
            with self.subTest(raw=raw):
                self.cursor.write_text(raw, encoding="utf-8")
                self.install("cursor", success=False)
                self.assertEqual(raw, self.cursor.read_text(encoding="utf-8"))
                self.assertFalse(self.target.exists())
        self.cursor.write_text('{"existing": true}', encoding="utf-8")
        self.install("cursor", "native")
        self.assertEqual(["--tia-version=V16"], json.loads(self.cursor.read_bytes())["mcpServers"]["tia-v16"]["args"])

    def test_jsonc_comments_and_url_tokens_remain_outside_the_replaced_fields(self):
        before = ('// comment contains { "mcpServers" : [] }\r\n'
                  '{"additional":"https://example.invalid/#path",/* [ } */"mcpServers": {'
                  '"tia-v16":{ "command" : /* keep here */ "replace" /* too */,'
                  '"args": ["--allow-writes"] // comment with ,: and } \r\n}}}')
        self.cursor.write_bytes(before.encode("utf8"))
        self.install("cursor")
        data = self.cursor.read_bytes().decode("utf8")
        self.assertEqual(before.replace('"replace"', json.dumps((self.target / "server/SiemensMCPServer.Mcp.exe").as_posix(),
                                                               ensure_ascii=False).replace("&", "\\u0026"))
                         .replace('["--allow-writes"]', '[]'), data.replace("&", "\\u0026"))

    def test_malformed_json_does_not_echo_private_configuration(self):
        self.cursor.write_bytes(b'{"private":"USER_DATA_SENTINEL", "mcpServers": [ }')
        message = self.install("cursor", success=False)
        self.assertNotIn("USER_DATA_SENTINEL", message)
        self.assertFalse(self.target.exists())

    def test_changed_client_file_stops_before_package_publication(self):
        self.env["V16_MUTATE"] = str(self.toml)
        for existing in (False, True):
            with self.subTest(existing=existing):
                if existing:
                    self.toml.write_bytes(b'theme = "old"')
                self.install("codex", success=False)
                self.assertEqual(b'theme = "new user setting"', self.toml.read_bytes())
                self.assertFalse(self.target.exists())
                self.assertFalse(list(self.home.glob("*.bak.*")))

    def test_config_or_package_lock_restores_the_previous_release(self):
        self.toml.write_bytes(b'theme = "retained"')
        self.target.mkdir()
        (self.target / "server").mkdir()
        exe = self.target / "server/SiemensMCPServer.Mcp.exe"
        settings = self.target / "server/settings.json"
        untouched = self.target / "user file.txt"
        exe.write_bytes(b"old edition")
        settings.write_bytes(b"old settings")
        untouched.write_bytes(b"preserved")
        for file in (self.toml, settings):
            with self.subTest(file=file.name):
                self.env["V16_LOCK"] = str(file)
                self.install("codex", success=False)
                self.assertEqual(b"old edition", exe.read_bytes())
                self.assertEqual(b"old settings", settings.read_bytes())
                self.assertEqual(b"preserved", untouched.read_bytes())
                self.assertEqual(b'theme = "retained"', self.toml.read_bytes())
                self.assertFalse((self.target / "Test-V16Environment.ps1").exists())
                self.assertFalse(list(self.target.glob(".tia-update-*")))
                self.assertFalse(list(self.home.glob("config.toml.*")))
        self.env.pop("V16_LOCK")
        self.install("codex")
        self.assertEqual(b"fixture - never executed", exe.read_bytes())
        self.assertEqual(b"preserved", untouched.read_bytes())

    def test_checksum_for_another_package_does_not_authorize_installation(self):
        (self.root / "sum").write_text(f"{self.digest}  wrong.zip\n{'a'*64}  {ASSET}\n", encoding="ascii")
        self.install("none", success=False)
        self.assertFalse(self.target.exists())

    def test_missing_openness_stops_native_before_any_install_or_client_change(self):
        self.package(ready=False)
        self.install("codex", "native", success=False)
        self.assertFalse(self.target.exists())
        self.assertFalse(self.toml.exists())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--powershell", default=PS)
    options, rest = parser.parse_known_args()
    PS = shutil.which(options.powershell) or options.powershell
    unittest.main(argv=["installer", *rest], verbosity=2)

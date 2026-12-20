"""Tests for security/vulnmgmt (standard library unittest; run: python3 -m unittest discover -s tests/security)."""
import datetime as dt
import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "security" / "vulnmgmt"))
import vulnmgmt  # noqa: E402


def write(d, name, obj):
    p = Path(d) / name
    p.write_text(json.dumps(obj) if not isinstance(obj, str) else obj, encoding="utf-8")
    return str(p)


GRYPE = {"matches": [
    {"vulnerability": {"id": "GHSA-aaaa-bbbb-cccc", "severity": "High", "cvss": [{"metrics": {"baseScore": 7.5}}],
                       "fix": {"versions": ["2026.0.0"], "state": "fixed"}},
     "relatedVulnerabilities": [{"id": "CVE-2026-48798", "cvss": [{"metrics": {"baseScore": 7.1}}]}],
     "artifact": {"name": "SSH.NET", "version": "2024.2.0", "type": "dotnet", "purl": "pkg:nuget/SSH.NET@2024.2.0", "locations": []}},
    {"vulnerability": {"id": "CVE-2026-11111", "severity": "Critical", "cvss": [], "fix": {"versions": [], "state": "not-fixed"}},
     "relatedVulnerabilities": [],
     "artifact": {"name": "runtimepack.Microsoft.NETCore.App.Runtime.win-x64", "version": "8.0.1", "type": "dotnet", "purl": "", "locations": []}},
]}
OSV = {"results": [{"source": {"path": "sbom.cdx.json", "type": "sbom"}, "packages": [
    {"package": {"name": "SSH.NET", "version": "2024.2.0", "ecosystem": "NuGet"},
     "vulnerabilities": [{"id": "GHSA-aaaa-bbbb-cccc", "aliases": ["CVE-2026-48798"], "summary": "scp traversal",
                          "database_specific": {"severity": "HIGH"},
                          "affected": [{"ranges": [{"events": [{"introduced": "0"}, {"fixed": "2026.0.0"}]}]}]}],
     "groups": [{"ids": ["GHSA-aaaa-bbbb-cccc"], "aliases": ["CVE-2026-48798"], "max_severity": "7.1"}]}]}]}
DOTNET = {"version": 1, "projects": [
    {"path": "src/Veraxfer.Delivery/Veraxfer.Delivery.csproj", "frameworks": [{"framework": "net8.0",
        "topLevelPackages": [{"id": "SSH.NET", "resolvedVersion": "2024.2.0",
                              "vulnerabilities": [{"severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-aaaa-bbbb-cccc"}]}],
        "transitivePackages": [{"id": "BouncyCastle.Cryptography", "resolvedVersion": "2.4.0"}]}]},
    {"path": "tests/Veraxfer.Tests/Veraxfer.Tests.csproj", "frameworks": [{"framework": "net8.0",
        "topLevelPackages": [{"id": "xunit", "resolvedVersion": "2.9.0"}], "transitivePackages": []}]}]}
CONFIG = {"product": "Test", "dev_projects": ["Veraxfer.Tests"], "exceptions_file": "exceptions.json",
          "policy": {"block_critical": True, "block_high": True, "block_kev": True, "epss_likely": 0.1}}


class VulnMgmtTests(unittest.TestCase):
    def setUp(self):
        self.d = tempfile.mkdtemp()
        self.cfg = write(self.d, "vulnmgmt.json", CONFIG)
        write(self.d, "exceptions.json", {"exceptions": []})
        self.g = write(self.d, "grype.json", GRYPE)
        self.o = write(self.d, "osv.json", OSV)
        self.n = write(self.d, "dotnet.json", DOTNET)
        self.inv = str(Path(self.d) / "inv.json")
        self.assertEqual(0, vulnmgmt.main(["nuget", self.n, "--config", self.cfg, "-o", self.inv]))

    def triage(self, release="v0.1.0", extra=()):
        out = str(Path(self.d) / f"t-{release}.json")
        rc = vulnmgmt.main(["triage", "--config", self.cfg, "--release", release, "--grype", self.g, "--osv", self.o,
                            "--dotnet", self.n, "--inventory", self.inv, "--offline", "-o", out, *extra])
        self.assertEqual(0, rc)
        return out, json.loads(Path(out).read_text())

    def test_three_tools_one_finding(self):
        _, doc = self.triage()
        ssh = [f for f in doc["findings"] if f["package"] == "SSH.NET"]
        self.assertEqual(1, len(ssh), "the same advisory from grype, osv and dotnet must merge into one finding")
        f = ssh[0]
        self.assertEqual("CVE-2026-48798", f["id"])
        self.assertEqual(["dotnet-nuget-audit", "grype", "osv-scanner"], f["tools"])
        self.assertEqual(["2026.0.0"], f["fixed"])
        self.assertEqual("direct", f["dependency"])
        self.assertEqual("runtime", f["scope"])
        self.assertEqual(7.5, f["cvss"])
        self.assertIn("fix available", f["status"])

    def test_bundled_runtime_is_runtime(self):
        _, doc = self.triage()
        rt = [f for f in doc["findings"] if "NETCore" in f["package"]][0]
        self.assertEqual("bundled runtime", rt["dependency"])
        self.assertEqual("critical", rt["severity"])

    def test_gate_blocks_and_aggregates_releases(self):
        a, _ = self.triage("v0.1.0")
        b, _ = self.triage("main")
        agg = str(Path(self.d) / "agg.json")
        self.assertEqual(0, vulnmgmt.main(["aggregate", a, b, "-o", agg]))
        doc = json.loads(Path(agg).read_text())
        self.assertEqual(["main", "v0.1.0"], doc["findings"][0]["releases"])
        self.assertEqual(1, vulnmgmt.main(["gate", agg, "--config", self.cfg]))

    def test_exception_unblocks_until_it_expires(self):
        future = (dt.date.today() + dt.timedelta(days=30)).isoformat()
        past = (dt.date.today() - dt.timedelta(days=1)).isoformat()
        base = {"justification": "j", "owner": "o", "approved_by": "a", "mitigation": "m"}
        exc = {"exceptions": [{**base, "id": "CVE-2026-48798", "package": "SSH.NET", "expires": future},
                              {**base, "id": "CVE-2026-11111", "package": "*", "expires": future}]}
        write(self.d, "exceptions.json", exc)
        out, _ = self.triage()
        self.assertEqual(0, vulnmgmt.main(["gate", out, "--config", self.cfg]))
        exc["exceptions"][0]["expires"] = past
        write(self.d, "exceptions.json", exc)
        out, _ = self.triage()
        self.assertEqual(1, vulnmgmt.main(["gate", out, "--config", self.cfg]))

    def test_incomplete_exception_is_an_error_not_a_pass(self):
        write(self.d, "exceptions.json", {"exceptions": [{"id": "CVE-1", "package": "x", "expires": "2030-01-01"}]})
        rc = vulnmgmt.main(["triage", "--config", self.cfg, "--release", "r", "--grype", self.g, "--offline", "-o", str(Path(self.d) / "x.json")])
        self.assertEqual(2, rc)

    def test_broken_scanner_output_is_an_error_not_clean(self):
        bad = write(self.d, "bad.json", "{ truncated")
        rc = vulnmgmt.main(["triage", "--config", self.cfg, "--release", "r", "--grype", bad, "--offline", "-o", str(Path(self.d) / "x.json")])
        self.assertEqual(2, rc)
        wrong = write(self.d, "wrong.json", {"something": "else"})
        rc = vulnmgmt.main(["triage", "--config", self.cfg, "--release", "r", "--osv", wrong, "--offline", "-o", str(Path(self.d) / "x.json")])
        self.assertEqual(2, rc)

    def test_stale_database_is_an_error(self):
        old = (dt.datetime.now(dt.timezone.utc) - dt.timedelta(days=5)).isoformat()
        fresh = (dt.datetime.now(dt.timezone.utc) - dt.timedelta(hours=3)).isoformat()
        self.assertEqual(2, vulnmgmt.main(["db-check", write(self.d, "s1.json", {"built": old, "valid": True})]))
        self.assertEqual(0, vulnmgmt.main(["db-check", write(self.d, "s2.json", {"built": fresh, "valid": True})]))
        self.assertEqual(0, vulnmgmt.main(["db-check", write(self.d, "s3.txt", f"Path: x\nSchema: v6\nBuilt: {fresh}\nStatus: valid\n")]))
        self.assertEqual(2, vulnmgmt.main(["db-check", write(self.d, "s4.txt", "nothing useful")]))

    def test_missing_sbom_blocks(self):
        out, _ = self.triage()
        write(self.d, "exceptions.json", {"exceptions": []})
        rc = vulnmgmt.main(["gate", out, "--config", self.cfg, "--require", str(Path(self.d) / "nope.cdx.json")])
        self.assertEqual(2, rc)

    def test_dotnet_vulns_is_structured(self):
        self.assertEqual(1, vulnmgmt.main(["dotnet-vulns", self.n]))
        clean = write(self.d, "clean.json", {"version": 1, "projects": [{"path": "a.csproj", "frameworks": []}]})
        self.assertEqual(0, vulnmgmt.main(["dotnet-vulns", clean]))
        self.assertEqual(2, vulnmgmt.main(["dotnet-vulns", write(self.d, "junk.json", {"x": 1})]))

    def test_required_component_proves_coverage(self):
        a = write(self.d, "c.cdx.json", {"bomFormat": "CycloneDX", "components": [{"name": "SSH.NET", "version": "2026.0.0", "purl": "pkg:nuget/SSH.NET@2026.0.0"}]})
        out = str(Path(self.d) / "r.cdx.json")
        self.assertEqual(0, vulnmgmt.main(["merge-sbom", a, "-o", out, "--require-component", "ssh.net"]))
        self.assertEqual(2, vulnmgmt.main(["merge-sbom", a, "-o", out, "--require-component", "Microsoft.NETCore.App|coreclr"]))

    def test_merge_sbom_and_report(self):
        a = write(self.d, "a.cdx.json", {"bomFormat": "CycloneDX", "specVersion": "1.6", "components": [{"name": "SSH.NET", "version": "2026.0.0", "purl": "pkg:nuget/SSH.NET@2026.0.0"}]})
        b = write(self.d, "b.cdx.json", {"bomFormat": "CycloneDX", "specVersion": "1.6", "components": [
            {"name": "SSH.NET", "version": "2026.0.0", "purl": "pkg:nuget/SSH.NET@2026.0.0?x=1"},
            {"name": "runtimepack.Microsoft.NETCore.App.Runtime.win-x64", "version": "8.0.22", "purl": "pkg:nuget/runtimepack.Microsoft.NETCore.App.Runtime.win-x64@8.0.22"}]})
        out = str(Path(self.d) / "m.cdx.json")
        self.assertEqual(0, vulnmgmt.main(["merge-sbom", a, b, "-o", out, "--release", "v0.1.0"]))
        self.assertEqual(2, len(json.loads(Path(out).read_text())["components"]))
        t, _ = self.triage()
        agg = str(Path(self.d) / "agg.json")
        vulnmgmt.main(["aggregate", t, "-o", agg])
        md = str(Path(self.d) / "STATUS.md")
        self.assertEqual(0, vulnmgmt.main(["report", agg, "--config", self.cfg, "--sbom", out, "-o", md]))
        text = Path(md).read_text()
        self.assertIn("CVE-2026-48798", text)
        self.assertIn("not a claim that there are zero vulnerabilities", text)

    def support(self, eol):
        sbom = write(self.d, "rt.cdx.json", {"bomFormat": "CycloneDX", "components": [
            {"name": "runtimepack.Microsoft.NETCore.App.Runtime.win-x64", "version": "8.0.34", "purl": ""}]})
        index = write(self.d, "index.json", {"releases-index": [{"channel-version": "8.0", "eol-date": eol}]})
        _, doc = self.triage(extra=("--sbom", sbom, "--dotnet-releases", index))
        return [f for f in doc["findings"] if "END-OF-SUPPORT" in f["id"]]

    def test_a_bundled_dotnet_without_support_blocks(self):
        found = self.support("2020-01-01")
        self.assertEqual(["DOTNET-8.0-END-OF-SUPPORT"], [f["id"] for f in found])
        self.assertEqual("high, shipped, no approved exception", vulnmgmt.blocking(found[0], CONFIG["policy"]))
        self.assertIn("no security fixes since 2020-01-01", found[0]["status"])

    def test_a_supported_dotnet_is_no_finding(self):
        self.assertEqual([], self.support("2999-01-01"))

    def test_an_unknown_dotnet_version_is_an_error_not_clean(self):
        sbom = write(self.d, "rt.cdx.json", {"components": [{"name": "Microsoft.NETCore.App.Runtime.win-x64", "version": "99.0.1"}]})
        with self.assertRaises(vulnmgmt.CheckError):
            vulnmgmt.from_dotnet_support([sbom], {"releases-index": [{"channel-version": "8.0", "eol-date": "2999-01-01"}]})

    def test_every_copied_in_library_file_is_declared_with_its_hash(self):
        """Updating or adding a file in vendor/ means updating security/vendored.cdx.json, or the scan looks at the wrong version."""
        root = Path(__file__).resolve().parents[2]
        doc = json.loads((root / "security" / "vendored.cdx.json").read_text(encoding="utf-8"))
        said = {f["name"]: f["hashes"][0]["content"] for c in doc["components"] for f in c["components"]}
        there = {}
        for p in (root / "src" / "Veraxfer.Remote" / "vendor").iterdir():
            if not p.name.startswith("LICENSE"):
                # Git may check text out with Windows line ends; the hash is of what is committed.
                there[p.relative_to(root).as_posix()] = hashlib.sha256(p.read_bytes().replace(b"\r\n", b"\n")).hexdigest()
        self.assertEqual(there, said)


if __name__ == "__main__":
    unittest.main()

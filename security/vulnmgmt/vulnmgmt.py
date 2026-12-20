#!/usr/bin/env python3
"""
vulnmgmt - continuous vulnerability management for Adeeb's apps (VeraXfer, PDFBrick, AdeeboMeter ...).

Standard library only. Runs in CI / maintainer infrastructure, never inside the apps.

Pipeline (each step is a subcommand, so other projects can use the parts they need):

  merge-sbom    join CycloneDX SBOMs (source graph + scanned release artifact) into one SBOM per release
  nuget         read `dotnet list package --include-transitive --format json` -> direct/transitive, runtime/dev
  dotnet-vulns  structured check of `dotnet list package --vulnerable --format json` (no text matching)
  db-check      the scanner's vulnerability database must be fresh, or the run fails
  triage        normalise Grype + OSV + NuGet results, deduplicate by advisory aliases, enrich with EPSS and
                CISA KEV, apply exceptions, record everything per finding
  aggregate     merge per-release triage files: one finding lists every affected release
  gate          the release decision: exit 1 when the policy blocks, 2 when anything could not be checked
  report        SECURITY-STATUS.md: last scan, database freshness, covered components, unresolved findings

Exit codes everywhere: 0 = ok, 1 = policy says no, 2 = something could not be checked (never treated as clean).
"""
from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import re
import sys
import urllib.request
from pathlib import Path

SEVERITY_ORDER = {"critical": 4, "high": 3, "medium": 2, "moderate": 2, "low": 1, "negligible": 0, "unknown": -1, "": -1}
EPSS_URL = "https://api.first.org/data/v1/epss?cve="
KEV_URL = "https://www.cisa.gov/sites/default/files/feeds/known_exploited_vulnerabilities.json"
DOTNET_URL = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json"
UTC = dt.timezone.utc


class CheckError(Exception):
    """Something could not be checked. Callers exit 2: an unchecked result is never a clean result."""


# ---------------------------------------------------------------- helpers

def now() -> dt.datetime:
    return dt.datetime.now(UTC)


def load_json(path: str | Path) -> object:
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, json.JSONDecodeError) as e:
        raise CheckError(f"cannot read {path}: {e}") from e


def save_json(path: str | Path, data: object) -> None:
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        json.dump(data, f, indent=2, sort_keys=True)
        f.write("\n")


def fetch_json(url: str, timeout: int = 60) -> object:
    if not url.startswith("https://"):
        raise CheckError(f"refusing non-HTTPS URL {url}")
    req = urllib.request.Request(url, headers={"User-Agent": "vulnmgmt/1 (CI)"})
    try:
        # https only (checked above) and only the three fixed feed hosts
        with urllib.request.urlopen(req, timeout=timeout) as r:  # nosec B310
            if r.status != 200:
                raise CheckError(f"{url} answered {r.status}")
            return json.loads(r.read(50_000_000).decode("utf-8"))
    except (OSError, ValueError) as e:
        raise CheckError(f"cannot fetch {url}: {e}") from e


def sev(name: str | None) -> str:
    n = (name or "").strip().lower()
    return "medium" if n == "moderate" else (n if n in SEVERITY_ORDER else "unknown")


def worst(*names: str) -> str:
    return max((sev(n) for n in names), key=lambda s: SEVERITY_ORDER[s], default="unknown")


def sev_from_score(score: float | None) -> str:
    if score is None:
        return "unknown"
    return "critical" if score >= 9 else "high" if score >= 7 else "medium" if score >= 4 else "low" if score > 0 else "unknown"


def norm_pkg(name: str) -> str:
    return (name or "").strip().lower()


def purl_key(purl: str) -> str:
    return purl.split("?")[0].split("#")[0].lower() if purl else ""


# ---------------------------------------------------------------- merge-sbom

def cmd_merge_sbom(a: argparse.Namespace) -> int:
    """Union of components (by package URL, else name@version). The first SBOM's metadata is kept."""
    docs = [load_json(p) for p in a.inputs]
    for p, d in zip(a.inputs, docs):
        if not isinstance(d, dict) or d.get("bomFormat") != "CycloneDX":
            raise CheckError(f"{p} is not a CycloneDX JSON SBOM")
    out = dict(docs[0])
    seen: dict[str, dict] = {}
    for d in docs:
        for c in d.get("components", []) or []:
            key = purl_key(c.get("purl", "")) or f"{c.get('name', '')}@{c.get('version', '')}".lower()
            if key and key not in seen:
                seen[key] = c
    out["components"] = sorted(seen.values(), key=lambda c: (c.get("name", ""), c.get("version", "")))
    meta = dict(out.get("metadata") or {})
    meta["timestamp"] = now().strftime("%Y-%m-%dT%H:%M:%SZ")
    props = [p for p in meta.get("properties", []) if p.get("name") != "vulnmgmt:release"]
    if a.release:
        props.append({"name": "vulnmgmt:release", "value": a.release})
    meta["properties"] = props
    out["metadata"] = meta
    if not out["components"]:
        raise CheckError("merged SBOM has no components")
    for pattern in a.require_component or []:
        hits = [c for c in out["components"] if re.search(pattern, f"{c.get('name', '')} {c.get('purl', '')}", re.I)]
        if not hits:
            raise CheckError(f"no component matches '{pattern}': the scan cannot see something that ships")
        names = sorted({str(c.get("name", "")) + " " + str(c.get("version", "?")) for c in hits})
        print(f"covered: {pattern} -> {', '.join(names[:6])}")
    save_json(a.output, out)
    print(f"merged {len(a.inputs)} SBOMs: {len(out['components'])} components -> {a.output}")
    return 0


# ---------------------------------------------------------------- nuget inventory and structured vulnerability check

def read_dotnet_list(path: str) -> list[dict]:
    doc = load_json(path)
    if not isinstance(doc, dict) or "projects" not in doc:
        raise CheckError(f"{path}: not the output of `dotnet list package --format json`")
    if doc.get("problems"):
        raise CheckError(f"{path}: dotnet reported problems: {doc['problems']}")
    rows = []
    for proj in doc["projects"]:
        pname = Path(proj.get("path", "")).stem
        for fw in proj.get("frameworks", []) or []:
            for kind in ("topLevelPackages", "transitivePackages"):
                for p in fw.get(kind, []) or []:
                    rows.append({
                        "project": pname, "framework": fw.get("framework", ""), "id": p.get("id", ""),
                        "version": p.get("resolvedVersion", ""), "direct": kind == "topLevelPackages",
                        "vulnerabilities": p.get("vulnerabilities", []) or [],
                    })
    return rows


def cmd_nuget(a: argparse.Namespace) -> int:
    cfg = load_json(a.config)
    dev = set(cfg.get("dev_projects", []))
    inv: dict[str, dict] = {}
    for row in read_dotnet_list(a.input):
        key = f"{norm_pkg(row['id'])}@{row['version']}"
        e = inv.setdefault(key, {"name": row["id"], "version": row["version"], "direct": False, "projects": [], "runtime": False})
        e["direct"] = e["direct"] or row["direct"]
        if row["project"] not in e["projects"]:
            e["projects"].append(row["project"])
        e["runtime"] = e["runtime"] or row["project"] not in dev
    save_json(a.output, inv)
    print(f"inventory: {len(inv)} NuGet packages ({sum(1 for e in inv.values() if e['runtime'])} shipped) -> {a.output}")
    for e in sorted(inv.values(), key=lambda e: (not e["runtime"], not e["direct"], e["name"].lower())):
        print(f"  {'shipped' if e['runtime'] else 'dev    '} {'direct    ' if e['direct'] else 'transitive'} {e['name']} {e['version']}")
    return 0


def cmd_dotnet_vulns(a: argparse.Namespace) -> int:
    rows = read_dotnet_list(a.input)
    hits = [r for r in rows if r["vulnerabilities"]]
    for r in hits:
        for v in r["vulnerabilities"]:
            print(f"VULNERABLE {r['project']}: {r['id']} {r['version']} [{v.get('severity')}] {v.get('advisoryurl')}")
    print(f"dotnet: {len(rows)} package references checked, {len(hits)} with advisories")
    return 1 if hits else 0


# ---------------------------------------------------------------- database freshness

def cmd_db_check(a: argparse.Namespace) -> int:
    text = Path(a.status).read_text(encoding="utf-8", errors="replace")
    built = None
    try:
        doc = json.loads(text)
        built = doc.get("built") or doc.get("Built") or (doc.get("db") or {}).get("built")
        if doc.get("valid") is False or str(doc.get("status", "valid")).lower() not in ("valid", ""):
            raise CheckError(f"scanner database is not valid: {doc}")
    except json.JSONDecodeError:
        m = re.search(r"Built:\s*(\S+)", text)
        built = m.group(1) if m else None
        if re.search(r"Status:\s*(?!valid)\w+", text, re.I):
            raise CheckError("scanner database status is not valid")
    if not built:
        raise CheckError("cannot tell when the vulnerability database was built")
    when = dt.datetime.fromisoformat(str(built).replace("Z", "+00:00"))
    if when.tzinfo is None:
        when = when.replace(tzinfo=UTC)
    age = now() - when
    print(f"vulnerability database built {when:%Y-%m-%d %H:%M} UTC ({age.total_seconds() / 3600:.1f} h ago)")
    if age > dt.timedelta(hours=a.max_age_hours):
        raise CheckError(f"vulnerability database is {age} old (limit {a.max_age_hours} h)")
    if a.output:
        save_json(a.output, {"built": when.isoformat(), "checked": now().isoformat(), "age_hours": round(age.total_seconds() / 3600, 1)})
    return 0


# ---------------------------------------------------------------- enrichment feeds health

def cmd_feeds_check(a: argparse.Namespace) -> int:
    """EPSS and CISA KEV must answer in the expected shape, even on a run with no CVEs to enrich."""
    cat = fetch_json(KEV_URL)
    if not isinstance(cat, dict) or not cat.get("vulnerabilities"):
        raise CheckError("CISA KEV catalog is empty or has an unexpected shape")
    if not any(v.get("cveID") == "CVE-2021-44228" for v in cat["vulnerabilities"]):
        raise CheckError("CISA KEV catalog does not list CVE-2021-44228: treating the feed as broken")
    page = fetch_json(EPSS_URL + "CVE-2021-44228")
    if not isinstance(page, dict) or page.get("status") != "OK" or not page.get("data"):
        raise CheckError("EPSS did not answer for a known CVE")
    print(f"feeds ok: KEV catalog {cat.get('catalogVersion')} ({len(cat['vulnerabilities'])} entries), EPSS model date {page['data'][0].get('date')}")
    return 0


# ---------------------------------------------------------------- triage

def from_grype(path: str) -> list[dict]:
    doc = load_json(path)
    if not isinstance(doc, dict) or "matches" not in doc:
        raise CheckError(f"{path}: not Grype JSON output")
    out = []
    for m in doc["matches"]:
        v, art = m.get("vulnerability", {}), m.get("artifact", {})
        ids = {v.get("id", "")} | {r.get("id", "") for r in m.get("relatedVulnerabilities", []) or []}
        scores = [c.get("metrics", {}).get("baseScore") for c in (v.get("cvss") or []) + [c for r in m.get("relatedVulnerabilities", []) or [] for c in (r.get("cvss") or [])]]
        scores = [s for s in scores if isinstance(s, (int, float))]
        out.append({
            "ids": sorted(i for i in ids if i), "package": art.get("name", ""), "version": art.get("version", ""),
            "purl": art.get("purl", ""), "type": art.get("type", ""), "severity": sev(v.get("severity")),
            "cvss": max(scores) if scores else None, "fixed": sorted(set((v.get("fix") or {}).get("versions") or [])),
            "tools": ["grype"], "locations": sorted({l.get("path", "") for l in art.get("locations", []) or []} - {""}),
            "summary": v.get("description", "")[:300],
        })
    return out


def from_osv(path: str) -> list[dict]:
    doc = load_json(path)
    if not isinstance(doc, dict) or "results" not in doc:
        raise CheckError(f"{path}: not OSV-Scanner JSON output")
    out = []
    for res in doc.get("results") or []:
        for pk in res.get("packages") or []:
            p = pk.get("package", {})
            vulns = {v.get("id"): v for v in pk.get("vulnerabilities") or []}
            for g in pk.get("groups") or [{"ids": [i]} for i in vulns]:
                ids = set(g.get("ids", [])) | set(g.get("aliases", []) or [])
                for i in g.get("ids", []):
                    ids |= set((vulns.get(i) or {}).get("aliases", []) or [])
                fixed, label = set(), ""
                for i in g.get("ids", []):
                    v = vulns.get(i) or {}
                    label = worst(label, (v.get("database_specific") or {}).get("severity", ""))
                    for aff in v.get("affected", []) or []:
                        for rng in aff.get("ranges", []) or []:
                            fixed |= {e["fixed"] for e in rng.get("events", []) if "fixed" in e}
                try:
                    score = float(g.get("max_severity")) if g.get("max_severity") not in (None, "") else None
                except ValueError:
                    score = None
                out.append({
                    "ids": sorted(i for i in ids if i), "package": p.get("name", ""), "version": p.get("version", ""),
                    "purl": "", "type": p.get("ecosystem", ""), "severity": worst(label, sev_from_score(score)),
                    "cvss": score, "fixed": sorted(fixed), "tools": ["osv-scanner"], "locations": [res.get("source", {}).get("path", "")],
                    "summary": next(((vulns.get(i) or {}).get("summary", "") for i in g.get("ids", []) if vulns.get(i)), "")[:300],
                })
    return out


def from_dotnet(path: str) -> list[dict]:
    out = []
    for r in read_dotnet_list(path):
        for v in r["vulnerabilities"]:
            url = v.get("advisoryurl", "")
            out.append({
                "ids": [url.rstrip("/").rsplit("/", 1)[-1]] if url else [], "package": r["id"], "version": r["version"],
                "purl": "", "type": "nuget", "severity": sev(v.get("severity")), "cvss": None, "fixed": [],
                "tools": ["dotnet-nuget-audit"], "locations": [r["project"]], "summary": url,
            })
    return out


def from_dotnet_support(sboms: list[str], index: object) -> list[dict]:
    """A bundled .NET that Microsoft no longer supports. Advisories stop naming a version once its support ends, so the
    scanners find nothing in it however many holes are fixed in the versions after it."""
    channels = {c.get("channel-version"): c for c in index.get("releases-index", [])} if isinstance(index, dict) else {}
    if not channels:
        raise CheckError("the .NET release list has an unexpected shape")
    out = []
    for p in sboms:
        for c in load_json(p).get("components", []) or []:
            name, version = str(c.get("name", "")), str(c.get("version", ""))
            if not re.search(r"Microsoft\.(NETCore|WindowsDesktop|AspNetCore)\.App\.Runtime", name, re.I):
                continue
            channel = ".".join(version.split(".")[:2])
            row = channels.get(channel)
            if row is None or not row.get("eol-date"):
                raise CheckError(f"{name} {version}: the .NET release list does not say how long {channel} is supported")
            if dt.date.fromisoformat(row["eol-date"]) < now().date():
                out.append({
                    "ids": [f"DOTNET-{channel}-END-OF-SUPPORT"], "package": name, "version": version, "purl": c.get("purl", ""),
                    "type": "dotnet", "severity": "high", "cvss": None, "fixed": [], "tools": ["dotnet-support"], "locations": [],
                    "summary": f".NET {channel} gets no security fixes since {row['eol-date']}. Move to a supported version.",
                })
    return out


def dedupe(raw: list[dict]) -> list[dict]:
    """One finding per (package, version, advisory) - advisories match through any shared alias (CVE, GHSA, OSV)."""
    merged: list[dict] = []
    for r in raw:
        target = None
        for f in merged:
            if norm_pkg(f["package"]) == norm_pkg(r["package"]) and f["version"] == r["version"] and set(f["ids"]) & set(r["ids"]):
                target = f
                break
        if target is None:
            merged.append({**r, "ids": list(r["ids"]), "tools": list(r["tools"])})
            continue
        target["ids"] = sorted(set(target["ids"]) | set(r["ids"]))
        target["tools"] = sorted(set(target["tools"]) | set(r["tools"]))
        target["fixed"] = sorted(set(target["fixed"]) | set(r["fixed"]))
        target["locations"] = sorted(set(target["locations"]) | set(r["locations"]))
        target["severity"] = worst(target["severity"], r["severity"])
        scores = [s for s in (target["cvss"], r["cvss"]) if s is not None]
        target["cvss"] = max(scores) if scores else None
        target["purl"] = target["purl"] or r["purl"]
        target["summary"] = target["summary"] or r["summary"]
    for f in merged:
        cves = [i for i in f["ids"] if i.startswith("CVE-")]
        ghsa = [i for i in f["ids"] if i.startswith("GHSA-")]
        f["id"] = (cves or ghsa or f["ids"] or ["UNKNOWN"])[0]
    return merged


def load_exceptions(path: str | None) -> list[dict]:
    if not path or not Path(path).exists():
        return []
    doc = load_json(path)
    items = doc.get("exceptions", []) if isinstance(doc, dict) else []
    required = ("id", "package", "justification", "owner", "expires", "mitigation", "approved_by")
    for e in items:
        missing = [k for k in required if not str(e.get(k, "")).strip()]
        if missing:
            raise CheckError(f"exception {e.get('id', '?')} is missing {', '.join(missing)}")
        try:
            dt.date.fromisoformat(e["expires"])
        except ValueError as ex:
            raise CheckError(f"exception {e['id']}: expires must be YYYY-MM-DD") from ex
    return items


def classify(f: dict, inventory: dict) -> None:
    key = f"{norm_pkg(f['package'])}@{f['version']}"
    inv = inventory.get(key)
    name = f["package"].lower()
    runtime_pack = any(k in name for k in ("microsoft.netcore.app", "microsoft.windowsdesktop.app", "microsoft.aspnetcore.app"))
    if inv:
        f["dependency"] = "direct" if inv["direct"] else "transitive"
        f["scope"] = "runtime" if inv["runtime"] else "development"
        f["projects"] = inv["projects"]
    elif runtime_pack or name in (".net", "microsoft .net", "dotnet", ".net runtime"):
        f["dependency"] = "bundled runtime"
        f["scope"] = "runtime"
        f["projects"] = []
    else:
        # found in the shipped artifact but not in the source graph: it ships, so it counts as runtime
        f["dependency"] = "bundled (artifact)"
        f["scope"] = "runtime"
        f["projects"] = []


def enrich(findings: list[dict], offline: bool) -> dict:
    cves = sorted({i for f in findings for i in f["ids"] if i.startswith("CVE-")})
    meta = {"kev_catalog": None, "epss_date": None}
    kev: dict[str, dict] = {}
    epss: dict[str, dict] = {}
    if cves and not offline:
        cat = fetch_json(KEV_URL)
        if not isinstance(cat, dict) or "vulnerabilities" not in cat:
            raise CheckError("CISA KEV catalog has an unexpected shape")
        meta["kev_catalog"] = cat.get("catalogVersion") or cat.get("dateReleased")
        kev = {v["cveID"]: v for v in cat["vulnerabilities"] if "cveID" in v}
        for i in range(0, len(cves), 80):
            page = fetch_json(EPSS_URL + ",".join(cves[i:i + 80]))
            if not isinstance(page, dict) or page.get("status") != "OK":
                raise CheckError("EPSS API did not answer OK")
            for row in page.get("data", []):
                epss[row["cve"]] = row
                meta["epss_date"] = row.get("date", meta["epss_date"])
    for f in findings:
        f_cves = [i for i in f["ids"] if i.startswith("CVE-")]
        k = next((kev[c] for c in f_cves if c in kev), None)
        e = max((epss[c] for c in f_cves if c in epss), key=lambda r: float(r.get("epss", 0)), default=None)
        f["kev"] = {"listed": True, "added": k.get("dateAdded"), "ransomware": k.get("knownRansomwareCampaignUse")} if k else {"listed": False}
        f["epss"] = {"score": float(e["epss"]), "percentile": float(e["percentile"]), "date": e.get("date")} if e else None
    return meta


def assess(f: dict, likely: float) -> str:
    if f["kev"]["listed"]:
        return f"Known exploited in the wild (CISA KEV since {f['kev'].get('added')}). Treat as urgent."
    if f["epss"] and f["epss"]["score"] >= likely:
        return f"Exploitation activity likely (EPSS {f['epss']['score']:.3f}, top {100 - f['epss']['percentile'] * 100:.0f}%). Reachability not analysed automatically."
    if f["epss"]:
        return f"No known exploitation (EPSS {f['epss']['score']:.4f}). Reachability not analysed automatically."
    return "No EPSS data (no CVE id, or not yet scored). Reachability not analysed automatically."


def apply_exceptions(f: dict, exceptions: list[dict]) -> None:
    today = now().date()
    for e in exceptions:
        if e["id"] in f["ids"] and norm_pkg(e["package"]) in (norm_pkg(f["package"]), "*"):
            expired = dt.date.fromisoformat(e["expires"]) < today
            f["exception"] = {**e, "expired": expired}
            f["status"] = "exception expired" if expired else f"accepted risk until {e['expires']} ({e['owner']})"
            return
    f["exception"] = None
    if "dotnet-support" in f["tools"]:
        f["status"] = f"open - {f['summary']}"
    else:
        f["status"] = f"open - fix available: {', '.join(f['fixed'])}" if f["fixed"] else "open - no fixed version published yet"


def cmd_triage(a: argparse.Namespace) -> int:
    cfg = load_json(a.config)
    raw: list[dict] = []
    for p in a.grype or []:
        raw += from_grype(p)
    for p in a.osv or []:
        raw += from_osv(p)
    for p in a.dotnet or []:
        raw += from_dotnet(p)
    if a.sbom:
        raw += from_dotnet_support(a.sbom, load_json(a.dotnet_releases) if a.dotnet_releases else fetch_json(DOTNET_URL))
    inventory = load_json(a.inventory) if a.inventory else {}
    findings = dedupe(raw)
    for f in findings:
        classify(f, inventory)
    meta = enrich(findings, a.offline)
    exceptions_path = a.exceptions or (str(Path(a.config).parent / cfg["exceptions_file"]) if cfg.get("exceptions_file") else None)
    exceptions = load_exceptions(exceptions_path)
    likely = float(cfg.get("policy", {}).get("epss_likely", 0.1))
    for f in findings:
        f["installed"] = f["version"]
        f["exploitability"] = assess(f, likely)
        apply_exceptions(f, exceptions)
        f["releases"] = [a.release]
    findings.sort(key=lambda f: (-SEVERITY_ORDER[f["severity"]], f["package"].lower(), f["id"]))
    result = {
        "product": cfg.get("product", ""), "release": a.release, "scanned": now().isoformat(), "enrichment": meta,
        "raw_results": len(raw), "findings": findings,
    }
    save_json(a.output, result)
    print(f"{a.release}: {len(raw)} raw results -> {len(findings)} unique findings -> {a.output}")
    return 0


# ---------------------------------------------------------------- aggregate, gate, report

def cmd_aggregate(a: argparse.Namespace) -> int:
    merged: dict[tuple, dict] = {}
    scans = []
    for p in a.inputs:
        doc = load_json(p)
        scans.append({"release": doc["release"], "scanned": doc["scanned"], "findings": len(doc["findings"])})
        for f in doc["findings"]:
            key = (norm_pkg(f["package"]), f["version"], f["id"])
            if key in merged:
                merged[key]["releases"] = sorted(set(merged[key]["releases"]) | set(f["releases"]))
            else:
                merged[key] = dict(f)
    out = {"scans": scans, "findings": sorted(merged.values(), key=lambda f: (-SEVERITY_ORDER[f["severity"]], f["package"].lower(), f["id"]))}
    save_json(a.output, out)
    print(f"aggregated {len(scans)} scans: {len(out['findings'])} findings -> {a.output}")
    return 0


def blocking(f: dict, policy: dict) -> str | None:
    if f.get("exception") and not f["exception"]["expired"]:
        return None
    if f.get("exception") and f["exception"]["expired"]:
        return "exception expired"
    runtime = f.get("scope") == "runtime"
    if policy.get("block_critical", True) and f["severity"] == "critical":
        return "critical"
    if policy.get("block_kev", True) and f["kev"]["listed"] and runtime:
        return "known exploited (KEV)"
    if policy.get("block_high", True) and f["severity"] == "high" and runtime:
        return "high, shipped, no approved exception"
    return None


def cmd_gate(a: argparse.Namespace) -> int:
    cfg = load_json(a.config)
    policy = cfg.get("policy", {})
    doc = load_json(a.findings)
    for need in a.require or []:
        if not Path(need).exists() or Path(need).stat().st_size == 0:
            raise CheckError(f"required file missing or empty: {need}")
    blocked = [(f, why) for f in doc["findings"] if (why := blocking(f, policy))]
    for f, why in blocked:
        print(f"BLOCKS ({why}): {f['id']} {f['package']} {f['version']} [{f['severity']}] releases={','.join(f['releases'])} -> {f['status']}")
    if a.previous and Path(a.previous).exists():
        before = {(norm_pkg(f["package"]), f["version"], f["id"]) for f in load_json(a.previous).get("findings", [])}
        new = [f for f, _ in blocked if (norm_pkg(f["package"]), f["version"], f["id"]) not in before]
        for f in new:
            print(f"NEW ACTIONABLE: {f['id']} {f['package']} {f['version']}")
    print(f"gate: {len(doc['findings'])} findings, {len(blocked)} blocking")
    return 1 if blocked else 0


def cmd_report(a: argparse.Namespace) -> int:
    cfg = load_json(a.config)
    agg = load_json(a.findings)
    db = load_json(a.db) if a.db and Path(a.db).exists() else None
    sboms = [load_json(p) for p in a.sbom or []]
    comps = {purl_key(c.get("purl", "")) or c.get("name", "") for s in sboms for c in s.get("components", []) or []}
    policy = cfg.get("policy", {})
    unresolved = [f for f in agg["findings"] if not (f.get("exception") and not f["exception"]["expired"])]
    db_line = f"built {db['built']} ({db['age_hours']} h old at scan time)" if db else "not recorded"
    lines = [
        f"# {cfg.get('product', '')} security status",
        "",
        f"Generated {now():%Y-%m-%d %H:%M} UTC by the scheduled vulnerability scan (CI), not by the app.",
        "",
        "| | |", "|---|---|",
        f"| Last successful scan | {max((s['scanned'] for s in agg['scans']), default='never')} |",
        f"| Vulnerability database | {db_line} |",
        f"| Releases and builds scanned | {', '.join(s['release'] for s in agg['scans']) or 'none'} |",
        f"| Components covered | {len(comps)} (source dependencies, bundled .NET runtime, files in the shipped package) |",
        f"| Findings | {len(agg['findings'])} total, {len(unresolved)} unresolved |",
        "",
        "A clean result means the scanners found no match for these components in their databases at that time. "
        "It is not a claim that there are zero vulnerabilities.",
        "",
    ]
    if agg["findings"]:
        lines += ["## Findings", "", "| ID | Package | Installed | Fixed | Severity | CVSS | EPSS | KEV | Dependency | Scope | Releases | Status | Blocks |",
                  "|---|---|---|---|---|---|---|---|---|---|---|---|---|"]
        for f in agg["findings"]:
            ep = f"{f['epss']['score']:.3f}" if f.get("epss") else "-"
            lines.append(f"| {f['id']} | {f['package']} | {f['installed']} | {', '.join(f['fixed']) or '-'} | {f['severity']} | "
                         f"{f['cvss'] if f['cvss'] is not None else '-'} | {ep} | {'yes' if f['kev']['listed'] else 'no'} | "
                         f"{f['dependency']} | {f['scope']} | {', '.join(f['releases'])} | {f['status']} | {blocking(f, policy) or '-'} |")
        lines += ["", "### Exploitability", ""] + [f"- **{f['id']}** ({f['package']}): {f['exploitability']}" for f in agg["findings"]]
    else:
        lines += ["## Findings", "", "None matched in this scan."]
    Path(a.output).write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"report -> {a.output}")
    return 0


# ---------------------------------------------------------------- main

def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(prog="vulnmgmt", description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)

    s = sub.add_parser("merge-sbom")
    s.add_argument("inputs", nargs="+")
    s.add_argument("-o", "--output", required=True)
    s.add_argument("--release")
    s.add_argument("--require-component", action="append", help="regex that must match a component (proves coverage)")
    s.set_defaults(fn=cmd_merge_sbom)

    s = sub.add_parser("feeds-check")
    s.set_defaults(fn=cmd_feeds_check)

    s = sub.add_parser("nuget")
    s.add_argument("input")
    s.add_argument("--config", required=True)
    s.add_argument("-o", "--output", required=True)
    s.set_defaults(fn=cmd_nuget)

    s = sub.add_parser("dotnet-vulns")
    s.add_argument("input")
    s.set_defaults(fn=cmd_dotnet_vulns)

    s = sub.add_parser("db-check")
    s.add_argument("status")
    s.add_argument("--max-age-hours", type=float, default=48)
    s.add_argument("-o", "--output")
    s.set_defaults(fn=cmd_db_check)

    s = sub.add_parser("triage")
    s.add_argument("--config", required=True)
    s.add_argument("--release", required=True)
    s.add_argument("--grype", action="append")
    s.add_argument("--osv", action="append")
    s.add_argument("--dotnet", action="append")
    s.add_argument("--inventory")
    s.add_argument("--sbom", action="append", help="check that the bundled .NET in this SBOM is still supported")
    s.add_argument("--dotnet-releases", help="file to use instead of Microsoft's .NET release list (tests only)")
    s.add_argument("--exceptions")
    s.add_argument("--offline", action="store_true", help="skip EPSS/KEV (tests only)")
    s.add_argument("-o", "--output", required=True)
    s.set_defaults(fn=cmd_triage)

    s = sub.add_parser("aggregate")
    s.add_argument("inputs", nargs="+")
    s.add_argument("-o", "--output", required=True)
    s.set_defaults(fn=cmd_aggregate)

    s = sub.add_parser("gate")
    s.add_argument("findings")
    s.add_argument("--config", required=True)
    s.add_argument("--previous")
    s.add_argument("--require", action="append", help="file that must exist and be non-empty (e.g. an SBOM)")
    s.set_defaults(fn=cmd_gate)

    s = sub.add_parser("report")
    s.add_argument("findings")
    s.add_argument("--config", required=True)
    s.add_argument("--db")
    s.add_argument("--sbom", action="append")
    s.add_argument("-o", "--output", required=True)
    s.set_defaults(fn=cmd_report)

    a = ap.parse_args(argv)
    try:
        return a.fn(a)
    except CheckError as e:
        print(f"::error::vulnmgmt {a.cmd}: {e}", file=sys.stderr)
        return 2
    except (KeyError, TypeError, ValueError) as e:
        print(f"::error::vulnmgmt {a.cmd}: unexpected input ({type(e).__name__}: {e})", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())

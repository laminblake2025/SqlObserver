#!/usr/bin/env python3
"""Verify that the release scan and CycloneDX inventory cover the built .NET image."""
import hashlib
import json
import subprocess
import sys
import tempfile
from pathlib import Path


APPLICATIONS = {
    "server": "SqlObserver.Server",
    "collector": "SqlObserver.Collector",
    "migrate": "SqlObserver.Cli",
    "mcp-gateway": "SqlObserver.McpGateway",
}


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def docker(*args):
    return subprocess.check_output(["docker", *args], text=True).strip()


def verify_rpms(container, family, path, packages):
    # Shell-less Microsoft images retain manifest-2; full images retain their RPM database.
    manifest = path / "rpm-manifest"
    copied = subprocess.run(["docker", "cp", f"{container}:/var/lib/rpmmanifest/container-manifest-2", str(manifest)],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    if copied.returncode == 0:
        rows = (line.split("\t") for line in manifest.read_text().splitlines())
        native = {(row[0], row[8], row[1], row[7], row[9]) for row in rows}
    else:
        # The image may deliberately omit its RPM executable. Query a private copy using
        # a digest-pinned native reader. Its only mount is the copied, read-only database.
        location = "/usr/lib/sysimage/rpm" if family == "photon" else "/var/lib/rpm"
        database = path / "rpm"
        docker("cp", "-L", f"{container}:{location}", str(database))
        base = json.loads((Path(__file__).resolve().parents[2] / "deploy/docker/vendor-images.lock.json").read_text())["aspnet"]
        # A verified prefetch can supply the immutable config without a registry connection.
        cached = subprocess.run(["docker", "image", "inspect", base["config"]],
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        reader = base["config"] if cached.returncode == 0 else base["source"]
        lines = docker("run", "--rm", "--platform", "linux/amd64", "--network", "none", "--cap-drop", "ALL",
                       "--read-only", "--security-opt", "no-new-privileges", "--user", "65534:65534",
                       "--mount", f"type=bind,src={database},dst=/input,readonly", "--entrypoint", "rpm",
                       reader, "--dbpath", "/input", "-qa",
                       "--qf", r"%{NAME}\t%{EPOCHNUM}\t%{VERSION}-%{RELEASE}\t%{ARCH}\t%{SOURCERPM}\n")
        native = {tuple(line.split("\t")) for line in lines.splitlines()}
    scanned = set()
    for p in packages:
        source = f"{p['SrcName']}-{p['SrcVersion']}-{p['SrcRelease']}.src.rpm" if p.get("SrcName") else "(none)"
        arch = "(none)" if p["Arch"] == "None" else p["Arch"]
        scanned.add((p["Name"], str(p.get("Epoch") or 0), f"{p['Version']}-{p['Release']}", arch, source))
    require(native and native == scanned,
            f"RPM scan differs from the image (missing {sorted(native - scanned)}, extra {sorted(scanned - native)}).")


def verify(component, image, vulnerabilities, sbom):
    image_id = docker("image", "inspect", "--format", "{{.Id}}", image)
    raw_report = vulnerabilities.read_bytes()
    raw_sbom = sbom.read_bytes()
    report = json.loads(raw_report)
    inventory = json.loads(raw_sbom)
    require(report["Metadata"]["ImageID"] == image_id, "The scan covers a different image.")
    properties = inventory["metadata"]["component"]["properties"]
    require(inventory["bomFormat"] == "CycloneDX" and
            any(p["name"] == "aquasecurity:trivy:ImageID" and p["value"] == image_id for p in properties),
            "The CycloneDX SBOM covers a different image.")

    os = report["Metadata"]["OS"]
    os_packages = [p for result in report["Results"]
                   if result["Class"] == "os-pkgs" and result["Type"] == os["Family"]
                   for p in result.get("Packages", [])]
    require(os_packages, "No system packages were inventoried for the detected OS.")
    deps = f"app/{APPLICATIONS[component]}.deps.json"
    container = docker("create", "--network", "none", image_id)
    try:
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory)
            docker("cp", "-L", f"{container}:/etc/os-release", str(path / "os-release"))
            docker("cp", f"{container}:/{deps}", str(path / "deps.json"))
            os_release = dict(line.split("=", 1) for line in (path / "os-release").read_text().splitlines()
                              if "=" in line and not line.startswith("#"))
            libraries = json.loads((path / "deps.json").read_text())["libraries"]
            if os["Family"] in {"azurelinux", "photon"}:
                verify_rpms(container, os["Family"], path, os_packages)
    finally:
        docker("rm", container)

    family = os_release["ID"].strip('"')
    version = os_release["VERSION_ID"].strip('"')
    require(family == os["Family"] and version == os["Name"] and
            family not in {"none", "unknown"} and not os.get("EOSL"),
            "Scanner did not recognize a supported version of the installed OS.")
    inventory_purls = {p["purl"] for p in inventory["components"] if p.get("purl")}
    for p in os_packages:
        require(p.get("Identifier", {}).get("PURL") in inventory_purls,
                f"System package missing from SBOM: {p['Name']}")

    app_packages = [p for result in report["Results"]
                    if result["Type"] == "dotnet-core" and result["Target"].lstrip("/") == deps
                    for p in result.get("Packages", [])]
    scanned = {(p["Name"].lower(), p["Version"]): p for p in app_packages}
    nuget = sorted(key.rsplit("/", 1) for key, data in libraries.items() if data["type"] == "package")
    require(nuget, f"No published NuGet packages found in {deps}.")
    for name, version in nuget:
        pkg = scanned.get((name.lower(), version))
        require(pkg and pkg.get("Identifier", {}).get("PURL") in inventory_purls,
                f"Published package missing from scan or SBOM: {name} {version}")
    print(f"{component} {image_id}: {len(os_packages)} {family} packages and "
          f"all {len(nuget)} published NuGet packages verified against CycloneDX.")
    return {"imageID": image_id, "vulnerabilitySHA256": hashlib.sha256(raw_report).hexdigest(),
            "sbomSHA256": hashlib.sha256(raw_sbom).hexdigest(), "osPackages": len(os_packages),
            "nativeRPMsVerified": family in {"azurelinux", "photon"}, "publishedNuGet": len(nuget)}


if __name__ == "__main__":
    if len(sys.argv) not in (5, 6) or sys.argv[1] not in APPLICATIONS:
        sys.exit("Usage: verify-dotnet-scan.py COMPONENT IMAGE VULNERABILITIES_JSON CYCLONEDX_JSON [COVERAGE_JSON]")
    receipt = verify(sys.argv[1], sys.argv[2], Path(sys.argv[3]), Path(sys.argv[4]))
    if len(sys.argv) == 6:
        Path(sys.argv[5]).write_text(json.dumps(receipt, indent=2) + "\n")

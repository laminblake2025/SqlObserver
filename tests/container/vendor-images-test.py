#!/usr/bin/env python3
"""Round-trip a real reviewed base and exercise the Docker driver's named context."""
import io
import json
import runpy
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import uuid

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "deploy/docker/vendor-images.py"
LOCK = json.loads((SCRIPT.parent / "vendor-images.lock.json").read_text(encoding="utf-8"))
NODE = LOCK["node"]


def tool(*args, succeeds=True):
    result = subprocess.run([sys.executable, str(SCRIPT), *map(str, args)])
    if (result.returncode == 0) != succeeds:
        raise RuntimeError(f"Unexpected status from vendor-images {args[0]}: {result.returncode}")


def malformed(path, config, changed_layer, tags):
    with tarfile.open(path, "w") as archive:
        diff_ids = json.loads(config)["rootfs"]["diff_ids"]
        record = {"Config": "image.json", "RepoTags": tags, "Layers": ["layer.tar"] * len(diff_ids)}
        for name, value in [("image.json", config), ("layer.tar", changed_layer),
                            ("manifest.json", json.dumps([record]).encode())]:
            member = tarfile.TarInfo(name)
            member.size = len(value)
            archive.addfile(member, io.BytesIO(value))


def test_provenance(work):
    def material(name):
        ref, digest = LOCK[name]["source"].rsplit("@", 1)
        repository, tag = ref.rsplit(":", 1)
        return {"uri": f"pkg:docker/{repository}@{tag}?digest={digest}&platform=linux%2Famd64",
                "digest": {"sha256": LOCK[name]["manifestLinuxAmd64"].removeprefix("sha256:")}}

    sdk, runtime = material("sdk"), material("aspnet")
    metadata = work / "provenance.json"
    node = material("node")
    canonical_node = {**node, "uri": node["uri"].replace("docker/node@", "docker/docker.io/library/node@")}
    for target, sources, valid in [
        ("server", [sdk, runtime, canonical_node], True),
        ("mcp-gateway", [sdk, runtime], True),
        ("mcp-gateway", [sdk], False),
        ("mcp-gateway", [sdk, runtime, node], False),
        ("mcp-gateway", [sdk, {**runtime, "uri": runtime["uri"].replace("amd64", "arm64")}], False),
        ("mcp-gateway", [sdk, {**runtime, "uri": runtime["uri"].replace("sha256:", "sha512:")}], False),
        ("mcp-gateway", [sdk, {**runtime, "digest": {}}], False),
    ]:
        metadata.write_text(json.dumps({"buildx.build.provenance": {
            "buildType": "https://mobyproject.org/buildkit@v1", "materials": sources
        }}), encoding="utf-8")
        tool("verify-provenance", target, metadata, succeeds=valid)


def main():
    check = runpy.run_path(str(SCRIPT))["check_dockerfile"]
    for project in ["Server", "Collector", "McpGateway"]:
        check(project)
    with tempfile.TemporaryDirectory() as tmp:
        work = Path(tmp)
        test_provenance(work)
        valid = work / "node.tar"
        tool("export", valid, "--base", "node")
        tool("verify", valid)
        tool("import", valid)

        with tarfile.open(valid, "r:") as archive:
            record = json.load(archive.extractfile("manifest.json"))[0]
            config = archive.extractfile(record["Config"]).read()
        invalid = work / "rejected.tar"
        # Exercise config ID, content verification and caller-supplied tag checks.
        for candidate, tags in [(config + b" ", None), (config, None), (config, ["unexpected:tag"])]:
            malformed(invalid, candidate, b"incorrect layer", tags)
            tool("import", invalid, succeeds=False)

        context = work / "context"
        context.mkdir()
        pinned = NODE["source"]
        (context / "Dockerfile").write_text(f"FROM {pinned}\nRUN --network=none node --version\n", encoding="utf-8")
        builder = subprocess.check_output(["docker", "context", "show"], text=True).strip()
        name = "sqlobserver-vendor-input-test:" + uuid.uuid4().hex
        alias = "localhost:1/sqlobserver-verified/node:" + NODE["config"].removeprefix("sha256:")
        subprocess.run(["docker", "buildx", "build", "--builder", builder, "--platform", "linux/amd64",
                        "--build-context", f"{pinned}=docker-image://{alias}", "--network", "none",
                        "--progress", "plain", "--load", "-t", name, str(context)], check=True)
        try:
            version = subprocess.check_output(["docker", "run", "--rm", "--network", "none", name,
                                               "node", "--version"], text=True).strip()
            if version != "v22.22.0":
                raise RuntimeError("Imported vendor version differs from the reviewed release")
        finally:
            subprocess.run(["docker", "image", "rm", name], check=True)
        print("Original vendor image transfer, three invalid archives and offline stage execution passed.")


if __name__ == "__main__":
    main()

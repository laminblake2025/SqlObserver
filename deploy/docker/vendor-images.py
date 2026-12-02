#!/usr/bin/env python3
"""Transfer the reviewed linux/amd64 build bases using Docker image save archives."""

import argparse
import gzip
import hashlib
import io
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
from urllib.parse import parse_qs, urlsplit

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
LOCK = json.loads((HERE / "vendor-images.lock.json").read_text(encoding="utf-8"))
TARGETS = {
    "server": ("Server", "server", ["node", "sdk", "aspnet"]),
    "migrate": ("Server", "migrate", ["sdk", "aspnet"]),
    "collector": ("Collector", None, ["sdk", "aspnet"]),
    "mcp-gateway": ("McpGateway", None, ["sdk", "aspnet"]),
}


def docker(*args, capture=False, stdin=None):
    result = subprocess.run(["docker", *map(str, args)], check=True, stdin=stdin,
                            stdout=subprocess.PIPE if capture else None, text=capture)
    return result.stdout.strip() if capture else None


def alias(name):
    # A missing local tag cannot resolve to a public registry.
    return f"localhost:1/sqlobserver-verified/{name}:{LOCK[name]['config'].removeprefix('sha256:')}"


def check_image(name, ref):
    identity = docker("image", "inspect", "--platform", "linux/amd64", "--format", "{{.Id}} {{.Os}}/{{.Architecture}}",
                      ref, capture=True)
    if identity != LOCK[name]["config"] + " linux/amd64":
        raise ValueError(f"{name}: local image identity or platform differs from the vendor lock")


def export_images(path, names):
    if path.exists():
        raise ValueError(f"Archive already exists: {path}")
    if len(set(names)) != len(names):
        raise ValueError("Duplicate base selection")
    for name in names:
        ref = LOCK[name]["source"]
        docker("pull", "--platform=linux/amd64", ref)
        check_image(name, ref)
    # Saving by config ID omits repository tags from manifest.json.
    with tempfile.TemporaryDirectory(dir=path.parent) as work:
        pending = Path(work) / "images.tar"
        docker("image", "save", "--output", pending, *(LOCK[name]["config"] for name in names))
        verify_archive(pending)
        # Exclusive creation also protects a concurrently created destination.
        with path.open("xb") as destination:
            try:
                with pending.open("rb") as source:
                    shutil.copyfileobj(source, destination)
                destination.flush()
            except BaseException:
                destination.close()
                path.unlink(missing_ok=True)
                raise


def member(archive, path):
    item = archive.getmember(path)
    if not item.isfile() or Path(path).is_absolute() or ".." in Path(path).parts:
        raise ValueError("Invalid image archive member")
    return item


def metadata(archive, path):
    if member(archive, path).size > 2 * 1024 * 1024:
        raise ValueError("Image metadata exceeds the supported size")
    with archive.extractfile(path) as stream:
        return stream.read()


def sha256_stream(stream):
    digest = hashlib.sha256()
    while chunk := stream.read(1024 * 1024):
        digest.update(chunk)
    return "sha256:" + digest.hexdigest()


def layer_identity(archive, path):
    member(archive, path)
    with archive.extractfile(path) as raw:
        magic = raw.read(2)
        raw.seek(0)
        if magic == b"\x1f\x8b":
            with gzip.GzipFile(fileobj=raw) as inflated:
                return sha256_stream(inflated)
        return sha256_stream(raw)


def write_bytes(archive, name, data):
    record = tarfile.TarInfo(name)
    record.size = len(data)
    archive.addfile(record, io.BytesIO(data))


def verify_archive(path, clean=None):
    """Rebuild a tag-limited Docker archive only from authenticated config and layer bytes."""
    by_config = {entry["config"]: name for name, entry in LOCK.items()}
    accepted, records, validated = [], [], {}
    with tarfile.open(path, "r:") as source:
        paths = source.getnames()
        if len(paths) != len(set(paths)):
            raise ValueError("Image archive contains duplicate paths")
        manifest = json.loads(metadata(source, "manifest.json"))
        if not isinstance(manifest, list) or not 1 <= len(manifest) <= len(LOCK):
            raise ValueError("Unexpected number of images")
        for record in manifest:
            config = metadata(source, record["Config"])
            digest = "sha256:" + hashlib.sha256(config).hexdigest()
            name = by_config.get(digest)
            if not name or name in accepted or record.get("RepoTags") not in ([], None):
                raise ValueError("Expected unique, untagged vendor configs from docker image save by ID")
            image = json.loads(config)
            if image["os"] != "linux" or image["architecture"] != "amd64":
                raise ValueError(f"{name}: unexpected platform")
            layers, diff_ids = record["Layers"], image["rootfs"]["diff_ids"]
            if not layers or len(layers) != len(diff_ids):
                raise ValueError(f"{name}: layer count disagrees with vendor config")
            target_layers = []
            for layer, expected in zip(layers, diff_ids):
                if layer not in validated:
                    validated[layer] = layer_identity(source, layer)
                if validated[layer] != expected:
                    raise ValueError(f"{name}: layer checksum disagrees with vendor config")
                target_layers.append(expected.removeprefix("sha256:") + ".tar")
            cfg = digest.removeprefix("sha256:") + ".json"
            if clean is not None:
                write_bytes(clean, cfg, config)
            records.append({"Config": cfg, "RepoTags": [alias(name)], "Layers": target_layers})
            accepted.append(name)
        if clean is not None:
            # Ignore incoming OCI index/repositories and all ancillary files. Docker
            # receives one deterministic loopback alias per reviewed image only.
            copied = set()
            for layer, digest in validated.items():
                if digest in copied:
                    continue
                item = source.getmember(layer)
                safe = tarfile.TarInfo(digest.removeprefix("sha256:") + ".tar")
                safe.size = item.size
                with source.extractfile(item) as data:
                    clean.addfile(safe, data)
                copied.add(digest)
            write_bytes(clean, "manifest.json", json.dumps(records).encode())
    return accepted


def import_images(path):
    with tempfile.TemporaryDirectory() as work:
        output = Path(work) / "reviewed.tar"
        with tarfile.open(output, "w") as clean:
            names = verify_archive(path, clean)
        docker("image", "load", "--input", output)
    for name in names:
        check_image(name, alias(name))
    return names


def check_dockerfile(project):
    dockerfile = ROOT / "src" / ("SqlObserver." + project) / "Dockerfile"
    stages, sources = set(), set()
    for line in dockerfile.read_text(encoding="utf-8").splitlines():
        words = line.split()
        if words and words[0].upper() == "FROM":
            # The empty Docker root contains the patched Microsoft stage's installed filesystem.
            if words[1] not in stages and words[1] != "scratch":
                sources.add(words[1])
            if len(words) == 4 and words[2].upper() == "AS":
                stages.add(words[3])
    expected = {LOCK[name]["source"] for host, _, names in TARGETS.values()
                if host == project for name in names}
    if sources != expected:
        raise ValueError(f"{project}: Dockerfile base images and vendor lock disagree")
    return dockerfile


def verify_provenance(target, path):
    project, _, bases = TARGETS[target]
    check_dockerfile(project)
    provenance = json.loads(path.read_text(encoding="utf-8"))["buildx.build.provenance"]
    if provenance["buildType"] != "https://mobyproject.org/buildkit@v1":
        raise ValueError("Expected BuildKit provenance")
    expected = set()
    for name in bases:
        ref, digest = LOCK[name]["source"].rsplit("@", 1)
        repository, tag = ref.rsplit(":", 1)
        expected.add((f"docker/{repository}@{tag}", digest))

    observed = set()
    for material in provenance["materials"]:
        uri = urlsplit(material["uri"])
        if uri.scheme != "pkg" or not uri.path.startswith("docker/"):
            continue
        query = parse_qs(uri.query)
        if not re.fullmatch(r"[0-9a-f]{64}", material.get("digest", {}).get("sha256", "")):
            raise ValueError("Expected a resolved SHA-256 material in the build provenance")
        if query.get("platform") != ["linux/amd64"] or len(query.get("digest", [])) != 1:
            raise ValueError("Expected an immutable Linux/amd64 Docker source in the build provenance")
        path = uri.path
        # BuildKit may expand the official Docker Hub library prefix.
        if path.startswith(("docker/docker.io/library/", "docker/library/")):
            path = "docker/" + path.split("library/", 1)[1]
        observed.add((path, query["digest"][0]))
    if observed != expected:
        raise ValueError(f"{target}: BuildKit source materials and reviewed vendor lock disagree")
    print(f"Verified {len(observed)} locked Linux/amd64 source images for {target}")


def build(target, ca):
    project, stage, bases = TARGETS[target]
    context = docker("context", "show", capture=True)
    builder = docker("buildx", "inspect", context, capture=True)
    if not any(line.split() == ["Driver:", "docker"] for line in builder.splitlines()):
        raise ValueError("Use the current Docker context's built-in docker driver")
    dockerfile = check_dockerfile(project)
    args = ["buildx", "build", "--builder", context, "--platform=linux/amd64", "--load",
            "--file", dockerfile, "--tag", f"sqlobserver/{target}:prefetched"]
    for name in bases:
        ref = LOCK[name]["source"]
        check_image(name, alias(name))
        args.extend(["--build-context", f"{ref}=docker-image://{alias(name)}"])
    if stage:
        args.extend(["--target", stage])
    if ca:
        args.extend(["--secret", f"id=build-ca,src={ca.resolve(strict=True)}"])
    docker(*args, ROOT)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="action", required=True)
    for action in ("export", "verify", "import"):
        sub = commands.add_parser(action)
        sub.add_argument("archive", type=Path)
        if action == "export":
            sub.add_argument("--base", choices=LOCK, action="append", help="select one or more reviewed bases")
    sub = commands.add_parser("build")
    sub.add_argument("target", choices=[*TARGETS, "all"])
    sub.add_argument("--build-ca", type=Path, help="optional CA bundle mounted during package restore")
    sub = commands.add_parser("verify-provenance", help="check the source images in a trusted BuildKit metadata file")
    sub.add_argument("target", choices=TARGETS)
    sub.add_argument("metadata", type=Path)
    args = parser.parse_args()
    if args.action == "export":
        export_images(args.archive, args.base or list(LOCK))
    elif args.action == "build":
        for target in TARGETS if args.target == "all" else [args.target]:
            build(target, args.build_ca)
    elif args.action == "verify-provenance":
        verify_provenance(args.target, args.metadata)
    else:
        names = import_images(args.archive) if args.action == "import" else verify_archive(args.archive)
        print("Verified vendor bases: " + ", ".join(names))


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, TypeError, tarfile.TarError, subprocess.CalledProcessError) as exc:
        sys.exit(str(exc))

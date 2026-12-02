#!/usr/bin/env bash
# Build and qualify the four linux/amd64 Photon images from the same Bake invocation.
set -euo pipefail
cd "$(dirname "$0")/../.."
evidence=$(realpath -m -- "${1:?Usage: tests/container/photon.sh EVIDENCE_DIRECTORY}")
mkdir -p -- "$evidence"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
build_flags=()
scanner_mounts=()
if [[ -n ${SQLOBSERVER_BUILD_CA:-} ]]; then
    SQLOBSERVER_BUILD_CA=$(realpath -e -- "$SQLOBSERVER_BUILD_CA")
    export SQLOBSERVER_BUILD_CA
    build_flags+=("--allow=fs.read=$SQLOBSERVER_BUILD_CA")
    scanner_mounts+=(-v "$SQLOBSERVER_BUILD_CA:/etc/ssl/certs/ca-certificates.crt:ro")
fi
docker buildx bake -f deploy/docker/photon-bake.hcl "${build_flags[@]}" --progress plain \
    --metadata-file "$work/build.json" --load 2>&1 | tee "$evidence/build.log"
jq -e 'with_entries(select(.key | IN("server","collector","migrate","mcp-gateway"))) |
    map_values(."containerimage.config.digest") |
    select(length == 4 and all(.[]; test("^sha256:[0-9a-f]{64}$")))' \
    "$work/build.json" >"$evidence/images.json"

components=(server collector migrate mcp-gateway)
for component in "${components[@]}"; do
    id=$(jq -er --arg component "$component" '.[$component]' "$evidence/images.json")
    [[ $(docker image inspect --format '{{.Id}}' "sqlobserver/$component:photon") == "$id" ]]
    [[ $(docker image inspect --format '{{.Os}}/{{.Architecture}}' "$id") == linux/amd64 ]]
    # Run even the one-shot migration image with its own configured identity and runtime.
    docker run --rm --network none --cap-drop ALL --security-opt no-new-privileges \
        --entrypoint sh "$id" -ec '
        test "$(id -u)" = 1654
        test "$(id -g)" = 1654
        for group in $(id -G); do test "$group" != 0; done
        test ! -w /app
        grep -q "^ID=photon$" /etc/os-release
        dotnet --list-runtimes | grep -E "^Microsoft.AspNetCore.App 10[.][0-9]+[.][0-9]+ "
    '
    echo "$component $id UID/GID 1654:1654, no group 0"
done | tee "$evidence/identity.log"

tests/container/smoke.sh --gateway --photon-images "$evidence/images.json" 2>&1 | tee "$evidence/smoke.log"

cache="${TRIVY_CACHE_DIR:-$work/cache}"
mkdir -p -- "$cache"
scanner=(docker run --rm --user "$(id -u):$(id -g)" -v "$work:/input:ro" -v "$cache:/cache"
    "${scanner_mounts[@]}" aquasec/trivy:0.69.3@sha256:bcc376de8d77cfe086a917230e818dc9f8528e3c852f7b1aff648949b6258d1c)
"${scanner[@]}" image --cache-dir /cache --db-repository ghcr.io/aquasecurity/trivy-db:2 --download-db-only
cp "$cache/db/metadata.json" "$evidence/trivy-db.json"
status=0
: > "$evidence/scan-summary.log"
for component in "${components[@]}"; do
    id=$(jq -er --arg component "$component" '.[$component]' "$evidence/images.json")
    docker save "$id" -o "$work/image.tar"
    scan=(image --cache-dir /cache --skip-db-update --input /input/image.tar --scanners vuln)
    "${scanner[@]}" "${scan[@]}" --format cyclonedx > "$evidence/$component.cdx.json"
    "${scanner[@]}" "${scan[@]}" --format json --list-all-pkgs --exit-code 1 > "$evidence/$component-vulnerabilities.json" || status=1
    rm -- "$work/image.tar"
    jq -e --arg id "$id" '.Metadata.ImageID == $id and .Metadata.OS.Family == "photon"
        and ((["photon","dotnet-core","nuget"] - [.Results[] | select((.Packages | length) > 0) | .Type]) | length == 0)' "$evidence/$component-vulnerabilities.json" >/dev/null

    # The copied IANA zone database comes from Debian. Require separate advisory coverage for it.
    docker run --rm --network none --cap-drop ALL --read-only --entrypoint cat "$id" \
        /usr/share/doc/sqlobserver-tzdata/bom.cdx.json > "$work/tzdata.cdx.json"
    cp "$work/tzdata.cdx.json" "$evidence/$component-tzdata.cdx.json"
    "${scanner[@]}" sbom --cache-dir /cache --skip-db-update --scanners vuln --format json --list-all-pkgs \
        --exit-code 1 /input/tzdata.cdx.json > "$evidence/$component-tzdata-vulnerabilities.json" || status=1
    version=$(jq -er '.components[] | select(.name == "tzdata") | .version' "$work/tzdata.cdx.json")
    jq -e --arg version "$version" '.Metadata.OS.Family == "debian" and .Metadata.OS.Name == "12"
        and any(.Results[]; .Type == "debian" and any(.Packages[]; .Name == "tzdata" and .Version == $version))' "$evidence/$component-tzdata-vulnerabilities.json" >/dev/null
    count=$(jq -e 'select(.bomFormat == "CycloneDX") | .components | length | select(. > 0)' "$evidence/$component.cdx.json")
    [[ $count =~ ^[1-9][0-9]*$ ]]
    findings=$(jq -s '[.[].Results[].Vulnerabilities[]?] | length' "$evidence/$component-vulnerabilities.json" \
        "$evidence/$component-tzdata-vulnerabilities.json")
    echo "$component $id: $count SBOM components; $findings image and supplemental tzdata findings" \
        | tee -a "$evidence/scan-summary.log"
    if (( findings > 0 )); then status=1; fi
    python3 tests/container/verify-dotnet-scan.py "$component" "$id" "$evidence/$component-vulnerabilities.json" \
        "$evidence/$component.cdx.json" "$evidence/$component-coverage.json" > "$evidence/$component-coverage.log"
    python3 tests/container/upstream_publication.py "$evidence/$component-vulnerabilities.json" "$evidence/$component-coverage.json" \
        > "$evidence/$component-upstream-publication.json" || status=1
    jq -r --arg component "$component" '"\($component) upstream publication decision: \(.decision)"' \
        "$evidence/$component-upstream-publication.json" | tee -a "$evidence/scan-summary.log"
done
exit "$status"

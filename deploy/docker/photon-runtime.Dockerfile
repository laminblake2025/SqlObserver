# Bake supplies the repo's verified build toolchain, including curl and dpkg-deb.
FROM build-sdk AS zone-data
# Preserve the source distribution of the package so its advisories can be
# checked independently of the Photon runtime inventory.
RUN --mount=type=secret,id=build-ca,mode=0444 <<'SH'
set -eu
# Check the archive digest against Debian's signed bookworm-security Packages
# entry when updating. Extract the data and upstream notice without running
# the Debian package's maintainer scripts.
version='2026f-0+deb12u1'
sha256='3254eb870c8a949518214805aee5e4276af7699988ea8b9a3a583cd0f1eab31c'
url="https://deb.debian.org/debian-security/pool/updates/main/t/tzdata/tzdata_${version}_all.deb"
ca=/etc/ssl/certs/ca-certificates.crt
if test -f /run/secrets/build-ca; then ca=/run/secrets/build-ca; fi
curl --fail --show-error --silent --location --retry 3 --proto '=https' --proto-redir '=https' \
    --cacert "$ca" --output /tmp/tzdata.deb "$url"
echo "$sha256  /tmp/tzdata.deb" | sha256sum --check --strict
test "$(dpkg-deb -f /tmp/tzdata.deb Package)" = tzdata
test "$(dpkg-deb -f /tmp/tzdata.deb Architecture)" = all
test "$(dpkg-deb -f /tmp/tzdata.deb Version)" = "$version"
dpkg-deb -x /tmp/tzdata.deb /tzdata
escaped="$(printf %s "$version" | sed 's/+/%2B/g;s/:/%3A/g')"
purl="pkg:deb/debian/tzdata@$escaped?arch=all&distro=debian-12"
cat >/tmp/tzdata.cdx.json <<JSON
{
  "bomFormat": "CycloneDX",
  "specVersion": "1.5",
  "version": 1,
  "components": [
    {
      "type": "library",
      "name": "tzdata",
      "version": "$version",
      "bom-ref": "$purl",
      "purl": "$purl",
      "externalReferences": [{
        "type": "distribution",
        "url": "$url",
        "hashes": [{ "alg": "SHA-256", "content": "$sha256" }]
      }]
    },
    {
      "type": "operating-system",
      "name": "debian",
      "version": "12",
      "bom-ref": "debian-12",
      "properties": [
        { "name": "aquasecurity:trivy:Class", "value": "os-pkgs" },
        { "name": "aquasecurity:trivy:Type", "value": "debian" }
      ]
    }
  ],
  "dependencies": [{ "ref": "debian-12", "dependsOn": ["$purl"] }]
}
JSON
SH

FROM bitnami/aspnet-core@sha256:12a0ae78f32cd1bcd0278d4ccfac5de41d4a29e56df8ecb60d4bb1de99b3b08f
# The service ports are unprivileged. Dropping the file capability also permits
# exec under the Compose capability bounding set and no-new-privileges policy.
RUN setcap -r /opt/bitnami/aspnet-core/bin/dotnet \
    && groupadd --gid 1654 app \
    && useradd --uid 1654 --gid 1654 --no-create-home --no-log-init \
       --home-dir /nonexistent --shell /usr/sbin/nologin --password '!' app \
    && chmod 0755 /app
COPY --from=zone-data /tzdata/usr/share/zoneinfo/ /usr/share/zoneinfo/
COPY --from=zone-data /tzdata/usr/share/doc/tzdata/copyright /usr/share/doc/sqlobserver-tzdata/copyright
COPY --from=zone-data /tmp/tzdata.cdx.json /usr/share/doc/sqlobserver-tzdata/bom.cdx.json
ENV APP_UID=1654 DOTNET_RUNNING_IN_CONTAINER=true

#!/bin/sh
# These signed Azure Linux packages update the OpenSSL and GPGME builds in the pinned runtime.
set -eu

repo=/etc/yum.repos.d/azurelinux-official-base.repo
sed -i 's/^skip_if_unavailable=.*/skip_if_unavailable=False/' "$repo"
if test -s /run/secrets/build-ca; then
    sed -i '/^\[azurelinux-official-base\]$/a sslcacert=/run/secrets/build-ca' "$repo"
fi

set -- openssl-3.3.7-9.azl3 openssl-libs-3.3.7-9.azl3 gpgme-1.23.2-3.azl3
tdnf --disablerepo='*' --enablerepo=azurelinux-official-base -y install "$@"
rpm -q "$@"
sed -i '/^sslcacert=\/run\/secrets\/build-ca$/d' "$repo"
# Repository tooling and the curl executable are build dependencies. Erasing
# their RPMs also removes GnuPG and libzstd from the final native inventory.
tdnf clean all
tdnf --disablerepo='*' -y erase gnupg2 zstd-libs
test ! -e /usr/bin/gpgtar
test ! -e /usr/bin/curl
test ! -e /usr/bin/rpm
test -s /var/lib/rpm/rpmdb.sqlite
test -r /etc/pki/tls/certs/ca-bundle.crt
test -d /usr/share/zoneinfo
test -x /usr/bin/stat
test -x /usr/bin/date
ldconfig -p | grep -F libgssapi_krb5.so.2
ldconfig -p | grep -F libicuuc.so
dotnet --list-runtimes | grep -F Microsoft.AspNetCore.App

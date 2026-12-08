#!/bin/sh
# Publishes beast as a Native AOT executable for one Linux runtime identifier (linux-x64 or linux-arm64, the
# container's own CPU). Runs inside the mcr.microsoft.com/dotnet/sdk:10.0 container with the repo bind-mounted
# at /src; build.sh on a Linux host picks the identifier and starts the container. Native AOT cannot cross
# operating systems, so Windows and macOS publish on their own hosts (build.bat, build.sh on a Mac).
# The build runs on a private copy of the source, so the host's build/obj folders are never touched and a
# native Linux host is not left with root-owned files. Output: /src/bin/beast, so bin/ is the one folder to
# put on the PATH. Not beside the scripts: on a case-insensitive filesystem that path is the Beast/ source folder.
#
# The executable needs the glibc of the SDK image or newer (2.34 when this was written): Ubuntu 22.04,
# Debian 12, RHEL 9 and later.
set -e

if [ $# -ne 1 ]; then
	echo "usage: publish.sh <linux-rid>"
	exit 1
fi
rid="$1"
case "$rid" in
	linux-*) ;;
	*) echo "publish.sh builds Linux only; $rid publishes on its own OS"; exit 1 ;;
esac

# Native AOT links with clang and needs zlib's headers; the SDK image has neither.
apt-get update -qq >/dev/null
apt-get install -y -qq --no-install-recommends clang zlib1g-dev >/dev/null

# Source only: no git history, worktrees, sessions, or previous build output.
rm -rf /tmp/src
mkdir -p /tmp/src
tar -C /src --exclude=./.git --exclude=./.beast --exclude=./.vs --exclude=./build --exclude=./bin -cf - . | tar -C /tmp/src -xf -

# Published files are handed to whoever owns the repo on the host (a no-op under Docker Desktop).
owner=$(stat -c '%u:%g' /src)

echo "Publishing beast for $rid (Native AOT)..."
dotnet publish /tmp/src/Beast/Beast.csproj -c Release -r "$rid" -o "/tmp/publish/$rid"

mkdir -p /src/bin
chown "$owner" /src/bin 2>/dev/null || true
cp "/tmp/publish/$rid/beast" /src/bin/beast
chmod +x /src/bin/beast
chown "$owner" /src/bin/beast 2>/dev/null || true
echo "  -> bin/beast ($rid)"

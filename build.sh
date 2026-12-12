#!/bin/sh
# Beast Build Script (macOS / Linux)
# Builds beast as a Native AOT executable for this machine's OS and CPU, and the Agent as a container image
# (beastagent) for the container VM's CPU. build.bat is the Windows equivalent. Each OS builds its own beast:
# Native AOT cannot cross operating systems. On macOS beast publishes on the host and needs the .NET 11 SDK and
# the Xcode command-line tools (xcode-select --install); on Linux it publishes inside the .NET SDK container.
set -e
cd "$(dirname "$0")"

echo "============================================"
echo "  Beast CLI Build Script"
echo "============================================"
echo

# The container program, in the order beast itself looks (Launcher/ContainerCli.cs): podman first on macOS,
# docker first elsewhere. Both take the same run and build commands.
case "$(uname -s)" in
	Darwin) candidates="podman docker" ;;
	*)      candidates="docker podman" ;;
esac
ctr=""
for candidate in $candidates; do
	if [ -z "$ctr" ] && command -v "$candidate" >/dev/null 2>&1; then
		ctr="$candidate"
	fi
done
if [ -z "$ctr" ]; then
	echo "ERROR: Neither Docker nor Podman found. Please install one."
	exit 1
fi

echo "Container runtime:"
$ctr --version
echo

# Runtime identifier for this machine.
case "$(uname -s)" in
	Darwin) os=osx ;;
	Linux)  os=linux ;;
	*) echo "ERROR: Unsupported OS: $(uname -s)"; exit 1 ;;
esac
case "$(uname -m)" in
	x86_64|amd64)  arch=x64 ;;
	arm64|aarch64) arch=arm64 ;;
	*) echo "ERROR: Unsupported CPU architecture: $(uname -m)"; exit 1 ;;
esac

# A shell running under Rosetta reports x86_64 on Apple Silicon; the hardware flag tells the truth.
if [ "$os" = osx ] && [ "$(sysctl -n hw.optional.arm64 2>/dev/null)" = 1 ]; then
	arch=arm64
fi
rid="$os-$arch"

if [ "$os" = osx ]; then
	# macOS: Native AOT links with Apple's toolchain, which only a Mac has, so beast publishes here.
	if ! command -v dotnet >/dev/null 2>&1; then
		echo "ERROR: .NET SDK not found. Please install the .NET 11 SDK."
		exit 1
	fi
	if ! xcrun --find clang >/dev/null 2>&1; then
		echo "ERROR: Xcode command-line tools not found. Run: xcode-select --install"
		exit 1
	fi
	echo "Building beast for $rid (Native AOT)..."
	dotnet publish Beast/Beast.csproj -c Release -r "$rid" -o "build/publish/$rid"
	mkdir -p bin
	cp "build/publish/$rid/beast" bin/beast
	echo "  -> bin/beast ($rid)"
else
	# Linux: publish inside the .NET SDK container; Beast/publish.sh does the work. NuGet packages are cached in
	# a named volume rather than ~/.nuget, which the container's root user would otherwise take over. Pulling
	# first keeps the SDK, and so the compiler and runtime, on the latest .NET 11 patch.
	echo "Building beast for $rid inside $ctr (mcr.microsoft.com/dotnet/sdk:11.0)..."
	$ctr run --pull always --rm -v "$PWD:/src" -v beast-nuget:/root/.nuget/packages mcr.microsoft.com/dotnet/sdk:11.0 sh /src/Beast/publish.sh "$rid"
fi
echo

# Install to ~/.local/bin, where Claude Code's installer also puts claude, so it is usually on the PATH
# already. Copied beside and renamed over the old one, so a running beast keeps its own file.
install_dir="$HOME/.local/bin"
mkdir -p "$install_dir"
cp bin/beast "$install_dir/beast.new"

# Apple Silicon kills an unsigned executable. Apple's linker signs beast ad hoc already; signing the installed
# copy again costs nothing and does not depend on that.
if [ "$os" = osx ]; then
	codesign --force --sign - "$install_dir/beast.new"
fi
mv -f "$install_dir/beast.new" "$install_dir/beast"
echo "Installed $install_dir/beast"
case ":$PATH:" in
	*":$install_dir:"*) ;;
	*) echo "NOTE: $install_dir is not on your PATH. Add it in your shell profile, e.g.:"
	   echo "      echo 'export PATH=\"\$HOME/.local/bin:\$PATH\"' >> ~/.zshrc" ;;
esac
echo

# Build the agent image (contains Agent at /app/Agent as entrypoint). The build targets the container VM's own
# CPU, so the image is amd64 or arm64 to match this machine. Pulling picks up the latest base images, which
# sets the ILCompiler version the Agent is built with.
echo "============================================"
echo "Building $ctr image: beastagent..."
echo "============================================"
echo
$ctr build --pull -t beastagent:latest -f Dockerfile .
echo

echo "============================================"
echo "Build Complete!"
echo "============================================"
echo
echo "Outputs:"
echo "  $install_dir/beast  ($rid, also in $PWD/bin)"
echo "  $ctr image: beastagent:latest  (entrypoint: /app/Agent)"
echo "============================================"

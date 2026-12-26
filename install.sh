#!/usr/bin/env bash
# Builds this checkout's flock and installs it as a global .NET tool, then makes sure `flock` in your shell is this
# tool and not util-linux's flock (/usr/bin/flock). Run it again after every change: each build gets its own version,
# because `dotnet tool update` keeps an installed build when the version is the same.
#
#   ./install.sh            install, and put ~/.dotnet/tools first on PATH in your shell's startup file if needed
#   ./install.sh --no-path  install only; print the PATH line instead of adding it
#
# Fleet agents set up with `flock fleet add-machine` pick the new build up on your next `flock test`
# (or right away: `flock fleet update`).
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
fix_path=1
case "${1:-}" in
  "") ;;
  --no-path) fix_path=0 ;;
  *) echo "usage: ./install.sh [--no-path]" >&2; exit 2 ;;
esac
command -v dotnet >/dev/null || { echo "install.sh: dotnet not found; it needs the .NET 10 SDK (https://dot.net)" >&2; exit 1; }
sdk="$(cd "$here" && dotnet --version 2>&1)" || {
  case "$sdk" in
    *ICU*) echo "install.sh: .NET cannot start without ICU; install it first: Debian, Ubuntu: sudo apt-get install -y libicu-dev; Fedora: sudo dnf install -y libicu; Arch: sudo pacman -S icu" >&2 ;;
    *) echo "install.sh: this needs the .NET 10 SDK (https://dot.net); dotnet says:" >&2; printf '%s\n' "$sdk" >&2 ;;
  esac
  exit 1
}

v="0.1.0-dev.$(date +%Y%m%d%H%M%S)"
out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT
# MSBuild writes its errors to stdout: quiet when it works, all of it when it does not.
quietly() { "$@" > "$out/log" 2>&1 || { cat "$out/log" >&2; echo "install.sh: failed: $*" >&2; exit 1; }; }
echo "building flock $v"
quietly dotnet pack "$here/src/Flock" -c Release -p:Version="$v" -o "$out" -nologo -v quiet
quietly dotnet tool update --global --add-source "$out" --version "$v" --allow-downgrade Flock.Cli
echo "installed flock $v in ~/.dotnet/tools"

tools="$HOME/.dotnet/tools"
# A fresh shell's PATH, not this script's: what you get after the startup files ran.
shell="$(basename "${SHELL:-bash}")"
case "$shell" in
  fish) found="$(fish -l -c 'command -v flock' 2>/dev/null || true)" ;;
  zsh) found="$(zsh -i -c 'command -v flock' 2>/dev/null </dev/null | tail -n 1 || true)" ;;
  *) found="$(bash -i -c 'command -v flock' 2>/dev/null </dev/null | tail -n 1 || true)" ;;
esac
if [ "$found" = "$tools/flock" ]; then
  echo "flock on PATH: $found"
  exit 0
fi

case "$shell" in
  fish) line="fish_add_path -m ~/.dotnet/tools"; rc="fish universal variable fish_user_paths" ;;
  zsh) line='export PATH="$HOME/.dotnet/tools:$PATH"'; rc="$HOME/.zshrc" ;;
  *) line='export PATH="$HOME/.dotnet/tools:$PATH"'; rc="$HOME/.bashrc" ;;
esac
echo "flock on PATH is ${found:-nothing}, not $tools/flock (util-linux's flock shares the name)"
if [ "$fix_path" = 0 ]; then
  echo "put ~/.dotnet/tools first: $line   ($rc)"
  exit 0
fi
if [ "$shell" = fish ]; then
  fish -c "$line"
elif ! grep -qsF "$line" "$rc"; then
  printf '\n# flock (dotnet tool) before util-linux flock\n%s\n' "$line" >> "$rc"
fi
echo "added to $rc: $line"
echo "open a new shell (or run the line above in this one) and flock is this build"

#!/usr/bin/env sh
# Install Parley into an Obsidian vault (default) or globally (--global).
# Usage:
#   sh install.sh --vault /path/to/vault [--version 0.1.0]
#   sh install.sh --global [--dir /custom/bin] [--version 0.1.0]
set -eu

REPO="ozzyrys/obsidian-parley"
ARCHIVE="parley-linux-x64.tar.gz"
VERSION="latest"
VAULT=""
GLOBAL=0
INSTALL_DIR=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    --vault) VAULT="$2"; shift 2 ;;
    --global) GLOBAL=1; shift 1 ;;
    --dir) INSTALL_DIR="$2"; shift 2 ;;
    --version) VERSION="$2"; shift 2 ;;
    -h|--help)
      echo "Usage: install.sh [--vault <path>] [--global [--dir <path>]] [--version <ver>]"
      exit 0
      ;;
    *) echo "Unknown option: $1" >&2; exit 1 ;;
  esac
done

if [ "$GLOBAL" -eq 0 ]; then
  if [ -z "$VAULT" ]; then
    if [ -d "./.obsidian" ]; then
      VAULT="$(pwd)"
    else
      printf "Path to Obsidian vault: "
      read -r VAULT
    fi
  fi
  if [ -z "$VAULT" ] || [ ! -d "$VAULT" ]; then
    echo "Vault directory not found: '$VAULT'. Pass --vault <path> or use --global." >&2
    exit 1
  fi
fi

if [ "$VERSION" = "latest" ]; then
  BASE_URL="https://github.com/$REPO/releases/latest/download"
else
  BASE_URL="https://github.com/$REPO/releases/download/$VERSION"
fi

TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT

echo "Downloading $ARCHIVE and SHA256SUMS ($VERSION)..."
curl -fsSL "$BASE_URL/$ARCHIVE" -o "$TMP_DIR/$ARCHIVE"
curl -fsSL "$BASE_URL/SHA256SUMS" -o "$TMP_DIR/SHA256SUMS"

(cd "$TMP_DIR" && grep " $ARCHIVE\$" SHA256SUMS | sha256sum -c -)

mkdir -p "$TMP_DIR/extract"
tar -xzf "$TMP_DIR/$ARCHIVE" -C "$TMP_DIR/extract"
BUNDLE_DIR="$TMP_DIR/extract/parley"

if [ ! -f "$BUNDLE_DIR/parley" ]; then
  echo "Archive did not contain parley/parley." >&2
  exit 1
fi
chmod +x "$BUNDLE_DIR/parley"

if [ "$GLOBAL" -eq 0 ]; then
  PLUGIN_DIR="$VAULT/.obsidian/plugins/parley"
  mkdir -p "$PLUGIN_DIR"
  cp -f "$BUNDLE_DIR"/* "$PLUGIN_DIR/"
  echo "Installed Parley (plugin + daemon) into: $PLUGIN_DIR"
  echo "Reload Obsidian and enable Parley in Settings -> Community plugins."
  exit 0
fi

if [ -z "$INSTALL_DIR" ]; then
  INSTALL_DIR="$HOME/.local/bin"
fi
mkdir -p "$INSTALL_DIR"
cp -f "$BUNDLE_DIR/parley" "$INSTALL_DIR/parley"
chmod +x "$INSTALL_DIR/parley"

echo "Installed parley to: $INSTALL_DIR/parley"
case ":${PATH:-}:" in
  *":$INSTALL_DIR:"*) ;;
  *) echo "Set 'Daemon binary path' in Parley settings to $INSTALL_DIR/parley, or add $INSTALL_DIR to PATH." ;;
esac

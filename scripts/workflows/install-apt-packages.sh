#!/usr/bin/env bash
# Installs apt packages that a CI step needs, unless the runner image already provides them.
#
# Usage: install-apt-packages.sh [--command NAME]... [--header FILE]... PACKAGE...
#
#   --command NAME  A program that must be on PATH, for example clang.
#   --header FILE   A header that must exist under the include directory, for example zlib.h.
#   PACKAGE         An apt package to install when a command or header is missing.
#
# Some hosted runner images come up with only third-party apt sources and no Ubuntu archive,
# so `apt-get install` cannot find packages such as clang. The images normally ship the tools,
# so the script checks for them first and only falls back to apt-get when one is missing.
# APT_PACKAGES_INCLUDE_DIR overrides the include directory (default /usr/include).
set -uo pipefail

include_dir="${APT_PACKAGES_INCLUDE_DIR:-/usr/include}"
commands=()
headers=()
packages=()

while [ "$#" -gt 0 ]; do
  case "$1" in
    --command | --header)
      if [ "$#" -lt 2 ] || [ -z "$2" ]; then
        echo "::error::install-apt-packages.sh option $1 needs a value"
        exit 2
      fi

      if [ "$1" = --command ]; then
        commands+=("$2")
      else
        headers+=("$2")
      fi

      shift 2
      ;;
    *)
      packages+=("$1")
      shift
      ;;
  esac
done

if [ "${#packages[@]}" -eq 0 ]; then
  echo "::error::install-apt-packages.sh needs at least one package name"
  exit 2
fi

missing_requirements() {
  local missing=()
  local name

  for name in "${commands[@]}"; do
    if ! command -v "$name" > /dev/null 2>&1; then
      missing+=("command $name")
    fi
  done

  for name in "${headers[@]}"; do
    if [ ! -f "$include_dir/$name" ]; then
      missing+=("header $name")
    fi
  done

  if [ "${#missing[@]}" -gt 0 ]; then
    local IFS=','
    echo "${missing[*]}"
  fi
}

missing="$(missing_requirements)"

if [ -n "${commands[*]}${headers[*]}" ] && [ -z "$missing" ]; then
  echo "Runner image already provides ${commands[*]} ${headers[*]}; skipping apt-get."
  exit 0
fi

if [ -n "$missing" ]; then
  echo "Missing $missing; installing ${packages[*]}."
fi

install_packages() {
  sudo apt-get update && sudo apt-get install -y "${packages[@]}"
}

if ! install_packages; then
  echo "::warning::apt-get could not install ${packages[*]}; refreshing the package index and retrying once."

  if ! install_packages; then
    unavailable=()

    for package in "${packages[@]}"; do
      if ! apt-cache show "$package" > /dev/null 2>&1; then
        unavailable+=("$package")
      fi
    done

    sources="$(grep -rhs '^[[:space:]]*\(deb\|URIs:\)' /etc/apt/sources.list /etc/apt/sources.list.d/ | tr '\n' ' ')"

    if [ "${#unavailable[@]}" -gt 0 ]; then
      echo "::error::apt-get cannot find package(s) ${unavailable[*]}. The runner's apt sources are: ${sources:-none}. The image may lack the Ubuntu archive sources."
    else
      echo "::error::apt-get failed to install ${packages[*]}. The runner's apt sources are: ${sources:-none}."
    fi

    exit 1
  fi
fi

missing="$(missing_requirements)"

if [ -n "$missing" ]; then
  echo "::error::Installing ${packages[*]} did not provide $missing."
  exit 1
fi

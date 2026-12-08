#!/bin/sh
# Installs the latest SafeNet release into /Applications (or ~/Applications) and opens it.
#
#   curl -fsSL https://raw.githubusercontent.com/orleony/safenet/main/scripts/install.sh | sh
#
# Downloads SafeNet-macOS.zip and SHA256SUMS.txt from the latest GitHub release, checks the
# checksum and the code signature, then copies SafeNet.app. Settings are kept.
# SAFENET_REPO and SAFENET_APP_DIR override the source repository and the target folder.
set -eu

REPO="${SAFENET_REPO:-orleony/safenet}"
BASE="https://github.com/$REPO/releases/latest/download"
ZIP="SafeNet-macOS.zip"

say() { printf '%s\n' "$*"; }
die() { printf 'SafeNet: %s\n' "$*" >&2; exit 1; }

[ "$(uname -s)" = Darwin ] || die "этот установщик только для macOS."
major="$(sw_vers -productVersion | cut -d. -f1)"
[ "$major" -ge 13 ] 2>/dev/null || die "нужна macOS 13 или новее, у вас $(sw_vers -productVersion)."

if pgrep -x SafeNetApp >/dev/null 2>&1; then
    die "SafeNet уже запущен. Обновите его в самом приложении («Настройки» → «Система» → «Обновления») или выйдите из SafeNet и запустите установку снова."
fi

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

say "Скачиваю SafeNet…"
curl -fSL --progress-bar -o "$tmp/$ZIP" "$BASE/$ZIP" || die "не удалось скачать $ZIP."
curl -fsSL -o "$tmp/SHA256SUMS.txt" "$BASE/SHA256SUMS.txt" || die "не удалось скачать SHA256SUMS.txt."

say "Проверяю контрольную сумму…"
expected="$(awk -v f="$ZIP" '$2 == f || $2 == "*" f { print $1 }' "$tmp/SHA256SUMS.txt")"
actual="$(shasum -a 256 "$tmp/$ZIP" | awk '{ print $1 }')"
[ -n "$expected" ] && [ "$expected" = "$actual" ] || die "контрольная сумма не совпала, архив не установлен."

ditto -x -k "$tmp/$ZIP" "$tmp/x"
app="$(find "$tmp/x" -maxdepth 3 -name SafeNet.app -type d | head -n 1)"
[ -n "$app" ] || die "в архиве нет SafeNet.app."
codesign --verify --deep --strict "$app" 2>/dev/null || die "подпись SafeNet.app не прошла проверку."

dir="${SAFENET_APP_DIR:-/Applications}"
if [ -z "${SAFENET_APP_DIR:-}" ] && [ ! -w "$dir" ]; then
    dir="$HOME/Applications"
fi
mkdir -p "$dir"
target="$dir/SafeNet.app"
if [ -e "$target" ]; then
    rm -rf "$target" || die "не удалось заменить $target."
fi
ditto "$app" "$target"
xattr -dr com.apple.quarantine "$target" 2>/dev/null || :

say "SafeNet установлен в $target."
open "$target"
say "Справа вверху, рядом с часами, появится значок SafeNet."

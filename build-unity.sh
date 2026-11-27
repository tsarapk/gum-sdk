#!/usr/bin/env bash
# Собирает GUM SDK для Unity (netstandard2.1, Unity 2021.2+).
# Результат: dist/unity/com.gum.sdk/ (UPM-пакет) и dist/unity/com.gum.sdk-<version>.zip
#
# Установка в Unity:
#   Window → Package Manager → + → Add package from disk… → dist/unity/com.gum.sdk/package.json
#   или просто скопировать папку com.gum.sdk в Assets/Plugins/.
set -euo pipefail

cd "$(dirname "$0")"
VERSION="${1:-0.1.1}"
OUT=dist/unity
PKG="$OUT/com.gum.sdk"
PUBLISH=bin/unity-publish

rm -rf "$PUBLISH" "$PKG"
dotnet publish sdk.csproj -c Release -f netstandard2.1 -o "$PUBLISH" -p:Version="$VERSION" -nologo

mkdir -p "$PKG/Runtime/Plugins"
# Сборки SDK и зависимостей; deps.json Unity не нужен.
cp "$PUBLISH"/*.dll "$PUBLISH"/GUM.SDK.xml "$PUBLISH"/GUM.SDK.pdb "$PKG/Runtime/Plugins/"

# IL2CPP вырезает "неиспользуемые" сеттеры моделей, которые System.Text.Json вызывает через reflection.
cat > "$PKG/Runtime/link.xml" <<'XML'
<linker>
  <assembly fullname="GUM.SDK" preserve="all" />
  <assembly fullname="System.Text.Json">
    <type fullname="System.Text.Json.Serialization.Converters.*" preserve="all" />
  </assembly>
</linker>
XML

cat > "$PKG/package.json" <<JSON
{
  "name": "com.gum.sdk",
  "version": "$VERSION",
  "displayName": "GUM SDK",
  "description": "Клиент платформы GUM: вход игрока, комнаты, подбор игроков, ресурсы.",
  "unity": "2021.2"
}
JSON

cp README.md "$PKG/README.md"

rm -f "$OUT/com.gum.sdk-$VERSION.zip"
(cd "$OUT" && zip -qr "com.gum.sdk-$VERSION.zip" com.gum.sdk)

echo
echo "Unity package: $PKG"
ls -1 "$PKG/Runtime/Plugins"
echo "Archive: $OUT/com.gum.sdk-$VERSION.zip"

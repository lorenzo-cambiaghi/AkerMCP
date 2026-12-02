#!/bin/bash
set -e

echo "======================================================="
echo "AkerMCP Unity Package Builder (macOS/Linux)"
echo "======================================================="
echo ""

echo "[1/4] Ensuring sample plugin symlink and DLLs are up to date..."
# The .unitypackage is exported from samples/unity, whose Assets/AkerMcp is a
# symlink to the canonical plugin (plugins/unity). Make sure it exists. copy-dlls
# puts the DLLs in plugins/unity/Editor/Plugins, so the package imports them as
# editor-only, and moves away any left in the old plugins/unity/Plugins.
./setup-samples.sh
./copy-dlls.sh

echo ""
echo "[2/4] Locating Unity Editor..."
if [ -n "$UNITY_EDITOR_PATH" ]; then
    # Assume UNITY_EDITOR_PATH points to Unity.app/Contents
    UNITY_EXE="$UNITY_EDITOR_PATH/MacOS/Unity"
else
    HUB="/Applications/Unity/Hub/Editor"
    # Prefer the editor that matches the project's version (ProjectVersion.txt),
    # otherwise a newer editor would silently upgrade the project on import.
    PROJ_VER=$(grep '^m_EditorVersion:' "$(pwd)/samples/unity/ProjectSettings/ProjectVersion.txt" | awk '{print $2}' | tr -d '\r')
    if [ -n "$PROJ_VER" ] && [ -f "$HUB/$PROJ_VER/Unity.app/Contents/MacOS/Unity" ]; then
        UNITY_EXE="$HUB/$PROJ_VER/Unity.app/Contents/MacOS/Unity"
        echo "Using project-matched editor $PROJ_VER."
    else
        echo "WARNING: Editor $PROJ_VER (from ProjectVersion.txt) is not installed."
        echo "         Falling back to the newest installed editor - this may upgrade the project."
        echo "         Set UNITY_EDITOR_PATH to pin a specific editor."
        if [ -d "$HUB" ]; then
            for dir in "$HUB"/*/; do
                if [ -f "${dir}Unity.app/Contents/MacOS/Unity" ]; then
                    UNITY_EXE="${dir}Unity.app/Contents/MacOS/Unity"
                fi
            done
        fi
    fi
fi

if [ -z "$UNITY_EXE" ] || [ ! -f "$UNITY_EXE" ]; then
    echo "ERROR: Could not find Unity executable."
    echo "Please set UNITY_EDITOR_PATH to your Unity.app/Contents folder."
    exit 1
fi
echo "Found Unity at: $UNITY_EXE"

echo ""
echo "[3/4] Exporting AkerMCP.unitypackage..."
echo "(NOTE: If Unity is currently open with the test project, this step will fail or skip silently. Please close Unity first!)"
echo ""

PROJECT_PATH="$(pwd)/samples/unity"
OUTPUT_PATH="$(pwd)/AkerMCP.unitypackage"

"$UNITY_EXE" -quit -batchmode -projectPath "$PROJECT_PATH" -exportPackage "Assets/AkerMcp" "$OUTPUT_PATH" -logFile -

if [ ! -f "$OUTPUT_PATH" ]; then
    echo "ERROR: Package was not generated. Ensure Unity is closed before running this script!"
    exit 1
fi

echo ""
echo "[4/4] Publishing standalone Server binaries..."
BUILD_DIR="$(pwd)/Build"
mkdir -p "$BUILD_DIR"
mv "$OUTPUT_PATH" "$BUILD_DIR/"

echo "  - Godot addon (aker_mcp + the AkerMcp core it builds against)"
# Canonical source is flat (plugins/godot/*); stage it under aker_mcp/ for distribution.
rm -f "$BUILD_DIR/AkerMcp.Godot-addon.zip"
rm -rf "$BUILD_DIR/_godot_stage"
mkdir -p "$BUILD_DIR/_godot_stage/aker_mcp"
cp -r plugins/godot/. "$BUILD_DIR/_godot_stage/aker_mcp/"
rm -rf "$BUILD_DIR/_godot_stage/aker_mcp/.godot"
# The addon compiles against AkerMcp.Shared/AkerMcp.Client. Shipping only the addon left a
# download-only user with ProjectReferences to files they did not have, so the two projects
# travel inside it, under core/ (Client references ../Shared, so they stay siblings). The
# .gdignore keeps the Godot editor from scanning that source as project scripts; the game's
# .csproj excludes it from its own compile (see docs/setup.md "1b. Godot Setup").
mkdir -p "$BUILD_DIR/_godot_stage/aker_mcp/core"
for proj in Shared Client; do
    cp -r "$proj" "$BUILD_DIR/_godot_stage/aker_mcp/core/$proj"
    rm -rf "$BUILD_DIR/_godot_stage/aker_mcp/core/$proj/bin" "$BUILD_DIR/_godot_stage/aker_mcp/core/$proj/obj"
    find "$BUILD_DIR/_godot_stage/aker_mcp/core/$proj" -name .DS_Store -delete
done
touch "$BUILD_DIR/_godot_stage/aker_mcp/core/.gdignore"
(cd "$BUILD_DIR/_godot_stage" && zip -r "$BUILD_DIR/AkerMcp.Godot-addon.zip" aker_mcp > /dev/null)
rm -rf "$BUILD_DIR/_godot_stage"

echo "  - Stride adapter source + install scripts (build against your Game Studio; see docs/setup.md \"1c. Stride Setup\")"
# Same tree as build-package.bat, repo-relative: the adapter's .csproj references
# ../../Shared and ../../Client by path, and the installer builds the hook and the
# launcher too, so all of them ship (sources only, no bin/obj).
rm -f "$BUILD_DIR/AkerMcp.Stride-source.zip"
zip -r "$BUILD_DIR/AkerMcp.Stride-source.zip" \
    plugins/stride plugins/stride-startuphook plugins/stride-launcher Shared Client \
    install-stride-wrapper.ps1 setup-stride.ps1 LICENSE \
    -x '*/bin/*' '*/obj/*' '*.DS_Store' > /dev/null

echo "  - Windows (win-x64)"
dotnet publish Server/AkerMcp.Server.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o "$BUILD_DIR/Server-win-x64" --nologo > /dev/null
# A zip, as publish-release.ps1 uploads and the plugins' Connect downloads (a .tar.gz was neither).
rm -f "$BUILD_DIR/AkerMcp.Server-win-x64.zip"
(cd "$BUILD_DIR/Server-win-x64" && zip -qr "$BUILD_DIR/AkerMcp.Server-win-x64.zip" .)

echo "  - macOS (osx-x64)"
dotnet publish Server/AkerMcp.Server.csproj -c Release -r osx-x64 --self-contained true -p:PublishSingleFile=true -o "$BUILD_DIR/Server-osx-x64" --nologo > /dev/null
rm -f "$BUILD_DIR/AkerMcp.Server-osx-x64.zip"
(cd "$BUILD_DIR/Server-osx-x64" && zip -qr "$BUILD_DIR/AkerMcp.Server-osx-x64.zip" .)

echo "  - Linux (linux-x64)"
dotnet publish Server/AkerMcp.Server.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o "$BUILD_DIR/Server-linux-x64" --nologo > /dev/null
rm -f "$BUILD_DIR/AkerMcp.Server-linux-x64.zip"
(cd "$BUILD_DIR/Server-linux-x64" && zip -qr "$BUILD_DIR/AkerMcp.Server-linux-x64.zip" .)

# Clean up intermediate folders
rm -rf "$BUILD_DIR/Server-win-x64"
rm -rf "$BUILD_DIR/Server-osx-x64"
rm -rf "$BUILD_DIR/Server-linux-x64"

echo ""
echo "SUCCESS!"
echo "All packages have been created in the Build/ directory:"
echo "  - Build/AkerMCP.unitypackage"
echo "  - Build/AkerMcp.Godot-addon.zip"
echo "  - Build/AkerMcp.Stride-source.zip"
echo "  - Build/AkerMcp.Server-win-x64.zip"
echo "  - Build/AkerMcp.Server-osx-x64.zip"
echo "  - Build/AkerMcp.Server-linux-x64.zip"
echo "You can upload these files to GitHub Releases."

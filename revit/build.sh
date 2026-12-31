#!/bin/bash
# Compiles the add-in with the compiler of Visual Studio Build Tools 2022 against the installed Revit 2025 and the .NET it runs on. Run it in Git Bash.
# Usage: build.sh [engine|host|all]   puts the result into bin; without words only the engine: Revit asks the person anew whether
#                                     to trust the add-in when its host is another file
#        build.sh check               only compiles both
#        build.sh commands            writes down what the engine can do, without starting Revit: the search for commands is examined
#                                     on this list (crates/mcp). For whoever has added or renamed a command
# ARCHI_BUILD_TO names another folder for the result.
set -e
cd "$(dirname "$0")"
YEAR=${REVIT_YEAR:-2025}
ROSLYN="/c/Program Files (x86)/Microsoft Visual Studio/2022/BuildTools/MSBuild/Current/Bin/Roslyn"
CSC="$ROSLYN/csc.exe"
COMPILER="Microsoft.CodeAnalysis.dll Microsoft.CodeAnalysis.CSharp.dll" # what the engine needs to run code of the agent
API="C:/Program Files/Autodesk/Revit $YEAR"
# Revit 2025 runs on .NET 8, from the update 2025.5 on it is .NET 10: Revit itself says which. DOTNET_ROOT names a .NET that lies elsewhere.
MAJOR=$(sed -n 's/.*"tfm": *"net\([0-9]*\)\..*/\1/p' "$API/RevitAPI.runtimeconfig.json" 2>/dev/null | head -1)
MAJOR=${NET_MAJOR:-${MAJOR:-8}}
DOTNET=$(cygpath -m "${DOTNET_ROOT:-C:/Program Files/dotnet}")
NET=$(ls -d "$DOTNET/shared/Microsoft.NETCore.App/$MAJOR."* 2>/dev/null | sort -V | tail -1)
[ -n "$NET" ] || { echo ".NET $MAJOR was not found in $DOTNET, and Revit $YEAR on this computer runs on it" >&2; exit 1; }
STEEL="AddIns/SteelConnections" # plates, bolts and welds of Revit are made through the libraries of its own steel add-in
mkdir -p obj
work=$(mktemp -d obj/build.XXXXXX) # of its own, so that two builds never mix
trap 'rm -r "$work"' EXIT
here=$(pwd -W 2>/dev/null || pwd)
drive() { echo "-r:\"${1:1:1}:${1:2}\""; } # /c/x is c:/x for the compiler; no program is started for it, there are hundreds of them
refs() {
  for f in "$NET"/*.dll; do
    case "${f##*/}" in *.Native.dll) ;; System.Private.CoreLib.dll|System.Private.Xml*.dll|System.Private.Uri.dll) echo "-r:\"$f\"" ;; System.Private*) ;; System*.dll|netstandard.dll|mscorlib.dll|Microsoft.Win32*.dll|Microsoft.CSharp.dll) echo "-r:\"$f\"" ;; esac
  done
  for f in RevitAPI RevitAPIUI RevitAPIIFC RevitAPISteel $STEEL/Autodesk.SteelConnectionsDB $STEEL/ASObjectsMgd $STEEL/ASGeometryMgd $STEEL/ASCADLinkMgd $STEEL/ASProfilesMgd $STEEL/ASModelerMgd; do echo "-r:\"$API/$f.dll\""; done
  for f in $COMPILER; do drive "$ROSLYN/$f"; done
  for f in UIAutomationClient UIAutomationTypes; do echo "-r:\"${NET/NETCore/WindowsDesktop}/$f.dll\""; done # to press buttons of the newer windows of Revit
}
compile() { # name, source folders
  # Where the sources lie on this computer is nobody's business: the libraries name them from the root of the repository.
  { echo "-target:${kind:-library}"; echo "-nullable:enable"; echo "-nostdlib+"; echo "-langversion:12"; echo "-optimize+"; echo "-debug:embedded"; echo "-deterministic+"; echo "-pathmap:\"$here\"=revit"; echo "-warnaserror+"; echo "-nowarn:1701,1702"; echo "-out:$work/$1.dll"; refs; find "${@:2}" -name '*.cs'; } > "$work/$1.rsp"
  "$CSC" -noconfig -nologo -utf8output -preferreduilang:en-US "@$work/$1.rsp"
}
to=${ARCHI_BUILD_TO:-bin}
mkdir -p "$to"
place() {
  mv "$work/$1.dll" "$to/$1.dll"
  if [ "$1" = Archi.Revit.Engine ] && { [ "$to" = bin ] || [ "$what" = all ]; }; then mkdir -p "$to/roslyn"; for f in $COMPILER; do [ -f "$to/roslyn/$f" ] || cp "$ROSLYN/$f" "$to/roslyn/"; done; fi
  echo "built $to/$1.dll"
}
what=${1:-engine}
case "$what" in
  host) compile Archi.Revit host; place Archi.Revit ;;
  engine) compile Archi.Revit.Engine engine; place Archi.Revit.Engine ;;
  check) compile Archi.Revit host; compile Archi.Revit.Engine engine; echo "compiles" ;;
  commands)
    compile Archi.Revit.Engine engine; kind=exe compile Commands tools/Commands.cs
    echo '{"runtimeOptions":{"tfm":"net'"$MAJOR"'.0","framework":{"name":"Microsoft.NETCore.App","version":"'"$MAJOR"'.0.0"}}}' > "$work/Commands.runtimeconfig.json"
    mkdir -p ../crates/mcp/tests/data
    # The steel libraries lie apart, and what they load themselves is a third place: the DWG libraries that all programs of Autodesk share.
    PATH="/c/Program Files/Common Files/Autodesk Shared/RealDWG Shared $YEAR:$PATH" "$DOTNET/dotnet.exe" "$work/Commands.dll" "$work/Archi.Revit.Engine.dll" ../crates/mcp/tests/data/commands.json "$API" "$API/$STEEL" "$(cygpath -m "$ROSLYN")" ;;
  all) compile Archi.Revit host; compile Archi.Revit.Engine engine; place Archi.Revit; place Archi.Revit.Engine ;;
  *) echo "unknown: $what" >&2; exit 64 ;;
esac

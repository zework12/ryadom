#!/bin/sh
# Сборка основного проекта и короткий список ошибок.
# Где лежат общие инструменты (.NET SDK, livekit-ffi): по умолчанию ../tools рядом с проектом,
# иначе — RYADOM_TOOLS (можно записать в local.env, он не в репозитории).
ROOT=$(cd "$(dirname "$0")" && pwd)
[ -f "$ROOT/local.env" ] && . "$ROOT/local.env"
TOOLS=${RYADOM_TOOLS:-$ROOT/../tools}
command -v cygpath >/dev/null && RYADOM_TOOLS=$(cygpath -w "$TOOLS") || RYADOM_TOOLS=$TOOLS
export RYADOM_TOOLS
cd "$ROOT/src/Ryadom" || exit 1
"${DOTNET:-$( [ -x "$TOOLS/dotnet/dotnet.exe" ] && echo "$TOOLS/dotnet/dotnet.exe" || echo dotnet )}" build -nologo -v q "$@" 2>&1 > /tmp/ryadom-build.log
grep -E " error | warning CS8" /tmp/ryadom-build.log | sed -E 's#\[C:[^]]*\]##' | awk -F'Ryadom.src.Ryadom.' '{print $NF}' | sort -u | head -60
grep -qE "Build succeeded|Сборка успешно" /tmp/ryadom-build.log && echo OK

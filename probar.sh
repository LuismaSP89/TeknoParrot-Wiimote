#!/bin/sh
# Uso: probar.sh <repeticiones> [carpeta de TeknoParrot]   (compila las pruebas y las repite; resumen breve)
cd "$(dirname "$0")/src" || exit 1
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
D="${DOTNET_EXE:-../../tools/dotnet-sdk-8.0.428/dotnet.exe}"; [ -x "$D" ] || D=dotnet
B="$("$D" build Tests/TPWiimote.Tests.csproj -c Release -v q 2>&1 | grep -E "error|Compil" | sed 's/\[C:.*//' | sort -u)"
echo "$B"
# si no compila, no se prueba: los binarios que quedan son los de antes y darían un resultado falso
if echo "$B" | grep -q "error"; then echo "NO COMPILA: no se han pasado las pruebas"; exit 1; fi
W="${TPW_TRABAJO:-$(cd .. && pwd)/.pruebas/trabajo}"; mkdir -p "$(dirname "$W")"
n=${1:-1}; i=1
while [ $i -le $n ]; do
  rm -rf "$W"
  if [ -n "$2" ]; then "$D" Tests/bin/Release/net8.0/TPWiimote.Tests.dll "$(cygpath -m "$W")" "$2" > "$W.out" 2>&1; else "$D" Tests/bin/Release/net8.0/TPWiimote.Tests.dll "$(cygpath -m "$W")" > "$W.out" 2>&1; fi
  iconv -f utf-8 -t utf-8 -c "$W.out" | grep -a "FALLO\|diag\|TODO BIEN\|FALLOS\|EXCEP" | cut -c1-300 | sort | uniq -c | head -12
  i=$((i+1))
done
echo "salida completa de la ultima: $W.out"

#!/usr/bin/env bash
set -eu
cd -- "$(dirname -- "$0")"
dll=../Tools/Luban/Luban.dll
out=../../Assets/Luban
dotnet "$dll" --conf luban.conf -t client --strict -f -x outputSaver=null
dotnet "$dll" --conf luban.conf -t client --strict -c cs-bin -d bin \
    -x "outputCodeDir=$out/Gen" -x "outputDataDir=$out/OutputData" \
    -x bin.fileExt=bytes -x code.lineEnding=LF

dotnet "$dll" --conf luban.conf -t client --strict -d json \
    -x outputDataDir=OutputJson -x data.lineEnding=LF
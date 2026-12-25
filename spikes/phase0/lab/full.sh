#!/bin/bash
# usage: full.sh <name> <sb|nosb> <seconds>
cp "$(dirname "$(readlink -f "$0")")"/* /lab/
bash /lab/prepare.sh ${LAB_OUT:?set LAB_OUT to a work folder}/engine-out/engine.exe >/dev/null
SMP=6 bash /lab/run.sh $1 $2 $3
cp $(ls /lab/runs/$1/*.png | tail -1) ${LAB_OUT:?set LAB_OUT to a work folder}/$1.png

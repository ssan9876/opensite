#!/bin/bash
# usage: diag.sh <name> <sb|nosb> <seconds> : boots, then samples running processes near the end
cp "$(dirname "$(readlink -f "$0")")"/* /lab/
bash /lab/run.sh $1 $2 $3 > /lab/$1.out 2>&1 &
sleep $(($3-100)); timeout 80 python3 /lab/whospins.py /lab/runs/$1/mon 60; wait; grep ENGINE /lab/runs/$1/server.log | tail

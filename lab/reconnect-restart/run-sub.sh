#!/bin/bash
# usage: run-sub.sh <label> <broker-dir> <sub.dll> [port]   -- the subscriber side of the restart scenario: a Node producer
# sends data-command every 100 ms, the C# subscriber counts receipts per second, the broker is restarted twice.
# PASS: SUBRX count returns to ~10/s after each restart.
set -u
LABEL=$1; BROKER=$2; SUB_DLL=$(readlink -f "$3"); PORT=${4:-17995}
S=$(dirname "$(readlink -f "$0")"); RUN=$S/run-$LABEL; rm -rf "$RUN"; mkdir -p "$RUN"; cd "$RUN"
start_broker() { ( TYO_MQ_SETTINGS_FILE=$S/settings.json exec node "$BROKER/server.js" --port $PORT >> broker.log 2>&1 ) & echo $! > broker.pid; for i in $(seq 1 40); do curl -s -m 1 "http://127.0.0.1:$PORT/health" >/dev/null 2>&1 && break; sleep 0.25; done; }
stop_broker() { kill "$(cat broker.pid)" 2>/dev/null; for i in $(seq 1 40); do kill -0 "$(cat broker.pid)" 2>/dev/null || break; sleep 0.1; done; kill -9 "$(cat broker.pid)" 2>/dev/null; }
start_broker
dotnet "$SUB_DLL" 127.0.0.1 $PORT > sub.log 2>&1 & echo $! > sub.pid
sleep 2; node "$S/producer.js" 127.0.0.1 $PORT > producer.log 2>&1 & echo $! > producer.pid
sleep 8
for n in 1 2; do echo "RESTART-$n $(date +%H:%M:%S)" >> sub.log; stop_broker; sleep 1.2; start_broker; sleep 14; done
kill "$(cat sub.pid)" "$(cat producer.pid)" 2>/dev/null; stop_broker
grep -E "SUBRX|RESTART" sub.log | awk '/RESTART/{printf "\n%s\n", $0; next} {printf "%s %s | ", $3, $4}'; echo
grep -ci "exception\|Failed to get" sub.log | sed 's/^/exceptions in sub.log: /'

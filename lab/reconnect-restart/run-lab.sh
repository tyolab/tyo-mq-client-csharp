#!/bin/bash
# usage: run-lab.sh <label> <broker-dir> [port] [restart_gap_s]
# env: INTERVAL_MS=20 (publisher period), DEBUG=debug (client trace), PUB_DLL=path (default pub/bin/Release/net8.0/pub.dll;
#      use pub/bin/Release-deployed/pub.dll for the deployed 0.2.2 client). Needs: node, dotnet 8, curl, ss.
# Scenario: broker up → consumer + C# publisher → restart broker twice (like 16:46:49 / 16:47:59) → measure delivery.
set -u
LABEL=$1; BROKER=$2; PORT=${3:-17999}; GAP=${4:-20}
S=$(dirname "$(readlink -f "$0")"); PUB_DLL=$(readlink -f "${PUB_DLL:-$S/pub/bin/Release/net8.0/pub.dll}"); RUN=$S/run-$LABEL; rm -rf "$RUN"; mkdir -p "$RUN"; cd "$RUN"
start_broker() { ( cd "$RUN" && TYO_MQ_SETTINGS_FILE=$S/settings.json exec node "$BROKER/server.js" --port $PORT >> broker.log 2>&1 ) & echo $! > broker.pid; for i in $(seq 1 40); do curl -s -m 1 "http://127.0.0.1:$PORT/health" >/dev/null 2>&1 && break; sleep 0.25; done; }
stop_broker() { kill "$(cat broker.pid)" 2>/dev/null; for i in $(seq 1 40); do kill -0 "$(cat broker.pid)" 2>/dev/null || break; sleep 0.1; done; kill -9 "$(cat broker.pid)" 2>/dev/null; }
snap() { echo "$(stamp) sockets of pub pid $(cat pub.pid): $(ss -tnp 2>/dev/null | grep -E "pid=$(cat pub.pid)," | awk "{print \$1, \$4, \"->\", \$5}" | tr "\n" ";")" | tee -a timeline.log; }
stamp() { date +%H:%M:%S.%N | cut -c1-12; }
echo "$(stamp) lab=$LABEL broker=$BROKER port=$PORT" | tee -a timeline.log
start_broker; echo "$(stamp) broker up (v=$(curl -s -m 1 http://127.0.0.1:$PORT/health | grep -oE '"version":"[^"]+"'))" | tee -a timeline.log
node "$S/consumer.js" 127.0.0.1 $PORT > consumer.log 2>&1 & echo $! > consumer.pid
sleep 2
dotnet "$PUB_DLL" 127.0.0.1 $PORT ${INTERVAL_MS:-20} ${DEBUG:-} > pub.log 2>&1 & echo $! > pub.pid
sleep 8
snap
echo "$(stamp) RESTART-1 begin" | tee -a timeline.log; stop_broker; sleep 1.2; start_broker; echo "$(stamp) RESTART-1 broker back" | tee -a timeline.log
sleep 5; snap; sleep $((GAP-5))
echo "$(stamp) RESTART-2 begin" | tee -a timeline.log; stop_broker; sleep 1.2; start_broker; echo "$(stamp) RESTART-2 broker back" | tee -a timeline.log
sleep 5; snap; sleep $((GAP-5))
echo "$(stamp) END" | tee -a timeline.log
kill "$(cat pub.pid)" "$(cat consumer.pid)" 2>/dev/null; stop_broker
echo "=== $LABEL: consumer receipts per second (count, last seq) ==="; grep -E "^(RX|CONNECTED|FIRST)" consumer.log | awk '{printf "%s | ", $0} NR%4==0 {print ""}' | cut -c1-200; echo
echo "=== $LABEL: broker joins/disconnects ==="; grep -aE "Producer (joined|disconnected)|Now listening|hydrated|Consumer (joined|disconnected)" broker.log | sed -E 's/\x1b\[[0-9;]*m//g; s/ socket=.*//; s/ id=.*//' | cut -c1-110
echo "=== $LABEL: publisher log tail ==="; tail -5 pub.log | cut -c1-140

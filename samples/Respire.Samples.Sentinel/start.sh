#!/bin/sh
set -eu
pids=''
cleanup() { kill $pids 2>/dev/null || true; }
trap cleanup EXIT
trap 'exit 0' INT TERM

mkdir -p /data/7100 /data/7101 /tmp/server-logs
redis-server --port 7100 --dir /data/7100 --bind 0.0.0.0 --protected-mode no \
    --save '' --appendonly no > /tmp/server-logs/7100.log 2>&1 &
pids="$pids $!"
redis-server --port 7101 --dir /data/7101 --bind 0.0.0.0 --protected-mode no \
    --replicaof 127.0.0.1 7100 --replica-announce-ip 127.0.0.1 --replica-announce-port 7101 \
    --save '' --appendonly no > /tmp/server-logs/7101.log 2>&1 &
pids="$pids $!"

attempt=0
until redis-cli -p 7101 INFO replication 2>/dev/null | grep -q 'master_link_status:up'; do
    attempt=$((attempt + 1))
    [ "$attempt" -lt 30 ] || { cat /tmp/server-logs/7100.log /tmp/server-logs/7101.log; exit 1; }
    sleep 1
done

for port in 27100 27101 27102; do
    mkdir -p "/data/$port"
    cat > "/data/$port/sentinel.conf" <<EOF
port $port
bind 0.0.0.0
protected-mode no
dir /data/$port
sentinel announce-ip 127.0.0.1
sentinel announce-port $port
sentinel monitor sample-primary 127.0.0.1 7100 2
sentinel down-after-milliseconds sample-primary 1000
sentinel failover-timeout sample-primary 10000
sentinel parallel-syncs sample-primary 1
EOF
    redis-server "/data/$port/sentinel.conf" --sentinel > "/tmp/server-logs/$port.log" 2>&1 &
    pids="$pids $!"
done
# Check every tracked child: BusyBox wait -n can wait for the last background job.
while :; do
    for pid in $pids; do
        if ! kill -0 "$pid" 2>/dev/null; then
            status=0
            wait "$pid" || status=$?
            echo "A Redis process exited (status $status); stopping the topology." >&2
            exit 1
        fi
    done
    sleep 1
done

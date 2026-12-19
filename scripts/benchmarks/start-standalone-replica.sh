#!/bin/sh
set -eu
primary=${1:-6380}
replica=${2:-6381}
second_replica=${3:-6382}
redis-server --port "$primary" --bind 127.0.0.1 --protected-mode no --save '' --appendonly no --daemonize yes
for port in "$replica" "$second_replica"; do
  redis-server --port "$port" --bind 127.0.0.1 --protected-mode no --save '' --appendonly no \
    --replicaof 127.0.0.1 "$primary" --daemonize yes
done
for port in "$replica" "$second_replica"; do
  attempt=0
  until redis-cli -p "$port" INFO replication | tr -d '\r' | grep -qx 'master_link_status:up' \
    && redis-cli -p "$port" INFO replication | tr -d '\r' | grep -qx 'master_sync_in_progress:0'; do
    attempt=$((attempt + 1))
    if [ "$attempt" -ge 45 ]; then echo "Standalone replication on port $port did not become ready." >&2; exit 1; fi
    sleep 1
  done
done
redis-cli -p "$primary" INFO replication
redis-cli -p "$replica" INFO replication
redis-cli -p "$second_replica" INFO replication

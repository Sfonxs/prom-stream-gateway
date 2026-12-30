#!/usr/bin/env bash
# Runs a built image the way production does (redis and the gateway share one network namespace, the same environment
# variables and health checks), sends it every type of metric and checks /metrics, the logs and a clean stop.
#
# Usage: scripts/smoke-test.sh <image>      Needs docker and curl.
set -euo pipefail

image=${1:?Usage: $0 <image>}
redis_image=redis:7.4.11-alpine
queue=prom-stream-gateway:metric-queue
redis=psg-smoke-redis-$$
gateway=psg-smoke-gateway-$$

cleanup() {
  status=$?
  if [ "$status" -ne 0 ]; then
    echo "--- gateway logs"
    docker logs "$gateway" 2>&1 | tail -n 50 || true
  fi
  docker rm -f "$gateway" "$redis" >/dev/null 2>&1 || true
  exit "$status"
}
trap cleanup EXIT

fail() {
  echo "FAILED: $*" >&2
  exit 1
}

# wait_for <what> <command...>: tries the command for 60 seconds
wait_for() {
  local what=$1
  shift
  for _ in $(seq 120); do
    if "$@" >/dev/null 2>&1; then
      echo "ok: $what"
      return
    fi
    sleep 0.5
  done
  fail "$what"
}

metrics() {
  curl -fsS "http://$address/metrics"
}

# has_metrics <line...>: every line is in /metrics, exactly
has_metrics() {
  local body line
  body=$(metrics)
  for line in "$@"; do
    grep -qxF -- "$line" <<<"$body" || return 1
  done
}

push() {
  docker exec "$redis" redis-cli LPUSH "$queue" "$@" >/dev/null
}

echo "Image: $image ($(docker image inspect --format '{{.Os}}/{{.Architecture}}' "$image"))"

docker run -d --name "$redis" -p 127.0.0.1::8080 "$redis_image" redis-server --save '' --appendonly no >/dev/null
address=$(docker port "$redis" 8080/tcp | head -n 1)
wait_for "redis is healthy" docker exec "$redis" sh -c "redis-cli ping | grep -q PONG"

docker run -d --name "$gateway" --network "container:$redis" \
  -e Redis__ConnectionString=localhost:6379 \
  -e Redis__MetricQueueWorkers=6 \
  -e Redis__MetricQueueDatabase=0 \
  -e Redis__MetricQueueKey="$queue" \
  -e Metrics__SortIncomingLabels=true \
  -e Metrics__DisableMetaMetrics=false \
  -e Metrics__MetricQueuePopCount=25 \
  "$image" >/dev/null
wait_for "the gateway's health check passes" \
  docker exec "$gateway" sh -c "grep -qE ' 0+:1F90 0+:0+ 0A ' /proc/net/tcp /proc/net/tcp6"

[ "$(curl -fsS "http://$address/")" = ok ] || fail "GET / answers ok"
echo "ok: GET / answers ok"

for _ in 1 2 3; do
  push '{"type":"counter","name":"smoke_counter","help":"A counter.","value":2,"labels":{"b":"2","a":"1"}}'
done
push '{"type":"gauge","name":"smoke_gauge","value":5}'
wait_for "a gauge is exposed" has_metrics 'smoke_gauge 5'
push '{"type":"gauge","name":"smoke_gauge","value":36.7}'
push '{"type":"histogram","name":"smoke_histogram","value":0.75,"buckets":[0.5,1]}'
push '{"type":"summary","name":"smoke_summary","value":512,"quantiles":[0.5],"epsilons":[0.05]}'
push '{invalid_json'

wait_for "every type of metric is aggregated" has_metrics \
  '# HELP smoke_counter A counter.' \
  '# TYPE smoke_counter counter' \
  'smoke_counter{a="1",b="2"} 6' \
  'smoke_gauge 36.7' \
  'smoke_histogram_sum 0.75' \
  'smoke_histogram_count 1' \
  'smoke_histogram_bucket{le="0.5"} 0' \
  'smoke_histogram_bucket{le="1"} 1' \
  'smoke_histogram_bucket{le="+Inf"} 1' \
  'smoke_summary_sum 512' \
  'smoke_summary_count 1' \
  'smoke_summary{quantile="0.5"} 512' \
  'prom_stream_gateway_info 1'

invalid_metric_is_dropped() {
  grep -qE '^prom_stream_gateway_dropped_metrics_total\{.*\} 1$' <<<"$(metrics)"
}
wait_for "an invalid metric is dropped" invalid_metric_is_dropped

for worker in 0 1 2 3 4 5; do
  grep -qE "^prom_stream_gateway_redis_queue_empty_pops_total\{worker=\"$worker\"," <<<"$(metrics)" || fail "worker $worker runs"
done
echo "ok: all 6 workers run"

docker stop --time 30 "$gateway" >/dev/null
exit_code=$(docker inspect --format '{{.State.ExitCode}}' "$gateway")
[ "$exit_code" -eq 0 ] || fail "SIGTERM stops the gateway cleanly (exit code $exit_code)"
echo "ok: SIGTERM stops the gateway cleanly"

logs=$(docker logs "$gateway" 2>&1)
grep -q '"LogLevel":"Warning".*"Message":"Dropped invalid metric because' <<<"$logs" || fail "the dropped metric is logged as JSON"
[ "$(grep -c '"Message":"Worker [0-5] is stopping."' <<<"$logs")" -eq 6 ] || fail "every worker stops"
if grep -E '"LogLevel":"(Error|Critical)"' <<<"$logs"; then
  fail "there are no errors in the logs"
fi
echo "ok: the logs are JSON, without errors"

echo "Smoke test passed."

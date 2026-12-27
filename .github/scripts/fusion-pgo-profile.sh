#!/usr/bin/env bash
# Records the static PGO profile that HotChocolate.Fusion.AspNetCore ships for Native AOT publishes.
#
# Runs the k6 benchmark gateway (JIT, tiered PGO) under deep-recursion load against the composite source schemas and
# against the Apollo Federation source schemas, each once with the default transport configuration and once with alias
# batching. It traces every run with dotnet-trace and stops the gateway with SIGTERM because the runtime writes its PGO
# data at shutdown. dotnet-pgo merges the traces into one .mibc file. It covers the methods of HotChocolate and of the
# .NET libraries that the gateway runs, but not the methods of the benchmark gateway.
#
# dotnet-trace comes from nuget.org. dotnet-pgo is not published on nuget.org, it comes from the public dotnet-eng
# feed of the .NET team. Both are installed into a temporary tool path.
#
# Usage: .github/scripts/fusion-pgo-profile.sh [--output <file>] [--duration <seconds>]
#
# Requires the .NET SDK from global.json, k6, curl, lsof and python3. Ports 5220 to 5224 must be free.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
K6_DIR="$REPO_ROOT/src/HotChocolate/Fusion/benchmarks/k6"
GATEWAY_PROJECT="$K6_DIR/gf/eShop.Gateway/eShop.Gateway.csproj"
OUTPUT="$REPO_ROOT/src/HotChocolate/Fusion/src/MSBuild/HotChocolate.Fusion.AspNetCore.mibc"
DURATION=60
GATEWAY_PORT=5220
PORTS=(5220 5221 5222 5223 5224)

DOTNET_TRACE_VERSION="10.0.750501"
DOTNET_PGO_VERSION="11.0.0-preview.6.26310.106"
DOTNET_PGO_FEED="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-eng/nuget/v3/index.json"
TRACE_PROVIDERS="Microsoft-Windows-DotNETRuntime:0x1F000080018:5"

usage() {
  echo "Usage: $0 [--output <file>] [--duration <seconds>]" >&2
  exit 2
}

while [ $# -gt 0 ]; do
  case "$1" in
    --output) OUTPUT="${2:?--output needs a file}"; shift 2 ;;
    --duration) DURATION="${2:?--duration needs seconds}"; shift 2 ;;
    -h|--help) usage ;;
    *) echo "Unknown argument: $1" >&2; usage ;;
  esac
done

for tool in dotnet k6 curl lsof python3; do
  command -v "$tool" > /dev/null || { echo "$tool is required" >&2; exit 1; }
done

for port in "${PORTS[@]}"; do
  if lsof -ti "tcp:$port" -sTCP:LISTEN > /dev/null 2>&1; then
    echo "Port $port is in use. Stop the process that listens on it and run the script again." >&2
    exit 1
  fi
done

WORK_DIR="$(mktemp -d)"
TRACE_PID=""

# listeners: prints the IDs of the processes that listen on the benchmark ports.
listeners() {
  local port
  for port in "${PORTS[@]}"; do
    lsof -ti "tcp:$port" -sTCP:LISTEN 2>/dev/null || true
  done
}

# Every listener on the benchmark ports was started by this script, the ports were free when it started.
stop_services() {
  local pids i
  pids="$(listeners)"
  if [ -n "$pids" ]; then
    kill $pids 2>/dev/null || true
  fi
  for i in $(seq 1 30); do
    if [ -z "$(listeners)" ]; then
      return 0
    fi
    sleep 1
  done
  echo "A benchmark port is still in use" >&2
  return 1
}

cleanup() {
  local rc=$?
  stop_services || true
  if [ -n "$TRACE_PID" ]; then
    kill "$TRACE_PID" 2>/dev/null || true
    wait "$TRACE_PID" 2>/dev/null || true
  fi
  if [ "$rc" -eq 0 ]; then
    rm -rf "$WORK_DIR"
  else
    echo "Logs and traces are kept in $WORK_DIR" >&2
  fi
}
trap cleanup EXIT
trap 'exit 143' INT TERM

# wait_for_port <port> [pid]: waits until a GraphQL server answers on <port>, failing early when <pid> exits.
wait_for_port() {
  local port=$1 pid=${2:-} i
  for i in $(seq 1 60); do
    if curl -s "http://localhost:$port/graphql" -X POST -H "Content-Type: application/json" \
        -d '{"query":"{ __typename }"}' > /dev/null 2>&1; then
      return 0
    fi
    if [ -n "$pid" ] && ! kill -0 "$pid" 2>/dev/null; then
      break
    fi
    sleep 1
  done
  echo "Nothing answered on port $port" >&2
  return 1
}

echo "Installing dotnet-trace $DOTNET_TRACE_VERSION and dotnet-pgo $DOTNET_PGO_VERSION"
TOOLS_DIR="$WORK_DIR/tools"
dotnet tool install dotnet-trace --version "$DOTNET_TRACE_VERSION" --tool-path "$TOOLS_DIR" > /dev/null
dotnet tool install dotnet-pgo --version "$DOTNET_PGO_VERSION" --tool-path "$TOOLS_DIR" \
  --add-source "$DOTNET_PGO_FEED" > /dev/null

echo "Building the gateway"
dotnet build "$GATEWAY_PROJECT" -c Release --nologo -v quiet
GATEWAY_DLL="$(dotnet msbuild "$GATEWAY_PROJECT" -p:Configuration=Release -getProperty:TargetPath)"
GATEWAY_BIN="$(dirname "$GATEWAY_DLL")"

# write_alias_batching_far <gateway.far> <output>: writes a copy of the gateway configuration whose source schemas use
# alias batching only.
write_alias_batching_far() {
  python3 -I - "$1" "$2" <<'PY'
import json, sys, zipfile
with zipfile.ZipFile(sys.argv[1]) as source, zipfile.ZipFile(sys.argv[2], "w", zipfile.ZIP_DEFLATED) as target:
    for entry in source.infolist():
        data = source.read(entry.filename)
        if entry.filename.endswith("gateway-settings.json"):
            settings = json.loads(data)
            for schema in settings["sourceSchemas"].values():
                schema["transports"]["http"]["capabilities"] = {
                    "batching": {"variableBatching": False, "requestBatching": False, "aliasBatching": True}
                }
            data = json.dumps(settings, indent=2).encode()
        target.writestr(entry, data)
PY
}

# check_requests <k6_summary.json>: fails unless k6 sent requests and all of them succeeded.
check_requests() {
  python3 -I - "$1" <<'PY'
import json, sys
requests = json.load(open(sys.argv[1]))["metrics"]["success_rate"]["values"]
passes, fails = requests["passes"], requests["fails"]
if passes == 0 or fails != 0:
    sys.exit(f"{fails} of {passes + fails} requests failed.")
PY
}

# record <name> <flavor> <gateway.far>: one traced gateway run under the load of the benchmark in $K6_DIR/<flavor>,
# converted to <name>.mibc.
record() {
  local name=$1 flavor=$2 far=$3
  local run_dir="$WORK_DIR/$name" pid
  mkdir -p "$run_dir"
  cp "$far" "$run_dir/gateway.far"
  cp "$K6_DIR/$flavor/eShop.Gateway/appsettings.json" "$run_dir/"

  echo "Recording $name"
  (
    cd "$run_dir"
    exec env ASPNETCORE_URLS="http://localhost:$GATEWAY_PORT" ASPNETCORE_ENVIRONMENT=Production \
      DOTNET_TieredPGO=1 DOTNET_ReadyToRun=0 \
      "$TOOLS_DIR/dotnet-trace" collect --providers "$TRACE_PROVIDERS" --output "$run_dir/trace.nettrace" \
      -- dotnet "$GATEWAY_DLL"
  ) > "$run_dir/trace.log" 2>&1 &
  TRACE_PID=$!
  if ! wait_for_port "$GATEWAY_PORT" "$TRACE_PID"; then
    cat "$run_dir/trace.log" >&2
    exit 1
  fi

  if ! k6 run --quiet -e MODE=constant -e BENCH_OVER_TIME="${DURATION}s" \
      -e GATEWAY_ENDPOINT="http://localhost:$GATEWAY_PORT/graphql" -e SUMMARY_PATH="$run_dir" \
      "$K6_DIR/$flavor/deep-recursion.js" > "$run_dir/k6.log" 2>&1 \
    || ! check_requests "$run_dir/k6_summary.json"; then
    echo "The load of $name did not succeed, see $run_dir/k6.log" >&2
    exit 1
  fi

  pid="$(lsof -ti "tcp:$GATEWAY_PORT" -sTCP:LISTEN)"
  kill -TERM "$pid"
  wait "$TRACE_PID" || true
  TRACE_PID=""
  if [ ! -s "$run_dir/trace.nettrace" ]; then
    echo "dotnet-trace wrote no trace for $name, see $run_dir/trace.log" >&2
    cat "$run_dir/trace.log" >&2
    exit 1
  fi

  "$TOOLS_DIR/dotnet-pgo" create-mibc --trace "$run_dir/trace.nettrace" --output "$WORK_DIR/$name.mibc" \
    --exclude-methods '^Program[.+]' --reference "$GATEWAY_BIN/*.dll" > "$run_dir/create-mibc.log"
}

# record_source_schemas <name> <flavor>: records the gateway against the source schemas of the benchmark in
# $K6_DIR/<flavor>, with the default transport configuration and with alias batching.
record_source_schemas() {
  local name=$1 flavor=$2
  echo "Starting the $name source schemas"
  BENCHMARK_SUBGRAPH_DELAY_MS=4 "$K6_DIR/$flavor/start-source-schemas.sh" > "$WORK_DIR/sources-$name.log" 2>&1
  write_alias_batching_far "$K6_DIR/$flavor/eShop.Gateway/gateway.far" "$WORK_DIR/gateway-$name-alias.far"
  record "$name" "$flavor" "$K6_DIR/$flavor/eShop.Gateway/gateway.far"
  record "$name-alias-batching" "$flavor" "$WORK_DIR/gateway-$name-alias.far"
  stop_services
}

record_source_schemas composite gf
record_source_schemas apollo-federation af

"$TOOLS_DIR/dotnet-pgo" merge --input "$WORK_DIR/composite.mibc" --input "$WORK_DIR/composite-alias-batching.mibc" \
  --input "$WORK_DIR/apollo-federation.mibc" --input "$WORK_DIR/apollo-federation-alias-batching.mibc" \
  --output "$WORK_DIR/merged.mibc" > /dev/null
"$TOOLS_DIR/dotnet-pgo" dump --input "$WORK_DIR/merged.mibc" --output "$WORK_DIR/merged.json" > /dev/null

python3 -I - "$WORK_DIR/merged.json" <<'PY'
import json, sys
methods = json.load(open(sys.argv[1]))["Methods"]
with_data = [m["Method"] for m in methods if m.get("InstrumentationData")]
own = sum(1 for m in with_data if m.startswith("[HotChocolate."))
libraries = sum(1 for m in with_data if m.startswith(("[S.P.", "[System.", "[Microsoft.")))
print(f"{len(methods)} methods, with instrumentation data: {own} from HotChocolate, {libraries} from the .NET libraries")
if own == 0 or libraries == 0:
    sys.exit("The profile has no instrumentation data for HotChocolate or for the .NET libraries.")
if any(m["Method"].startswith("[eShop.Gateway]") for m in methods):
    sys.exit("The profile contains methods of the benchmark gateway.")
PY

mkdir -p "$(dirname "$OUTPUT")"
cp "$WORK_DIR/merged.mibc" "$OUTPUT"
echo "Wrote $OUTPUT ($(stat -c %s "$OUTPUT") bytes)"

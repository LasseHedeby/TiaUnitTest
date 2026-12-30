#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROTO_DIR="${ROOT_DIR}/proto"
PY_OUT="${ROOT_DIR}/python/src/tiaut/proto"

mkdir -p "${PY_OUT}"

echo "Generating Python gRPC stubs into ${PY_OUT}..."
uv --project "${ROOT_DIR}/python" run python -m grpc_tools.protoc \
  -I "${PROTO_DIR}" \
  --python_out="${PY_OUT}" \
  --grpc_python_out="${PY_OUT}" \
  --pyi_out="${PY_OUT}" \
  "${PROTO_DIR}/tiaut/v1/sim_agent.proto"

# Ensure package __init__.py files exist and fix relative import in generated grpc stub
touch "${PY_OUT}/__init__.py" "${PY_OUT}/tiaut/__init__.py" "${PY_OUT}/tiaut/v1/__init__.py"
sed -i 's/^from tiaut\.v1 import sim_agent_pb2/from tiaut.proto.tiaut.v1 import sim_agent_pb2/' \
  "${PY_OUT}/tiaut/v1/sim_agent_pb2_grpc.py"

echo "Done."

#!/usr/bin/env bash
# Downloads the local embedding model used for semantic search (no API key needed).
# BAAI/bge-small-en-v1.5: 384 dimensions, ~130 MB, MIT licence.
# For non-English sites, consider intfloat/multilingual-e5-small (also 384 dimensions) and set LiteCMS:Embeddings:ModelId.
set -euo pipefail
cd "$(dirname "$0")/.."
DIR=models/bge-small-en-v1.5
mkdir -p "$DIR"
BASE=https://huggingface.co/BAAI/bge-small-en-v1.5/resolve/main
[ -f "$DIR/model.onnx" ] || curl -fL --progress-bar -o "$DIR/model.onnx" "$BASE/onnx/model.onnx"
[ -f "$DIR/vocab.txt" ]  || curl -fL --progress-bar -o "$DIR/vocab.txt"  "$BASE/vocab.txt"
echo "Model ready in $DIR. Restart LiteCMS.MCP and LiteCMS.Worker to enable semantic search."

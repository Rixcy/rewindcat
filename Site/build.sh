#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p build/site
cp Site/index.html Site/site.css Site/site.js Site/assets/* \
  Web/skyline.webp docs/{capture,timeline}.webp \
  Fonts/{inter,jetbrains-mono}-latin-wght-normal.woff2 Fonts/{inter,mono}.txt build/site/
cp LICENSE build/site/LICENSE.txt

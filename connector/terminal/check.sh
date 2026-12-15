#!/usr/bin/env bash
# Confronta i file di xterm.js inclusi nel Launcher con quelli del pacchetto npm della versione in
# package.json (aggiornata da Dependabot). Con --copy li sostituisce: dopo un aggiornamento di
# Dependabot basta "connector/terminal/check.sh --copy" e un commit.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
assets="$here/../src/Launcher.Connector/Assets/terminal"
cd "$here"
npm ci --ignore-scripts --no-audit --no-fund --silent
status=0
for pair in "@xterm/xterm/lib/xterm.js:xterm.js" "@xterm/xterm/css/xterm.css:xterm.css" "@xterm/addon-fit/lib/addon-fit.js:addon-fit.js"; do
  source="node_modules/${pair%%:*}"
  target="$assets/${pair##*:}"
  if ! cmp -s "$source" "$target"; then
    if [[ "${1:-}" == "--copy" ]]; then
      cp "$source" "$target"
      echo "Aggiornato ${pair##*:}"
    else
      echo "::error file=connector/terminal/package.json::${pair##*:} non coincide con la versione di package.json: eseguire connector/terminal/check.sh --copy"
      status=1
    fi
  fi
done
if [[ "${1:-}" == "--copy" ]]; then
  cp node_modules/@xterm/xterm/LICENSE "$assets/LICENSE-xterm.txt"
fi
exit $status

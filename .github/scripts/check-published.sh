#!/usr/bin/env bash
# La versione di .NET usata dai sorgenti indicati (quelli dell'ultima versione pubblicata) ha
# correzioni di sicurezza uscite dopo? Si confronta con l'elenco ufficiale delle versioni di Microsoft.
# Uso: check-published.sh <cartella dei sorgenti>. Esce con 1 se manca una correzione.
set -euo pipefail

root=${1:?"indicare la cartella dei sorgenti"}
metadata=${DOTNET_METADATA:-https://builds.dotnet.microsoft.com/dotnet/release-metadata}
summary=${GITHUB_STEP_SUMMARY:-/dev/null}
status=0

# check <descrizione> <versione> <condizione jq che riconosce la versione in una release>
check() {
  local name=$1 version=$2 match=$3 channel missing
  if [[ ! $version =~ ^([0-9]+\.[0-9]+)\.[0-9]+ ]]; then
    echo "::error::$name: versione non trovata nei sorgenti"
    status=1
    return
  fi

  channel=${BASH_REMATCH[1]}
  if ! missing=$(curl -sSf --retry 3 --max-time 60 "$metadata/$channel/releases.json" | jq -r --arg v "$version" '
      def num: split("-")[0] | split(".") | map(tonumber);
      ([.releases[] | select('"$match"')] | first) as $used
      | if $used == null then error("versione \($v) non presente nell'\''elenco di Microsoft") else . end
      | (if ."support-phase" == "eol" then "- .NET \(."channel-version") non riceve più correzioni" else empty end),
        (.releases[] | select(.security and (."release-version" | num) > ($used."release-version" | num))
          | "- .NET \(."release-version") del \(."release-date"): \([."cve-list"[]?."cve-id"] | join(", "))")'); then
    echo "::error::$name $version: controllo non riuscito"
    status=1
  elif [[ -n $missing ]]; then
    echo "::error::$name $version senza le ultime correzioni di sicurezza, serve una nuova versione"
    printf '### %s %s, mancano\n%s\n\n' "$name" "$version" "$missing" | tee -a "$summary"
    status=1
  else
    echo "$name $version, nessuna correzione di sicurezza mancante" | tee -a "$summary"
  fi
}

check "Portale, immagine Docker con ASP.NET Core" \
  "$(sed -nE 's#^FROM mcr\.microsoft\.com/dotnet/aspnet:([0-9.]+).*#\1#p' "$root/server/Dockerfile" | head -n 1)" \
  '."aspnetcore-runtime".version? == $v'

# Il Launcher contiene il runtime dell'SDK con cui è compilato.
check "Launcher, SDK .NET" \
  "$(jq -r '.sdk.version // ""' "$root/connector/global.json")" \
  'any(.sdks[]?; .version == $v)'

exit "$status"

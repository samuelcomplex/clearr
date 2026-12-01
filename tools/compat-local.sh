#!/usr/bin/env bash
# Runs the compatibility check (.github/workflows/compatibility.yml) on this machine against real
# Jellyfin, Sonarr, Radarr and Seerr containers, then removes them again. Needs Docker and .NET 10.
#   tools/compat-local.sh                          # Jellyfin latest, Sonarr/Radarr latest, Seerr latest
#   tools/compat-local.sh 10.11.11 latest latest   # Jellyfin version, *arr tag, Seerr tag
#   KEEP=1 tools/compat-local.sh                   # leave the containers running afterwards to look around
set -euo pipefail
JF=${1:-latest}; ARR=${2:-latest}; SEERR=${3:-latest}
cd "$(dirname "$0")/.."
T=$(mktemp -d /tmp/clearr-compat.XXXX)
M="$T/media"
P=clearr-compat
cleanup() {
  if [ "${KEEP:-0}" = 1 ]; then echo "Containers kept ($P-*). Remove with: docker rm -f \$(docker ps -aq -f name=$P-)"; return; fi
  docker rm -f "$P-jellyfin" "$P-sonarr" "$P-radarr" "$P-seerr" >/dev/null 2>&1 || true
  # Files inside were written by the containers; delete them from a container too.
  docker run --rm -v "$T:/t" alpine sh -c 'rm -rf /t/*' >/dev/null 2>&1 || true
  rm -rf "$T"
}
trap cleanup EXIT
docker rm -f "$P-jellyfin" "$P-sonarr" "$P-radarr" "$P-seerr" >/dev/null 2>&1 || true

echo "==> Test media"
SHOW="tv/Breaking Bad (2008) [tmdbid-1396]"
mkdir -p "$M/$SHOW/Season 01" "$M/$SHOW/Season 02" "$M/movies/The Matrix (1999) [tmdbid-603]"
gen() { docker run --rm -v "$M:/media" --entrypoint /usr/lib/jellyfin-ffmpeg/ffmpeg jellyfin/jellyfin:latest \
          -loglevel error -f lavfi -i testsrc=size=160x120:rate=1 -t 120 -c:v libx264 -pix_fmt yuv420p "/media/$1"; }
gen "$SHOW/Season 01/Breaking Bad - S01E01 - HDTV-720p.mkv"
gen "$SHOW/Season 01/Breaking Bad - S01E02 - HDTV-720p.mkv"
gen "$SHOW/Season 02/Breaking Bad - S02E01 - HDTV-720p.mkv"
gen "movies/The Matrix (1999) [tmdbid-603]/The Matrix (1999) Bluray-1080p.mkv"
docker run --rm -v "$M:/media" alpine chmod -R a+rwX /media

echo "==> Starting Jellyfin $JF, Sonarr/Radarr $ARR, Seerr $SEERR"
docker run -d --name "$P-jellyfin" -p 8096:8096 -v "$M:/media" "jellyfin/jellyfin:$JF" >/dev/null
mkdir -p "$T/seerr" "$T/sonarr" "$T/radarr" && chmod 777 "$T/seerr"
docker run -d --name "$P-seerr" -p 5055:5055 --add-host host.docker.internal:host-gateway -v "$T/seerr:/app/config" "seerr/seerr:$SEERR" >/dev/null
docker run -d --name "$P-sonarr" -p 8989:8989 -e PUID="$(id -u)" -e PGID="$(id -g)" -v "$T/sonarr:/config" -v "$M/tv:/tv" "lscr.io/linuxserver/sonarr:$ARR" >/dev/null
docker run -d --name "$P-radarr" -p 7878:7878 -e PUID="$(id -u)" -e PGID="$(id -g)" -v "$T/radarr:/config" -v "$M/movies:/movies" "lscr.io/linuxserver/radarr:$ARR" >/dev/null
key() { sed -n 's:.*<ApiKey>\(.*\)</ApiKey>.*:\1:p' "$T/$1/config.xml" 2>/dev/null || true; }
S=; R=
for _ in $(seq 1 90); do
  S=$(key sonarr); R=$(key radarr)
  if [ -n "$S" ] && [ -n "$R" ] \
     && curl -sf -H "X-Api-Key: $S" http://localhost:8989/api/v3/system/status >/dev/null \
     && curl -sf -H "X-Api-Key: $R" http://localhost:7878/api/v3/system/status >/dev/null; then break; fi
  sleep 2
done
if [ -z "$S" ] || [ -z "$R" ]; then docker logs "$P-sonarr" | tail -50; docker logs "$P-radarr" | tail -50; exit 1; fi

echo "==> Clearr end-to-end"
if JELLYFIN_URL=http://localhost:8096 SONARR_URL=http://localhost:8989 RADARR_URL=http://localhost:7878 SEERR_URL=http://localhost:5055 \
   SEERR_JELLYFIN_HOST=host.docker.internal SONARR_API_KEY="$S" RADARR_API_KEY="$R" MEDIA_DIR="$M" dotnet run --project tests/Integration; then
  echo "==> PASSED"
else
  for c in jellyfin sonarr radarr seerr; do echo "--- $c (last 60 lines)"; docker logs "$P-$c" 2>&1 | tail -60; done
  echo "==> FAILED"; exit 1
fi

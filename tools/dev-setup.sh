#!/usr/bin/env bash
# Sets up an Ubuntu 24.04 machine for working on Clearr and Clearr for Jellyfin:
# Docker, .NET 8 + 10 SDKs, Node 22, git, GitHub CLI, Claude Code, and both repos in ~/src.
# Run as your normal user (not root):
#   curl -fsSL https://raw.githubusercontent.com/samuelcomplex/clearr/main/tools/dev-setup.sh | bash
set -euo pipefail

if [ "$(id -u)" = 0 ]; then echo "Run this as your normal user, not root (it uses sudo where needed)."; exit 1; fi
step() { printf '\n\033[1;36m==> %s\033[0m\n' "$1"; }

step "Base packages"
sudo apt-get update -q
sudo DEBIAN_FRONTEND=noninteractive apt-get upgrade -yq
sudo DEBIAN_FRONTEND=noninteractive apt-get install -yq ca-certificates curl gnupg git jq unzip build-essential

step "Docker (official packages, not the snap)"
if ! command -v docker >/dev/null; then
  sudo install -m 0755 -d /etc/apt/keyrings
  sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
  sudo chmod a+r /etc/apt/keyrings/docker.asc
  # shellcheck disable=SC1091
  . /etc/os-release
  echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu ${VERSION_CODENAME} stable" | sudo tee /etc/apt/sources.list.d/docker.list >/dev/null
  sudo apt-get update -q
  sudo DEBIAN_FRONTEND=noninteractive apt-get install -yq docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
fi
sudo usermod -aG docker "$USER"

step ".NET SDKs 10 and 8"
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
for ch in 10.0 8.0; do sudo bash /tmp/dotnet-install.sh --channel "$ch" --install-dir /usr/share/dotnet; done
sudo ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet
# shellcheck disable=SC2016 # written literally into .bashrc
grep -q DOTNET_ROOT ~/.bashrc || printf '\nexport DOTNET_ROOT=/usr/share/dotnet\nexport PATH="$PATH:$HOME/.dotnet/tools"\nexport DOTNET_CLI_TELEMETRY_OPTOUT=1\n' >> ~/.bashrc

step "Node.js 22"
if ! command -v node >/dev/null || [ "$(node -v | cut -d. -f1)" != v22 ]; then
  curl -fsSL https://deb.nodesource.com/setup_22.x | sudo -E bash -
  sudo DEBIAN_FRONTEND=noninteractive apt-get install -yq nodejs
fi

step "GitHub CLI"
if ! command -v gh >/dev/null; then
  sudo curl -fsSL https://cli.github.com/packages/githubcli-archive-keyring.gpg -o /etc/apt/keyrings/githubcli-archive-keyring.gpg
  sudo chmod a+r /etc/apt/keyrings/githubcli-archive-keyring.gpg
  echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/githubcli-archive-keyring.gpg] https://cli.github.com/packages stable main" | sudo tee /etc/apt/sources.list.d/github-cli.list >/dev/null
  sudo apt-get update -q
  sudo DEBIAN_FRONTEND=noninteractive apt-get install -yq gh
fi

step "Claude Code"
command -v claude >/dev/null || curl -fsSL https://claude.ai/install.sh | bash

step "Repos in ~/src"
mkdir -p ~/src
[ -d ~/src/clearr ] || git clone https://github.com/samuelcomplex/clearr.git ~/src/clearr
[ -d ~/src/clearr-plugin ] || git clone --recurse-submodules https://github.com/samuelcomplex/clearr-plugin.git ~/src/clearr-plugin

step "Browser for the UI tests"
(cd ~/src/clearr && npm ci && npx playwright install --with-deps chromium)

step "Docker images the real-world tests use (Jellyfin, Sonarr, Radarr, Seerr)"
for img in jellyfin/jellyfin:latest linuxserver/sonarr:latest linuxserver/radarr:latest seerr/seerr:latest; do
  sudo docker pull -q "$img" || echo "  (couldn't pull $img now; the tests will fetch it later)"
done

cat <<'EOF'

Done. Three things left, each one time only:
  1. Log out and back in (or reboot) so Docker works without sudo.
  2. gh auth login      → choose GitHub.com, HTTPS, "Login with a web browser", and enter the code it shows.
  3. cd ~/src/clearr && claude   → sign in with your Claude account when it asks.
EOF

#!/usr/bin/env bash
# Makes the development VM start Claude Code's Remote Control server for ~/src/clearr at every boot,
# inside a tmux session called "clearr" (look at it with: tmux attach -t clearr; leave with Ctrl+B then D).
# If the server stops (e.g. after a long network outage) it starts again after 30 seconds.
# Run once as your normal user:  bash ~/src/clearr/tools/vm-autostart.sh
# Undo:  sudo systemctl disable --now clearr-claude && sudo rm /etc/systemd/system/clearr-claude.service
set -euo pipefail
if [ "$(id -u)" = 0 ]; then echo "Run this as your normal user, not root."; exit 1; fi
command -v claude >/dev/null || { echo "Claude Code isn't installed (run tools/dev-setup.sh first)."; exit 1; }
DIR="$HOME/src/clearr"

# The loop that runs inside tmux. --continue brings back the previous conversation; the first time there is none.
cat > "$HOME/.clearr-remote.sh" <<SCRIPT
#!/usr/bin/env bash
cd "$DIR" || exit 1
while true; do
  git pull --ff-only -q || true
  claude remote-control --continue --name "Clearr VM" || claude remote-control --name "Clearr VM"
  echo "Remote Control stopped; starting again in 30 seconds (Ctrl+C to stop)."
  sleep 30
done
SCRIPT
chmod +x "$HOME/.clearr-remote.sh"

sudo tee /etc/systemd/system/clearr-claude.service >/dev/null <<UNIT
[Unit]
Description=Claude Code Remote Control for Clearr (tmux session "clearr")
Wants=network-online.target
After=network-online.target docker.service

[Service]
Type=forking
User=$USER
WorkingDirectory=$DIR
ExecStart=/usr/bin/tmux new-session -d -s clearr "bash -lic $HOME/.clearr-remote.sh"
ExecStop=/usr/bin/tmux kill-session -t clearr
RemainAfterExit=yes

[Install]
WantedBy=multi-user.target
UNIT

# Stop the copy started by hand, so the service can take over.
tmux kill-session -t clearr 2>/dev/null || true
sudo systemctl daemon-reload
sudo systemctl enable --now clearr-claude
sleep 3
if tmux has-session -t clearr 2>/dev/null; then
  echo "Done: Remote Control is running and will start by itself after every reboot."
  echo "Find it as \"Clearr VM\" at claude.ai/code (reload the page)."
else
  echo "The service didn't start; see: sudo systemctl status clearr-claude"
fi

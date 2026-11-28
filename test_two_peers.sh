#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_P1="/tmp/whispernet-p1"
ROOT_P2="/tmp/whispernet-p2"

if [[ "${1:-}" == "--clean" ]]; then
    echo "[test_two_peers] Cleaning /tmp/whispernet-p1 and /tmp/whispernet-p2..."
    rm -rf "$ROOT_P1" "$ROOT_P2"
fi

echo "[test_two_peers] Stopping any existing whispernetd / GUI processes..."
pkill -f "whispernetd.dll" || true
pkill -f "Whispernet.Client.Linux.Gui.dll" || true
sleep 0.5

echo "[test_two_peers] Building Whispernet.Daemon.Linux and Whispernet.Client.Linux.Gui..."
dotnet build "$SCRIPT_DIR/src/Whispernet.Daemon.Linux/Whispernet.Daemon.Linux.csproj" --no-restore
dotnet build "$SCRIPT_DIR/src/Whispernet.Client.Linux.Gui/Whispernet.Client.Linux.Gui.csproj" --no-restore

DAEMON_DLL="$SCRIPT_DIR/src/Whispernet.Daemon.Linux/bin/Debug/net10.0/whispernetd.dll"
GUI_DLL="$SCRIPT_DIR/src/Whispernet.Client.Linux.Gui/bin/Debug/net10.0/Whispernet.Client.Linux.Gui.dll"

mkdir -p "$ROOT_P1/daemon" "$ROOT_P2/daemon"

launch_peer() {
    local name="$1"
    local root_dir="$2"
    local log_file="$root_dir/daemon.log"

    dbus-run-session -- bash -c "
        dotnet \"$DAEMON_DLL\" --root \"$root_dir/daemon\" >\"$log_file\" 2>&1 &
        DAEMON_PID=\$!

        # Wait until whispernetd reports it is listening on D-Bus (up to 15s)
        for _ in \$(seq 1 60); do
            if grep -q 'Listening on D-Bus' \"$log_file\" 2>/dev/null; then
                break
            fi
            sleep 0.25
        done

        echo \"[$name] Daemon ready (\$(grep 'SelfId=' \"$log_file\" | head -n 1))\"
        dotnet \"$GUI_DLL\" --root \"$root_dir\"
        kill \$DAEMON_PID 2>/dev/null || true
    "
}

cleanup() {
    echo ""
    echo "[test_two_peers] Shutting down..."
    pkill -f "whispernetd.dll" || true
    pkill -f "Whispernet.Client.Linux.Gui.dll" || true
}
trap cleanup EXIT INT TERM

echo "[test_two_peers] Launching Peer 1 ($ROOT_P1) and Peer 2 ($ROOT_P2)..."
launch_peer "Peer 1" "$ROOT_P1" &
PID1=$!
launch_peer "Peer 2" "$ROOT_P2" &
PID2=$!

wait "$PID1" "$PID2"

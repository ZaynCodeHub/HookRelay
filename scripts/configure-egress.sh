#!/usr/bin/env bash
set -euo pipefail
# Apply on the dedicated Linux deploy host after installing Docker.
external=${1:-$(ip route get 1.1.1.1 | awk '{for (i = 1; i < NF; i++) if ($i == "dev") {print $(i+1); exit}}')}
[[ "$external" =~ ^[A-Za-z0-9_.-]+$ ]]
configure() {
  local iptables=$1
  shift
  "$iptables" -N HOOKRELAY_EGRESS 2>/dev/null || "$iptables" -S HOOKRELAY_EGRESS >/dev/null
  local cidr
  for cidr in "$@"; do
    "$iptables" -C HOOKRELAY_EGRESS -d "$cidr" -j REJECT 2>/dev/null ||
      "$iptables" -A HOOKRELAY_EGRESS -d "$cidr" -j REJECT
  done
  "$iptables" -C DOCKER-USER -o "$external" -j HOOKRELAY_EGRESS 2>/dev/null ||
    "$iptables" -I DOCKER-USER 1 -o "$external" -j HOOKRELAY_EGRESS
}
configure iptables 0.0.0.0/8 10.0.0.0/8 100.64.0.0/10 127.0.0.0/8 169.254.0.0/16 172.16.0.0/12 192.168.0.0/16 198.18.0.0/15 224.0.0.0/4 240.0.0.0/4 168.63.129.16/32
if ip6tables -S DOCKER-USER >/dev/null 2>&1; then
  configure ip6tables ::/128 ::1/128 64:ff9b::/96 fc00::/7 fe80::/10 ff00::/8
fi

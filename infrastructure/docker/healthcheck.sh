#!/bin/bash
# The base runtime includes Bash, so the probe adds no HTTP client dependency.
set -euo pipefail
exec 3<>/dev/tcp/127.0.0.1/8080
printf 'GET %s HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' "$1" >&3
IFS= read -r -t 3 status <&3
[[ "$status" == HTTP/*" 200 "* ]]

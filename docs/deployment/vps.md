# Low-cost Linux VPS

Use Ubuntu 24.04 on a provider with a 2 vCPU, 4 GB RAM option, a fixed IPv4 address and persistent block storage or a durable root disk. Compare the provider's current monthly VM, disk, bandwidth, public address and snapshot charges.

1. Install Docker Engine and Compose v2. Permit 80/443 from internet clients and allow 22 only from designated operator or deployment addresses. Use SSH public keys and disable root and password logins.
2. Set up `/srv/hookrelay-data` on persistent storage. Create `postgres` as root mode 0700 and `keys` with UID and GID 1654 mode 0700. Ensure Docker starts after the persistent mount.
3. Point DNS at the instance. Follow the [production host, certificate and release instructions](azure.md#configure-the-host) using the same production Compose file. Enable the forwarding firewall service.
4. Configure encrypted, off-host backups. The included upload integration uses Azure managed identity. Elsewhere, schedule `scripts/backup.sh` with `HOOKRELAY_COMPOSE_MODE=production` and send its archives and checksums using your provider's private object store client. Scope upload credentials to the backup prefix, configure retention, and log upload failures.
5. Run the isolated restoration check regularly. Keep access to the escrowed keyring certificate and password during a VPS outage.

The same single-VM recovery and maintenance limitations apply. [Operational procedures](../runbooks/operations.md)

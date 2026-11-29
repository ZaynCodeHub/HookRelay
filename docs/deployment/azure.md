# Azure single-VM deployment

Terraform defines an Ubuntu 24.04 VM, a separate persistent PostgreSQL disk, a static public IPv4 address, a network security group, a private backup container and a resource-group budget. Caddy obtains certificates for the DNS name you supply. Docker Compose keeps the database and monitoring services on private networks.

## Estimate recurring cost

East US public Azure Retail Prices API list rates checked November 29, 2026 Pacific time. Figures cover 730 hours and example usage in USD.

| Meter | Rate or assumption | Monthly estimate |
| --- | --- | ---: |
| Linux Standard_B2s | $0.0416/hour | $30.37 |
| OS and database Standard SSD E4 LRS | Two 32 GiB disk tiers at $2.40 each | $4.80 |
| Standard static public IPv4 | $0.005/hour | $3.65 |
| Hot LRS backup storage | 10 GB at $0.0208/GB | $0.21 |
| Baseline | Before transactions, egress, mail, tax and domain | **$39.03** |

Reprice the selected region and SKU before provisioning. B-series CPU credits can limit sustained throughput. The budget alerts at 70%, 90% and 100% of the configured monthly threshold. Charges continue after the threshold is crossed. [Azure Retail Prices API](https://learn.microsoft.com/rest/api/cost-management/retail-prices/azure-retail-prices)

## Plan infrastructure

1. Install Azure CLI and Terraform. Authenticate with an Azure subscription where you have resource creation, budget configuration and role assignment permissions.
2. In `infrastructure/terraform`, copy `terraform.tfvars.example` to `terraform.tfvars`. Set the subscription ID, region, operator **public** SSH key, narrow operator source CIDR, globally unique backup account name, current billing month start and budget email addresses.
3. Run `terraform init`, `terraform validate` and `terraform plan -out=release.tfplan`. Review the plan and current prices before you run `terraform apply release.tfplan`. Keep state in an access-controlled backend or store an encrypted copy of local state so the operator can recover adopted resources.
4. Create a DNS A record pointing to `terraform output -raw public_ip`. Supply a public hostname already approved for outbound webhook requests. The stock production config accepts an HTTPS destination on the exact configured hostname.
5. Connect to the SSH target and wait for `sudo cloud-init status --wait`. Confirm `findmnt /srv/hookrelay-data`, `sudo systemctl is-active docker` and `sudo docker compose version`. Deployment expects the database and keyring directories from cloud-init to exist on the mounted disk.

## Configure the host

Install the repository at `/opt/hookrelay` from a reviewed release. Keep that checkout writable only to production operators and ensure Git is absent from the application container. On a host serving initial traffic, install the egress policy before deploying:

```bash
sudo install -m 0644 infrastructure/systemd/hookrelay-egress.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now hookrelay-egress.service
```

The forwarding rules prevent Docker traffic from reaching private, local, metadata and special-purpose IPv4 networks through the VM's external interface. The API and worker also validate destinations when connecting. Use an IPv4-only VM configuration or enforce equivalent IPv6 egress policy in the hosting network. The host keeps Azure managed identity access for backup uploads.

Create the application configuration from the checked-in example:

```bash
sudo install -d -m 0700 /etc/hookrelay /var/backups/hookrelay
sudo install -m 0600 infrastructure/production.env.example .env.production
sudoedit .env.production
```

Use `openssl rand -hex 32` on the VM for the PostgreSQL password and a distinct data protection certificate password. Set `IMAGE_REGISTRY` to the lowercase GHCR repository prefix. For private packages, log in to GHCR on the VM with a read-only deployment credential. Set a verified SMTP sender and credentials. Restrict file access before adding secrets. Compose environment variables are visible to Docker administrators.

Create or provision an RSA PKCS#12 certificate to encrypt the ASP.NET Data Protection keyring. A self-signed certificate can be used for this internal encryption purpose. Store the certificate and password in a separately controlled secret vault with recovery access.

```bash
umask 077
work_dir=$(mktemp -d)
openssl req -x509 -newkey rsa:3072 -sha256 -days 1825 -noenc \
  -subj /CN=HookRelay-Data-Protection \
  -keyout "$work_dir/protection.key" -out "$work_dir/protection.crt"
openssl pkcs12 -export -in "$work_dir/protection.crt" -inkey "$work_dir/protection.key" \
  -out "$work_dir/protection.pfx"
sudo install -m 0440 -o root -g 1654 "$work_dir/protection.pfx" /etc/hookrelay/protection.pfx
rm -rf "$work_dir"
```

Supply the export password as `DATA_PROTECTION_CERT_PASSWORD`. TLS certificates for the public site are obtained separately by Caddy. Prior to rotating the protection certificate, plan keyring re-encryption or retain the old certificate for key unprotection in future app deployments. Old keys may still protect API webhook secrets and session state.

## Use the release pipeline

The validate workflow builds and scans the four application images and publishes main-branch builds to GHCR using their full commit SHA. Configure the repository's `production` environment with required reviewers. Configure a trusted Linux x64 deployment runner labeled `hookrelay-deploy` on the authorized network; dedicate it to reviewed production deployments. The runner needs the GitHub CLI and OpenSSH client.

Set the production secrets `DEPLOY_SSH_TARGET`, `DEPLOY_SSH_PRIVATE_KEY` and `DEPLOY_SSH_KNOWN_HOSTS`. Restrict the authorized key to the deployment command and pin the verified VM host key. The deploy user must be allowed to run the root-controlled release command against the protected stack files. Treat Docker access as root-equivalent. Never provide deployment or registry credentials to pull-request jobs.

For the initial release or a manual operator deployment, run `sudo /opt/hookrelay/scripts/deploy.sh COMMIT_SHA` on the VM. The script serializes deployments, pulls versioned images, backs up the existing database and keyring, stops the app stack, applies EF migrations, waits for service readiness, and checks public HTTPS. A schema incompatibility can require restoring the pre-migration backup. [Rollback and restoration](../runbooks/operations.md)

## Optional public demonstration

By default, production runs with the interactive demo disabled. The opt-in Compose file enables it with a receiver on the private data network. The worker's internal exception is limited to that receiver origin and the fixed demo delivery paths. Regular webhook destinations still require the configured public hostname. Demo sessions expire after 30 minutes, have a ten-event limit, and share daily and concurrent capacity limits.

Generate two distinct `openssl rand -hex 32` secrets for `DEMO_SIGNING_SECRET` and `DEMO_CONTROL_SECRET` in `.env.production`. On the production VM, create the root-controlled marker at `/opt/hookrelay/.deployment/enable-public-demo` and run the normal deployment script. Remove the marker and redeploy to turn the demo off. Keep the demo receiver's internal port unpublished.

## Install off-host backup and monitoring

Install Azure CLI on the VM using the official repository. The VM system-assigned identity has a backup-container-scoped Blob Data Contributor role. Write this root-only configuration to `/etc/hookrelay/backup.env`:

```dotenv
HOOKRELAY_BACKUP_AZURE_ACCOUNT=your-terraform-backup-account
HOOKRELAY_BACKUP_AZURE_CONTAINER=backups
```

Enable the timer after the first healthy release:

```bash
sudo install -m 0644 infrastructure/systemd/hookrelay-backup.{service,timer} /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now hookrelay-backup.timer
sudo systemctl start hookrelay-backup.service
sudo journalctl -u hookrelay-backup.service --since today
```

Verify the archives in Blob Storage and perform a restoration drill. Data is encrypted using the provider's at-rest encryption. The keyring XML files are also encrypted using the application certificate.

Grafana and Prometheus are optional. Set a unique Grafana admin password, then start the profile on a VM with enough free memory. Use an SSH forwarding session from the authorized network to access the loopback Grafana port:

```bash
sudo env RELEASE_SHA="$(sudo cat .deployment/current)" docker compose --env-file .env.production \
  -f docker-compose.production.yml --profile observability up -d prometheus grafana
ssh -N -L 3000:127.0.0.1:3000 relayops@relay.example.com
```

Start with eight concurrent deliveries per worker and measure CPU credits, database connections, latency and queue age before adjusting concurrency. [Azure CLI installation](https://learn.microsoft.com/cli/azure/install-azure-cli)

## Availability and migration path

The API, worker, database and proxy share one VM. A VM interruption takes the platform offline until the instance returns or another host is restored. Logical backups provide recovery up to the last complete archive. The deployment does not provision automatic PostgreSQL failover or multi-region replicas.

As traffic increases, first add independently deployed worker replicas and profile queue claim queries. Move PostgreSQL to a managed highly available instance when the recovery requirement justifies the cost. Add API replicas behind a proxy once API-side aggregate rate limiting and SignalR cross-instance delivery have been verified. A broker should be evaluated against measured queue contention and preserve PostgreSQL's atomic event and delivery acceptance.

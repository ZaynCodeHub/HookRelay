output "public_ip" {
  description = "DNS A record target after approved provisioning."
  value       = azurerm_public_ip.relay.ip_address
}

output "ssh_target" {
  description = "Operator SSH target."
  value       = "${var.admin_username}@${azurerm_public_ip.relay.ip_address}"
}

output "backup_account" {
  description = "Set HOOKRELAY_BACKUP_AZURE_ACCOUNT to this account name."
  value       = azurerm_storage_account.backup.name
}

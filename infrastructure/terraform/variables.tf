variable "subscription_id" {
  description = "Azure subscription ID."
  type        = string
}

variable "name" {
  description = "Lowercase project name used as an Azure resource prefix."
  type        = string
  default     = "hookrelay"

  validation {
    condition     = can(regex("^[a-z][a-z0-9-]{2,15}$", var.name))
    error_message = "Use a lowercase name of 3–16 letters, digits or hyphens."
  }
}

variable "region" {
  description = "Azure region. Check VM availability and actual prices."
  type        = string
  default     = "eastus"
}

variable "vm_size" {
  description = "First VM size to price and test."
  type        = string
  default     = "Standard_B2s"
}

variable "admin_username" {
  description = "SSH login name."
  type        = string
  default     = "relayops"
}

variable "ssh_public_key" {
  description = "Operator SSH public key. Never provide a private key to Terraform."
  type        = string
}

variable "ssh_source_cidr" {
  description = "Specific operator IP or VPN egress CIDR permitted to connect to SSH."
  type        = string

  validation {
    condition     = can(cidrhost(var.ssh_source_cidr, 0)) && !contains(["0.0.0.0/0", "::/0"], var.ssh_source_cidr)
    error_message = "Provide a valid narrow CIDR, such as an operator address with /32."
  }
}

variable "backup_storage_name" {
  description = "Globally unique Azure Storage account name."
  type        = string

  validation {
    condition     = can(regex("^[a-z0-9]{3,24}$", var.backup_storage_name))
    error_message = "Use 3–24 lowercase letters or digits."
  }
}

variable "monthly_budget" {
  description = "Monthly resource-group alert threshold in the subscription billing currency."
  type        = number
  default     = 45

  validation {
    condition     = var.monthly_budget > 0
    error_message = "The budget must be greater than zero."
  }
}

variable "budget_start_utc" {
  description = "First day of the current billing month, for example 2026-11-01T00:00:00Z."
  type        = string

  validation {
    condition     = can(formatdate("YYYY-MM-DD", var.budget_start_utc)) && can(regex("-01T00:00:00Z$", var.budget_start_utc))
    error_message = "Provide the first day of the current month at 00:00 UTC."
  }
}

variable "budget_notify_emails" {
  description = "Email addresses for cost threshold notifications."
  type        = set(string)

  validation {
    condition     = length(var.budget_notify_emails) > 0
    error_message = "Include at least one budget notification address."
  }
}

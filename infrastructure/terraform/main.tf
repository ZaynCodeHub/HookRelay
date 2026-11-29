locals {
  tags = {
    workload = "hookrelay"
    managed  = "terraform"
  }
}

resource "azurerm_resource_group" "relay" {
  name     = "rg-${var.name}"
  location = var.region
  tags     = local.tags
}

resource "azurerm_virtual_network" "relay" {
  name                = "vnet-${var.name}"
  resource_group_name = azurerm_resource_group.relay.name
  location            = azurerm_resource_group.relay.location
  address_space       = ["10.71.0.0/16"]
  tags                = local.tags
}

resource "azurerm_subnet" "relay" {
  name                 = "app"
  resource_group_name  = azurerm_resource_group.relay.name
  virtual_network_name = azurerm_virtual_network.relay.name
  address_prefixes     = ["10.71.0.0/24"]
}

resource "azurerm_network_security_group" "relay" {
  name                = "nsg-${var.name}"
  resource_group_name = azurerm_resource_group.relay.name
  location            = azurerm_resource_group.relay.location
  tags                = local.tags

  security_rule {
    name                       = "Web"
    priority                   = 100
    direction                  = "Inbound"
    access                     = "Allow"
    protocol                   = "Tcp"
    source_address_prefix      = "Internet"
    source_port_range          = "*"
    destination_address_prefix = "*"
    destination_port_ranges    = ["80", "443"]
  }

  security_rule {
    name                       = "OperatorSsh"
    priority                   = 110
    direction                  = "Inbound"
    access                     = "Allow"
    protocol                   = "Tcp"
    source_address_prefix      = var.ssh_source_cidr
    source_port_range          = "*"
    destination_address_prefix = "*"
    destination_port_range     = "22"
  }
}

resource "azurerm_subnet_network_security_group_association" "relay" {
  subnet_id                 = azurerm_subnet.relay.id
  network_security_group_id = azurerm_network_security_group.relay.id
}

resource "azurerm_public_ip" "relay" {
  name                = "pip-${var.name}"
  resource_group_name = azurerm_resource_group.relay.name
  location            = azurerm_resource_group.relay.location
  allocation_method   = "Static"
  sku                 = "Standard"
  tags                = local.tags
}

resource "azurerm_network_interface" "relay" {
  name                = "nic-${var.name}"
  resource_group_name = azurerm_resource_group.relay.name
  location            = azurerm_resource_group.relay.location
  tags                = local.tags

  ip_configuration {
    name                          = "web"
    subnet_id                     = azurerm_subnet.relay.id
    private_ip_address_allocation = "Dynamic"
    public_ip_address_id          = azurerm_public_ip.relay.id
  }
}

resource "azurerm_linux_virtual_machine" "relay" {
  name                            = "vm-${var.name}"
  resource_group_name             = azurerm_resource_group.relay.name
  location                        = azurerm_resource_group.relay.location
  size                            = var.vm_size
  admin_username                  = var.admin_username
  disable_password_authentication = true
  network_interface_ids           = [azurerm_network_interface.relay.id]
  custom_data                     = filebase64("${path.module}/cloud-init.yaml")
  tags                            = local.tags

  identity {
    type = "SystemAssigned"
  }

  admin_ssh_key {
    username   = var.admin_username
    public_key = var.ssh_public_key
  }

  os_disk {
    caching              = "ReadWrite"
    storage_account_type = "StandardSSD_LRS"
    disk_size_gb         = 30
  }

  source_image_reference {
    publisher = "Canonical"
    offer     = "ubuntu-24_04-lts"
    sku       = "server"
    version   = "latest"
  }

  depends_on = [azurerm_subnet_network_security_group_association.relay]
}

resource "azurerm_managed_disk" "data" {
  name                 = "disk-${var.name}-data"
  resource_group_name  = azurerm_resource_group.relay.name
  location             = azurerm_resource_group.relay.location
  storage_account_type = "StandardSSD_LRS"
  create_option        = "Empty"
  disk_size_gb         = 32
  tags                 = local.tags

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_virtual_machine_data_disk_attachment" "data" {
  managed_disk_id    = azurerm_managed_disk.data.id
  virtual_machine_id = azurerm_linux_virtual_machine.relay.id
  lun                = 0
  caching            = "None"
}

resource "azurerm_storage_account" "backup" {
  name                            = var.backup_storage_name
  resource_group_name             = azurerm_resource_group.relay.name
  location                        = azurerm_resource_group.relay.location
  account_tier                    = "Standard"
  account_replication_type        = "LRS"
  account_kind                    = "StorageV2"
  https_traffic_only_enabled      = true
  min_tls_version                 = "TLS1_2"
  allow_nested_items_to_be_public = false
  shared_access_key_enabled       = false
  tags                            = local.tags

  blob_properties {
    delete_retention_policy {
      days = 14
    }
  }
}

resource "azurerm_storage_container" "backup" {
  name                  = "backups"
  storage_account_id    = azurerm_storage_account.backup.id
  container_access_type = "private"
}

resource "azurerm_role_assignment" "backup_writer" {
  scope                = azurerm_storage_container.backup.id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = azurerm_linux_virtual_machine.relay.identity[0].principal_id
}

resource "azurerm_storage_management_policy" "backup" {
  storage_account_id = azurerm_storage_account.backup.id

  rule {
    name    = "expire-old-archives"
    enabled = true
    filters {
      prefix_match = ["backups/hookrelay-"]
      blob_types   = ["blockBlob"]
    }
    actions {
      base_blob {
        delete_after_days_since_modification_greater_than = 35
      }
    }
  }
}

resource "azurerm_consumption_budget_resource_group" "relay" {
  name              = "budget-${var.name}"
  resource_group_id = azurerm_resource_group.relay.id
  amount            = var.monthly_budget
  time_grain        = "Monthly"

  time_period {
    start_date = var.budget_start_utc
  }

  dynamic "notification" {
    for_each = toset([70, 90, 100])
    content {
      enabled        = true
      threshold      = notification.value
      operator       = "GreaterThanOrEqualTo"
      threshold_type = "Actual"
      contact_emails = tolist(var.budget_notify_emails)
    }
  }
}

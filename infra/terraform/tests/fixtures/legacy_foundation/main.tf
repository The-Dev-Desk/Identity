terraform {
  required_providers {
    azurerm = {
      source  = "hashicorp/azurerm"
      version = "~> 4.0"
    }
  }
}

resource "azurerm_log_analytics_workspace" "main" {
  name                            = "exampledev1234-logs"
  location                        = "westus3"
  resource_group_name             = "example-rg"
  sku                             = "PerGB2018"
  retention_in_days               = 30
  local_authentication_enabled    = false
  allow_resource_only_permissions = true
}

resource "azurerm_key_vault" "main" {
  name                          = "exampledev1234-vault"
  location                      = "westus3"
  resource_group_name           = "example-rg"
  tenant_id                     = "00000000-0000-0000-0000-000000000000"
  sku_name                      = "standard"
  rbac_authorization_enabled    = true
  purge_protection_enabled      = true
  soft_delete_retention_days    = 90
  public_network_access_enabled = true

  network_acls {
    bypass                     = "None"
    default_action             = "Deny"
    ip_rules                   = []
    virtual_network_subnet_ids = ["/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/virtualNetworks/example/subnets/apps"]
  }
}

resource "azurerm_mssql_server" "database" {
  name                          = "exampledev1234-sql"
  resource_group_name           = "example-rg"
  location                      = "westus3"
  version                       = "12.0"
  minimum_tls_version           = "1.2"
  public_network_access_enabled = true

  azuread_administrator {
    login_username              = "example-admin"
    object_id                   = "00000000-0000-0000-0000-000000000001"
    tenant_id                   = "00000000-0000-0000-0000-000000000000"
    azuread_authentication_only = true
  }
}

output "workspace_id" {
  value = azurerm_log_analytics_workspace.main.id
}

output "vault_id" {
  value = azurerm_key_vault.main.id
}

output "sql_id" {
  value = azurerm_mssql_server.database.id
}

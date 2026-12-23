mock_provider "azurerm" {
  mock_data "azurerm_client_config" {
    defaults = {
      tenant_id = "00000000-0000-0000-0000-000000000000"
    }
  }
  mock_resource "azurerm_log_analytics_workspace" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example-rg/providers/Microsoft.OperationalInsights/workspaces/exampledev1234-logs"
    }
  }
  mock_resource "azurerm_key_vault" {
    defaults = {
      id        = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example-rg/providers/Microsoft.KeyVault/vaults/exampledev1234-vault"
      vault_uri = "https://exampledev1234-vault.vault.azure.net/"
    }
  }
  mock_resource "azurerm_mssql_server" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example-rg/providers/Microsoft.Sql/servers/exampledev1234-sql"
    }
  }
}
mock_provider "azapi" {}

variables {
  environment              = "development"
  subscription_id          = "00000000-0000-0000-0000-000000000000"
  database_name            = "Identity"
  location                 = "westus3"
  resource_group_name      = "example-rg"
  company_prefix           = "example"
  unique_suffix            = "1234"
  container_apps_subnet_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/virtualNetworks/example/subnets/apps"
  database_admin_name      = "example-admin"
  database_admin_object_id = "00000000-0000-0000-0000-000000000001"
}

run "legacy_foundation" {
  command   = apply
  state_key = "foundation-migration"

  module {
    source = "./tests/fixtures/legacy_foundation"
  }
}

run "default_preserves_legacy_foundation" {
  command   = plan
  state_key = "foundation-migration"

  assert {
    condition = (
      azurerm_log_analytics_workspace.main[0].id == run.legacy_foundation.workspace_id &&
      azurerm_key_vault.main[0].id == run.legacy_foundation.vault_id &&
      azurerm_mssql_server.database[0].id == run.legacy_foundation.sql_id
    )
    error_message = "The existing foundation must move to indexed state addresses without replacing resources."
  }
}

mock_provider "azurerm" {
  mock_data "azurerm_client_config" {
    defaults = {
      tenant_id = "00000000-0000-0000-0000-000000000000"
    }
  }
  mock_resource "azurerm_log_analytics_workspace" {
    override_during = plan
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.OperationalInsights/workspaces/example"
    }
  }
  mock_resource "azurerm_container_app_environment" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example-rg/providers/Microsoft.App/managedEnvironments/exampledev1234-environment"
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

run "legacy_environment" {
  command   = apply
  state_key = "environment-migration"

  module {
    source = "./tests/fixtures/legacy_environment"
  }
}

run "default_preserves_legacy_environment" {
  command   = plan
  state_key = "environment-migration"

  assert {
    condition = (
      azurerm_container_app_environment.main[0].id == run.legacy_environment.environment_id &&
      azurerm_monitor_diagnostic_setting.environment[0].id == run.legacy_environment.diagnostic_id
    )
    error_message = "The default configuration must move existing environment and diagnostic state without replacing either resource."
  }
}

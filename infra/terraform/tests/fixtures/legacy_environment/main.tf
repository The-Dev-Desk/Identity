terraform {
  required_providers {
    azurerm = {
      source  = "hashicorp/azurerm"
      version = "~> 4.0"
    }
  }
}

resource "azurerm_container_app_environment" "main" {
  name                           = "exampledev1234-environment"
  location                       = "westus3"
  resource_group_name            = "example-rg"
  infrastructure_subnet_id       = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/virtualNetworks/example/subnets/apps"
  internal_load_balancer_enabled = false
  public_network_access          = "Enabled"
  logs_destination               = "azure-monitor"

  workload_profile {
    name                  = "Consumption"
    workload_profile_type = "Consumption"
  }
}

resource "azurerm_monitor_diagnostic_setting" "environment" {
  name                           = "container-apps-logs"
  target_resource_id             = azurerm_container_app_environment.main.id
  log_analytics_workspace_id     = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.OperationalInsights/workspaces/example"
  log_analytics_destination_type = "Dedicated"

  enabled_log {
    category = "ContainerAppConsoleLogs"
  }
  enabled_log {
    category = "ContainerAppSystemLogs"
  }
}

output "environment_id" {
  value = azurerm_container_app_environment.main.id
}

output "diagnostic_id" {
  value = azurerm_monitor_diagnostic_setting.environment.id
}

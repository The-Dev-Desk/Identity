data "azurerm_client_config" "current" {}

locals {
  short_environment = local.development ? "dev" : "prod"
  resource_prefix   = "${var.company_prefix}${local.short_environment}${var.unique_suffix}"
  names = merge({
    workspace        = "${local.resource_prefix}-logs"
    insights         = "${local.resource_prefix}-insights"
    vault            = "${local.resource_prefix}-vault"
    database         = "${local.resource_prefix}-sql"
    environment      = "${local.resource_prefix}-environment"
    registry         = "${local.resource_prefix}registry"
    image_storage    = "st${local.resource_prefix}img"
    api              = "${local.resource_prefix}-api"
    web              = "${local.resource_prefix}-web"
    worker           = "${local.resource_prefix}-worker"
    provider         = "${local.resource_prefix}-provider"
    migration        = "${local.resource_prefix}-migration"
    api_app          = "${local.resource_prefix}-api-app"
    web_app          = "${local.resource_prefix}-web-app"
    worker_app       = "${local.resource_prefix}-worker-app"
    migration_job    = "${local.resource_prefix}-migrate"
    sql_network_rule = "container-apps"
  }, var.resource_names)
  container_apps_environment_id = var.external_container_apps_environment_id == null ? azurerm_container_app_environment.main[0].id : var.external_container_apps_environment_id
  workload_resource_group_name  = var.workload_resource_group_name == null ? var.resource_group_name : var.workload_resource_group_name
  external_foundation           = var.external_development_foundation != null
  log_workspace_id              = local.external_foundation ? var.external_development_foundation.workspace_id : azurerm_log_analytics_workspace.main[0].id
  key_vault_id                  = local.external_foundation ? data.azurerm_key_vault.external[0].id : azurerm_key_vault.main[0].id
  key_vault_uri                 = local.external_foundation ? data.azurerm_key_vault.external[0].vault_uri : azurerm_key_vault.main[0].vault_uri
  sql_server_id                 = local.external_foundation ? data.azurerm_mssql_server.external[0].id : azurerm_mssql_server.database[0].id
  sql_server_fqdn               = local.external_foundation ? data.azurerm_mssql_server.external[0].fully_qualified_domain_name : azurerm_mssql_server.database[0].fully_qualified_domain_name
}

data "azurerm_key_vault" "external" {
  count               = local.external_foundation ? 1 : 0
  name                = split("/", var.external_development_foundation.key_vault_id)[8]
  resource_group_name = split("/", var.external_development_foundation.key_vault_id)[4]
}

data "azurerm_mssql_server" "external" {
  count               = local.external_foundation ? 1 : 0
  name                = split("/", var.external_development_foundation.sql_server_id)[8]
  resource_group_name = split("/", var.external_development_foundation.sql_server_id)[4]
}

resource "azurerm_log_analytics_workspace" "main" {
  count                           = local.external_foundation ? 0 : 1
  name                            = local.names.workspace
  location                        = var.location
  resource_group_name             = var.resource_group_name
  sku                             = "PerGB2018"
  retention_in_days               = local.development ? 30 : 90
  local_authentication_enabled    = false
  allow_resource_only_permissions = true

  lifecycle {
    prevent_destroy = true
  }
}

moved {
  from = azurerm_log_analytics_workspace.main
  to   = azurerm_log_analytics_workspace.main[0]
}

resource "azurerm_application_insights" "main" {
  name                         = local.names.insights
  location                     = var.location
  resource_group_name          = var.resource_group_name
  workspace_id                 = local.log_workspace_id
  application_type             = "web"
  local_authentication_enabled = false
}

resource "azurerm_user_assigned_identity" "runtime" {
  for_each            = toset(concat(["api", "web", "worker", "provider"], var.omit_development_migration_identity ? [] : ["migration"]))
  name                = local.names[each.key]
  location            = var.location
  resource_group_name = var.resource_group_name

  lifecycle {
    precondition {
      condition = length(toset([
        for name in ["api", "web", "worker", "provider", "migration"] : lower(local.names[name])
      ])) == 5
      error_message = "API, web, worker, provider-log, and migration identities must have distinct names."
    }
  }
}

resource "azurerm_key_vault" "main" {
  count                         = local.external_foundation ? 0 : 1
  name                          = local.names.vault
  location                      = var.location
  resource_group_name           = var.resource_group_name
  tenant_id                     = data.azurerm_client_config.current.tenant_id
  sku_name                      = "standard"
  rbac_authorization_enabled    = true
  purge_protection_enabled      = true
  soft_delete_retention_days    = 90
  public_network_access_enabled = local.development

  network_acls {
    bypass                     = "None"
    default_action             = "Deny"
    ip_rules                   = local.development ? var.development_vault_ip_rules : []
    virtual_network_subnet_ids = local.development ? [var.container_apps_subnet_id] : []
  }

  lifecycle {
    prevent_destroy = true
  }
}

moved {
  from = azurerm_key_vault.main
  to   = azurerm_key_vault.main[0]
}

resource "azurerm_mssql_server" "database" {
  count                         = local.external_foundation ? 0 : 1
  name                          = local.names.database
  resource_group_name           = var.resource_group_name
  location                      = var.location
  version                       = "12.0"
  minimum_tls_version           = "1.2"
  public_network_access_enabled = local.development

  azuread_administrator {
    login_username              = var.database_admin_name
    object_id                   = var.database_admin_object_id
    tenant_id                   = data.azurerm_client_config.current.tenant_id
    azuread_authentication_only = true
  }

  lifecycle {
    prevent_destroy = true
  }
}

moved {
  from = azurerm_mssql_server.database
  to   = azurerm_mssql_server.database[0]
}

resource "azurerm_mssql_virtual_network_rule" "development" {
  count     = local.development && (!local.external_foundation || var.manage_external_development_sql_network_rule) ? 1 : 0
  name      = local.names.sql_network_rule
  server_id = local.sql_server_id
  subnet_id = var.container_apps_subnet_id
}

resource "azurerm_container_app_environment" "main" {
  count                          = var.external_container_apps_environment_id == null ? 1 : 0
  name                           = local.names.environment
  location                       = var.location
  resource_group_name            = var.resource_group_name
  infrastructure_subnet_id       = var.container_apps_subnet_id
  internal_load_balancer_enabled = false
  public_network_access          = "Enabled"
  logs_destination               = "azure-monitor"

  workload_profile {
    name                  = "Consumption"
    workload_profile_type = "Consumption"
  }
}

moved {
  from = azurerm_container_app_environment.main
  to   = azurerm_container_app_environment.main[0]
}

resource "azurerm_monitor_diagnostic_setting" "environment" {
  count                          = var.external_container_apps_environment_id == null ? 1 : 0
  name                           = "container-apps-logs"
  target_resource_id             = azurerm_container_app_environment.main[0].id
  log_analytics_workspace_id     = local.log_workspace_id
  log_analytics_destination_type = "Dedicated"

  enabled_log {
    category = "ContainerAppConsoleLogs"
  }
  enabled_log {
    category = "ContainerAppSystemLogs"
  }
}

moved {
  from = azurerm_monitor_diagnostic_setting.environment
  to   = azurerm_monitor_diagnostic_setting.environment[0]
}

resource "azurerm_container_registry" "production" {
  count                         = local.development ? 0 : 1
  name                          = local.names.registry
  location                      = var.location
  resource_group_name           = var.resource_group_name
  sku                           = "Premium"
  admin_enabled                 = false
  public_network_access_enabled = false
  network_rule_bypass_option    = "None"
}

locals {
  private_endpoints = local.development ? {} : merge(
    {
      sql      = { id = local.sql_server_id, group = "sqlServer" }
      vault    = { id = local.key_vault_id, group = "vault" }
      registry = { id = azurerm_container_registry.production[0].id, group = "registry" }
    },
    var.image_storage_enabled ? {
      blob = { id = azurerm_storage_account.images[0].id, group = "blob" }
    } : {}
  )
}

resource "azurerm_private_endpoint" "production" {
  for_each            = local.private_endpoints
  name                = "${local.resource_prefix}-${each.key}-private"
  location            = var.location
  resource_group_name = var.resource_group_name
  subnet_id           = var.private_endpoint_subnet_id

  private_service_connection {
    name                           = each.key
    private_connection_resource_id = each.value.id
    subresource_names              = [each.value.group]
    is_manual_connection           = false
  }

  private_dns_zone_group {
    name                 = "default"
    private_dns_zone_ids = [lookup(var.private_dns_zone_ids, each.key, "")]
  }

  lifecycle {
    precondition {
      condition     = var.private_endpoint_subnet_id != null && length(setsubtract(toset(concat(["sql", "vault", "registry"], var.image_storage_enabled ? ["blob"] : [])), toset(keys(var.private_dns_zone_ids)))) == 0
      error_message = "Production requires a private endpoint subnet and linked private DNS zones for each enabled service."
    }
  }
}

resource "azurerm_role_assignment" "registry_pull" {
  for_each             = local.development ? {} : { for key, identity in azurerm_user_assigned_identity.runtime : key => identity if contains(["api", "web", "worker", "migration"], key) }
  scope                = azurerm_container_registry.production[0].id
  role_definition_name = "AcrPull"
  principal_id         = each.value.principal_id
}

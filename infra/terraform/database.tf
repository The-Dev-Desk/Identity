locals {
  development                 = var.environment == "development"
  database_server_resource_id = local.external_foundation ? var.external_development_foundation.sql_server_id : "/subscriptions/${var.subscription_id}/resourceGroups/${var.resource_group_name}/providers/Microsoft.Sql/servers/${local.names.database}"
  database_resource_id        = "${local.database_server_resource_id}/databases/${var.database_name}"
  adopted_database_keys       = var.adopt_existing_development_database ? toset(["existing"]) : toset([])
}

resource "azapi_resource" "database" {
  count     = var.adopt_existing_development_database ? 0 : 1
  type      = "Microsoft.Sql/servers/databases@2025-01-01"
  parent_id = local.sql_server_id
  name      = var.database_name
  location  = var.location

  # The Azure schema describes minCapacity as an integer, but Azure accepts
  # fractional vCores such as 0.5 for serverless databases.
  schema_validation_enabled = false
  body = {
    sku = {
      # Azure returns the serverless SKU family without the vCore suffix.
      name     = local.development ? "GP_S_Gen5" : "GP_Gen5_2"
      tier     = "GeneralPurpose"
      family   = "Gen5"
      capacity = 2
    }
    properties = merge(
      { requestedBackupStorageRedundancy = local.development ? "Local" : "Geo" },
      local.development ? { useFreeLimit = true } : {},
      local.development ? { freeLimitExhaustionBehavior = "AutoPause" } : {},
      local.development ? {
        autoPauseDelay = 60
        minCapacity    = 0.5
        maxSizeBytes   = 34359738368
      } : {}
    )
  }

  lifecycle {
    prevent_destroy = true
  }
}

moved {
  from = azapi_resource.database
  to   = azapi_resource.database[0]
}

data "azapi_resource" "database_to_adopt" {
  for_each         = local.adopted_database_keys
  type             = "Microsoft.Sql/servers/databases@2025-01-01"
  resource_id      = local.database_resource_id
  ignore_not_found = true
}

resource "azapi_resource" "adopted_database" {
  for_each                  = local.adopted_database_keys
  type                      = "Microsoft.Sql/servers/databases@2025-01-01"
  parent_id                 = local.database_server_resource_id
  name                      = var.database_name
  location                  = var.location
  schema_validation_enabled = false

  lifecycle {
    prevent_destroy = true
    ignore_changes  = all

    precondition {
      condition     = data.azapi_resource.database_to_adopt[each.key].exists
      error_message = "Database adoption requires an existing database; Terraform must not create one."
    }

    postcondition {
      condition     = lower(self.id) == lower(local.database_resource_id)
      error_message = "The adopted database ID differs from the configured Identity database."
    }
  }
}

import {
  for_each = local.adopted_database_keys
  to       = azapi_resource.adopted_database[each.key]
  id       = local.database_resource_id
}

resource "azurerm_role_assignment" "migration_secret" {
  count                = local.deploy_apps && var.migration != null ? 1 : 0
  scope                = "${azurerm_key_vault.main.id}/secrets/${var.migration.connection_secret_name}"
  role_definition_name = "Key Vault Secrets User"
  principal_id         = azurerm_user_assigned_identity.runtime["migration"].principal_id
}

resource "azapi_resource" "migration_job" {
  count     = local.deploy_apps && var.migration != null ? 1 : 0
  type      = "Microsoft.App/jobs@2025-07-01"
  parent_id = "/subscriptions/${var.subscription_id}/resourceGroups/${local.workload_resource_group_name}"
  name      = local.names.migration_job
  location  = var.location

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.runtime["migration"].id]
  }

  body = {
    properties = {
      environmentId       = local.container_apps_environment_id
      workloadProfileName = "Consumption"
      configuration = {
        triggerType         = "Manual"
        manualTriggerConfig = { parallelism = 1, replicaCompletionCount = 1 }
        replicaRetryLimit   = 0
        replicaTimeout      = 1800
        identitySettings = [{
          identity  = azurerm_user_assigned_identity.runtime["migration"].id
          lifecycle = "Main"
        }]
        registries = [merge(
          { server = local.registry_server },
          local.development ? {
            username          = var.development_registry.username
            passwordSecretRef = "registry-password"
            } : {
            identity = azurerm_user_assigned_identity.runtime["migration"].id
          }
        )]
        secrets = concat(
          [{
            name        = "migration-connection"
            identity    = azurerm_user_assigned_identity.runtime["migration"].id
            keyVaultUrl = "${azurerm_key_vault.main.vault_uri}secrets/${var.migration.connection_secret_name}/${var.migration.connection_secret_version}"
          }],
          local.development ? [{
            name        = "registry-password"
            identity    = azurerm_user_assigned_identity.runtime["migration"].id
            keyVaultUrl = local.registry_secret_url
          }] : []
        )
      }
      template = {
        containers = [{
          name  = "migrate"
          image = var.app_images.migration
          env = [
            { name = "IDENTITY_MIGRATION_CONNECTION", secretRef = "migration-connection" },
            { name = "IDENTITY_MIGRATION_REQUIRE_VERIFY_FULL", value = "true" }
          ]
          resources = { cpu = 0.5, memory = "1Gi" }
        }]
      }
    }
  }

  lifecycle {
    precondition {
      condition     = !local.development || var.development_registry != null
      error_message = "Development workloads require an external registry and versioned password secret reference."
    }
    precondition {
      condition     = startswith(var.app_images.migration, "${local.registry_server}/")
      error_message = "The migration image must come from the configured registry."
    }
  }

  depends_on = [
    azurerm_private_endpoint.production,
    azurerm_role_assignment.migration_secret,
    azurerm_role_assignment.development_registry_secret,
    azurerm_role_assignment.registry_pull
  ]
}

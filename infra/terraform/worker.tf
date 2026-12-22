locals {
  deliver_invitations = local.deploy_apps && (var.invitation_delivery == null ? false : var.invitation_delivery.delivery_enabled)
  manage_worker       = local.deploy_apps && var.worker != null
  api_encryption_secret_name = var.invitation_delivery != null ? var.invitation_delivery.encryption_secret_name : (
    var.managed_verification == null ? null : var.managed_verification.encryption_secret_name
  )
  worker_active = var.worker == null ? false : (
    local.deliver_invitations || var.worker.maintenance_enabled ||
    var.worker.monitoring_enabled || var.worker.provider_logs != null
  )
  worker_secret_names = merge(
    var.worker == null ? {} : { database = var.worker.database_secret_name },
    local.deliver_invitations ? { sendgrid = var.invitation_delivery.sendgrid_secret_name } : {},
    var.worker == null ? {} : (var.worker.provider_logs == null ? {} : {
      provider-database = var.worker.provider_logs.database_secret_name
      auth0-log         = var.worker.provider_logs.auth0_secret_name
    })
  )
}

resource "azurerm_role_assignment" "invitation_key" {
  for_each = toset(concat(
    local.deploy_apps && local.api_encryption_secret_name != null ? ["api"] : [],
    local.deliver_invitations ? ["worker"] : []
  ))
  scope                = "${azurerm_key_vault.main.id}/secrets/${local.api_encryption_secret_name}"
  role_definition_name = "Key Vault Secrets User"
  principal_id         = azurerm_user_assigned_identity.runtime[each.key].principal_id
}

resource "azurerm_role_assignment" "worker_secrets" {
  for_each             = local.manage_worker ? local.worker_secret_names : {}
  scope                = "${azurerm_key_vault.main.id}/secrets/${each.value}"
  role_definition_name = "Key Vault Secrets User"
  principal_id         = azurerm_user_assigned_identity.runtime["worker"].principal_id
}

resource "azurerm_container_app" "worker" {
  count                        = local.manage_worker ? 1 : 0
  name                         = local.names.worker_app
  resource_group_name          = local.workload_resource_group_name
  container_app_environment_id = local.container_apps_environment_id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"

  identity {
    type = "UserAssigned"
    identity_ids = concat(
      [azurerm_user_assigned_identity.runtime["worker"].id],
      var.worker.provider_logs == null ? [] : [azurerm_user_assigned_identity.runtime["provider"].id]
    )
  }
  registry {
    server               = local.registry_server
    identity             = local.development ? null : azurerm_user_assigned_identity.runtime["worker"].id
    username             = local.development && var.development_registry != null ? var.development_registry.username : null
    password_secret_name = local.development ? "registry-password" : null
  }
  dynamic "secret" {
    for_each = local.development && var.development_registry != null ? [1] : []
    content {
      name                = "registry-password"
      identity            = azurerm_user_assigned_identity.runtime["worker"].id
      key_vault_secret_id = local.registry_secret_url
    }
  }
  dynamic "secret" {
    for_each = merge(
      { database = "${azurerm_key_vault.main.vault_uri}secrets/${var.worker.database_secret_name}/${var.worker.database_secret_version}" },
      local.deliver_invitations ? {
        sendgrid = "${azurerm_key_vault.main.vault_uri}secrets/${var.invitation_delivery.sendgrid_secret_name}/${var.invitation_delivery.sendgrid_secret_version}"
      } : {},
      var.worker.provider_logs == null ? {} : {
        provider-database = "${azurerm_key_vault.main.vault_uri}secrets/${var.worker.provider_logs.database_secret_name}/${var.worker.provider_logs.database_secret_version}"
        auth0-log         = "${azurerm_key_vault.main.vault_uri}secrets/${var.worker.provider_logs.auth0_secret_name}/${var.worker.provider_logs.auth0_secret_version}"
      }
    )
    content {
      name                = secret.key
      identity            = azurerm_user_assigned_identity.runtime["worker"].id
      key_vault_secret_id = secret.value
    }
  }
  template {
    min_replicas = local.worker_active ? 1 : 0
    max_replicas = 1
    container {
      name   = "worker"
      image  = var.app_images.worker
      cpu    = local.development && !local.worker_active ? 0.25 : 0.5
      memory = local.development && !local.worker_active ? "0.5Gi" : "1Gi"
      dynamic "env" {
        for_each = merge(
          {
            Worker__InvitationDeliveryEnabled  = tostring(local.deliver_invitations)
            Worker__MaintenanceEnabled         = tostring(var.worker.maintenance_enabled)
            Worker__MonitoringEnabled          = tostring(var.worker.monitoring_enabled)
            Worker__ProviderLogsEnabled        = tostring(var.worker.provider_logs != null)
            Worker__MonitorProviderCheckpoints = tostring(var.worker.provider_logs != null && var.worker.monitoring_enabled)
          },
          local.deliver_invitations ? {
            Worker__KeyVaultUri                     = azurerm_key_vault.main.vault_uri
            Worker__KeyVaultManagedIdentityClientId = azurerm_user_assigned_identity.runtime["worker"].client_id
            Worker__InvitationKeySecretName         = var.invitation_delivery.encryption_secret_name
            Worker__AcceptanceUri                   = var.invitation_delivery.acceptance_uri
            Worker__SendGridSenderEmail             = var.invitation_delivery.sender_email
            Worker__SendGridTemplateId              = var.invitation_delivery.sendgrid_template_id
          } : {},
          var.worker.provider_logs == null ? {} : {
            Worker__Auth0Issuer       = var.worker.provider_logs.issuer
            Worker__Auth0ClientId     = var.worker.provider_logs.client_id
            Worker__Auth0InitialLogId = var.worker.provider_logs.initial_log_id
          },
          var.worker.provider_logs == null ? {} : (var.worker.provider_logs.management_issuer == null ? {} : {
            Worker__Auth0ManagementIssuer = var.worker.provider_logs.management_issuer
          }),
          var.deletion_evidence_enabled ? {
            DeletionEvidence__Enabled                        = "true"
            DeletionEvidence__ServiceUri                     = "https://${azurerm_storage_account.images[0].name}.blob.core.windows.net/"
            DeletionEvidence__ContainerName                  = "deletion-evidence"
            DeletionEvidence__ControlContainerName           = "deletion-control"
            DeletionEvidence__ProviderResponsesContainerName = "deletion-provider-responses"
            DeletionEvidence__ManagedIdentityClientId        = azurerm_user_assigned_identity.runtime["worker"].client_id
            DeletionEvidence__MinimumRetentionDays           = tostring(var.deletion_evidence_retention_days)
          } : {}
        )
        content {
          name  = env.key
          value = env.value
        }
      }
      env {
        name        = "ConnectionStrings__Identity"
        secret_name = "database"
      }
      dynamic "env" {
        for_each = local.deliver_invitations ? [1] : []
        content {
          name        = "Worker__SendGridApiKey"
          secret_name = "sendgrid"
        }
      }
      dynamic "env" {
        for_each = var.worker.provider_logs == null ? {} : {
          ConnectionStrings__IdentityProviderLogs = "provider-database"
          Worker__Auth0ClientSecret               = "auth0-log"
        }
        content {
          name        = env.key
          secret_name = env.value
        }
      }
    }
  }
  lifecycle {
    precondition {
      condition     = startswith(var.app_images.worker, "${local.registry_server}/")
      error_message = "The worker image must come from the configured registry."
    }
  }
  depends_on = [
    azurerm_private_endpoint.production,
    azurerm_role_assignment.development_registry_secret,
    azurerm_role_assignment.worker_secrets,
    azurerm_role_assignment.invitation_key,
    azurerm_role_assignment.registry_pull
  ]
}

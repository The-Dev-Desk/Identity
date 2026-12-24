mock_provider "azurerm" {
  mock_data "azurerm_client_config" {
    defaults = {
      tenant_id = "00000000-0000-0000-0000-000000000000"
    }
  }
  mock_data "azurerm_key_vault" {
    defaults = {
      id        = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.KeyVault/vaults/example-shared"
      vault_uri = "https://example-shared.vault.azure.net/"
    }
  }
  mock_data "azurerm_mssql_server" {
    defaults = {
      id                          = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.Sql/servers/example-shared"
      fully_qualified_domain_name = "example-shared.database.windows.net"
    }
  }
  mock_resource "azurerm_log_analytics_workspace" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example-rg/providers/Microsoft.OperationalInsights/workspaces/example"
    }
  }
  mock_resource "azurerm_mssql_server" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Sql/servers/example"
    }
  }
  mock_resource "azurerm_user_assigned_identity" {
    override_during = plan
    defaults = {
      id           = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.ManagedIdentity/userAssignedIdentities/example"
      principal_id = "00000000-0000-0000-0000-000000000001"
      client_id    = "00000000-0000-0000-0000-000000000002"
      tenant_id    = "00000000-0000-0000-0000-000000000000"
    }
  }
  mock_resource "azurerm_key_vault" {
    override_during = plan
    defaults = {
      id        = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.KeyVault/vaults/example"
      vault_uri = "https://example.vault.azure.net/"
    }
  }
  mock_resource "azurerm_container_app_environment" {
    override_during = plan
    defaults = {
      id                               = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.App/managedEnvironments/example"
      custom_domain_verification_id    = "example"
      default_domain                   = "example.invalid"
      docker_bridge_cidr               = "10.1.0.0/16"
      platform_reserved_cidr           = "10.2.0.0/16"
      platform_reserved_dns_ip_address = "10.2.0.10"
      static_ip_address                = "192.0.2.1"
    }
  }
  mock_resource "azurerm_container_registry" {
    override_during = plan
    defaults = {
      id           = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.ContainerRegistry/registries/example"
      login_server = "example.azurecr.io"
    }
  }
  mock_resource "azurerm_storage_account" {
    override_during = plan
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Storage/storageAccounts/exampleimages"
    }
  }
  mock_resource "azurerm_storage_container" {
    override_during = plan
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Storage/storageAccounts/exampleimages/blobServices/default/containers/images"
    }
  }
  mock_resource "azurerm_consumption_budget_resource_group" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example-rg/providers/Microsoft.Consumption/budgets/example-prod-monthly-budget"
    }
  }
}
mock_provider "azapi" {
  mock_resource "azapi_resource" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Sql/servers/example/databases/Identity"
    }
  }
  override_data {
    target = data.azapi_resource.database_to_adopt["existing"]
    values = {
      exists = true
    }
  }

  override_resource {
    target = azapi_resource.adopted_database["existing"]
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example-rg/providers/Microsoft.Sql/servers/example/databases/Identity"
      body = {
        sku = {
          name = "example-existing-sku"
        }
      }
    }
  }
}

variables {
  subscription_id            = "00000000-0000-0000-0000-000000000000"
  database_name              = "Identity"
  location                   = "westus3"
  resource_group_name        = "example-rg"
  company_prefix             = "example"
  unique_suffix              = "1234"
  container_apps_subnet_id   = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/virtualNetworks/example/subnets/apps"
  private_endpoint_subnet_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/virtualNetworks/example/subnets/endpoints"
  private_dns_zone_ids = {
    sql      = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/privateDnsZones/privatelink.database.windows.net"
    vault    = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/privateDnsZones/privatelink.vaultcore.azure.net"
    registry = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/privateDnsZones/privatelink.azurecr.io"
  }
  database_admin_name      = "example-admin"
  database_admin_object_id = "00000000-0000-0000-0000-000000000001"
  cost_budget = {
    amount         = 500
    start_date     = format("%s-01T00:00:00Z", formatdate("YYYY-MM", timestamp()))
    contact_emails = ["mvp-alerts@example.invalid"]
  }
}

run "development_database_uses_free_limit" {
  command = plan

  variables {
    environment = "development"
  }

  assert {
    condition = (
      azapi_resource.database[0].body.properties.useFreeLimit == true &&
      azapi_resource.database[0].body.properties.freeLimitExhaustionBehavior == "AutoPause" &&
      azapi_resource.database[0].body.properties.autoPauseDelay == 60 &&
      azapi_resource.database[0].body.properties.minCapacity == 0.5 &&
      azapi_resource.database[0].body.properties.maxSizeBytes == 34359738368 &&
      azapi_resource.database[0].body.properties.requestedBackupStorageRedundancy == "Local" &&
      azapi_resource.database[0].body.sku.name == "GP_S_Gen5" &&
      azapi_resource.database[0].body.sku.capacity == 2
    )
    error_message = "Development must use the free serverless offer and pause rather than bill when its free limit is exhausted."
  }

  assert {
    condition = (
      azurerm_mssql_server.database[0].public_network_access_enabled &&
      azurerm_mssql_server.database[0].azuread_administrator[0].azuread_authentication_only &&
      azurerm_key_vault.main[0].network_acls[0].default_action == "Deny" &&
      contains(azurerm_key_vault.main[0].network_acls[0].virtual_network_subnet_ids, var.container_apps_subnet_id) &&
      azurerm_log_analytics_workspace.main[0].retention_in_days == 30 &&
      length(azurerm_mssql_virtual_network_rule.development) == 1 &&
      length(azurerm_private_endpoint.production) == 0
    )
    error_message = "Development must restrict SQL and vault access to configured networks and require Entra-only SQL authentication."
  }
}

run "external_development_foundation_is_not_owned_by_identity" {
  command = plan

  variables {
    environment = "development"
    external_development_foundation = {
      workspace_id  = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.OperationalInsights/workspaces/example-shared"
      key_vault_id  = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.KeyVault/vaults/example-shared"
      sql_server_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.Sql/servers/example-shared"
    }
  }

  assert {
    condition = (
      length(azurerm_log_analytics_workspace.main) == 0 &&
      length(azurerm_key_vault.main) == 0 &&
      length(azurerm_mssql_server.database) == 0 &&
      azurerm_application_insights.main.workspace_id == var.external_development_foundation.workspace_id &&
      azapi_resource.database[0].parent_id == var.external_development_foundation.sql_server_id &&
      azurerm_mssql_virtual_network_rule.development[0].server_id == var.external_development_foundation.sql_server_id &&
      output.vault_uri == "https://example-shared.vault.azure.net/" &&
      output.database_fqdn == "example-shared.database.windows.net"
    )
    error_message = "The external foundation must be referenced without creating or managing the shared resources."
  }
}

run "external_foundation_can_delegate_sql_network_rule" {
  command = plan

  variables {
    environment = "development"
    external_development_foundation = {
      workspace_id  = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.OperationalInsights/workspaces/example-shared"
      key_vault_id  = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.KeyVault/vaults/example-shared"
      sql_server_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.Sql/servers/example-shared"
    }
    manage_external_development_sql_network_rule = false
  }

  assert {
    condition     = length(azurerm_mssql_virtual_network_rule.development) == 0
    error_message = "A separately owned SQL network rule must not also be managed by Identity."
  }
}

run "external_foundation_is_development_only" {
  command = plan

  variables {
    environment = "production"
    external_development_foundation = {
      workspace_id  = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.OperationalInsights/workspaces/example-shared"
      key_vault_id  = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.KeyVault/vaults/example-shared"
      sql_server_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.Sql/servers/example-shared"
    }
  }

  expect_failures = [var.external_development_foundation]
}

run "external_foundation_adopts_database_on_external_server" {
  command = plan

  variables {
    environment                         = "development"
    adopt_existing_development_database = true
    external_development_foundation = {
      workspace_id  = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.OperationalInsights/workspaces/example-shared"
      key_vault_id  = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.KeyVault/vaults/example-shared"
      sql_server_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.Sql/servers/example-shared"
    }
  }

  override_resource {
    target = azapi_resource.adopted_database["existing"]
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.Sql/servers/example-shared/databases/Identity"
    }
  }

  assert {
    condition = (
      length(azapi_resource.database) == 0 &&
      azapi_resource.adopted_database["existing"].parent_id == var.external_development_foundation.sql_server_id &&
      data.azapi_resource.database_to_adopt["existing"].resource_id == "${var.external_development_foundation.sql_server_id}/databases/Identity"
    )
    error_message = "Database adoption must target the external server and must not create another database."
  }
}

run "external_foundation_rejects_another_subscription" {
  command = plan

  variables {
    environment = "development"
    external_development_foundation = {
      workspace_id  = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.OperationalInsights/workspaces/example-shared"
      key_vault_id  = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.KeyVault/vaults/example-shared"
      sql_server_id = "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/shared/providers/Microsoft.Sql/servers/example-shared"
    }
  }

  expect_failures = [var.external_development_foundation]
}

run "development_database_adoption" {
  command = plan

  variables {
    environment                         = "development"
    adopt_existing_development_database = true
    resource_names                      = { database = "example" }
  }

  override_data {
    target = data.azapi_resource.database_to_adopt["existing"]
    values = {
      exists = true
    }
  }

  override_resource {
    target = azapi_resource.adopted_database["existing"]
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example-rg/providers/Microsoft.Sql/servers/example/databases/Identity"
      body = {
        sku = {
          name = "example-existing-sku"
        }
      }
    }
  }

  assert {
    condition = (
      length(azapi_resource.database) == 0 &&
      azapi_resource.adopted_database["existing"].id == local.database_resource_id &&
      azapi_resource.adopted_database["existing"].body.sku.name == "example-existing-sku"
    )
    error_message = "Adoption must import the intended database without provisioning a new one or changing its settings."
  }
}

run "database_adoption_requires_existing_database" {
  command = plan

  variables {
    environment                         = "development"
    adopt_existing_development_database = true
    resource_names                      = { database = "example" }
  }

  override_data {
    target = data.azapi_resource.database_to_adopt["existing"]
    values = {
      exists = false
    }
  }

  override_resource {
    target = azapi_resource.adopted_database["existing"]
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example-rg/providers/Microsoft.Sql/servers/example/databases/Identity"
    }
  }

  expect_failures = [azapi_resource.adopted_database["existing"]]
}

run "database_adoption_rejects_wrong_resource" {
  command = plan

  variables {
    environment                         = "development"
    adopt_existing_development_database = true
    resource_names                      = { database = "example" }
  }

  override_data {
    target = data.azapi_resource.database_to_adopt["existing"]
    values = {
      exists = true
    }
  }

  override_resource {
    target = azapi_resource.adopted_database["existing"]
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example-rg/providers/Microsoft.Sql/servers/example/databases/Other"
    }
  }

  expect_failures = [azapi_resource.adopted_database["existing"]]
}

run "database_adoption_rejects_production" {
  command = plan

  variables {
    environment                         = "production"
    adopt_existing_development_database = true
  }

  expect_failures = [var.adopt_existing_development_database]
}

run "image_storage_is_private_and_scoped" {
  command = plan

  variables {
    environment           = "development"
    image_storage_enabled = true
  }

  assert {
    condition = (
      azurerm_storage_account.images[0].https_traffic_only_enabled &&
      azurerm_storage_account.images[0].min_tls_version == "TLS1_2" &&
      !azurerm_storage_account.images[0].allow_nested_items_to_be_public &&
      !azurerm_storage_account.images[0].shared_access_key_enabled &&
      azurerm_storage_container.images[0].container_access_type == "private" &&
      azurerm_role_assignment.image_storage_api[0].scope == azurerm_storage_container.images[0].id &&
      azurerm_role_assignment.image_storage_api[0].role_definition_name == "Storage Blob Data Contributor"
    )
    error_message = "Image storage must require TLS and Entra authentication, disallow public blobs, and scope the API role to its container."
  }

  assert {
    condition = (
      !azurerm_storage_account.images[0].blob_properties[0].versioning_enabled &&
      !azurerm_storage_account.images[0].blob_properties[0].change_feed_enabled &&
      length(azurerm_storage_account.images[0].blob_properties[0].restore_policy) == 0
    )
    error_message = "Blob point-in-time restore must remain opt-in."
  }
}

run "image_blob_recovery_is_opt_in" {
  command = plan

  variables {
    environment                              = "development"
    image_storage_enabled                    = true
    image_blob_point_in_time_restore_enabled = true
  }

  assert {
    condition = (
      azurerm_storage_account.images[0].account_kind == "StorageV2" &&
      azurerm_storage_account.images[0].account_tier == "Standard" &&
      azurerm_storage_account.images[0].blob_properties[0].versioning_enabled &&
      azurerm_storage_account.images[0].blob_properties[0].change_feed_enabled &&
      azurerm_storage_account.images[0].blob_properties[0].change_feed_retention_in_days == 7 &&
      azurerm_storage_account.images[0].blob_properties[0].delete_retention_policy[0].days == 7 &&
      azurerm_storage_account.images[0].blob_properties[0].container_delete_retention_policy[0].days == 7 &&
      azurerm_storage_account.images[0].blob_properties[0].restore_policy[0].days == 6
    )
    error_message = "Blob recovery requires versioning, change feed, and compatible soft-delete and restore retention."
  }
}

run "image_blob_recovery_requires_storage" {
  command = plan

  variables {
    environment                              = "development"
    image_blob_point_in_time_restore_enabled = true
  }

  expect_failures = [var.image_blob_point_in_time_restore_enabled]
}

run "deletion_evidence_is_disabled_by_default" {
  command = plan

  variables {
    environment = "production"
  }

  assert {
    condition = (
      length(azurerm_storage_container.deletion_evidence) == 0 &&
      length(azurerm_storage_container_immutability_policy.deletion_evidence) == 0 &&
      length(azurerm_storage_container.deletion_control) == 0 &&
      length(azurerm_storage_container_immutability_policy.deletion_control) == 0 &&
      length(azurerm_storage_container.deletion_provider_responses) == 0 &&
      length(azurerm_storage_container_immutability_policy.deletion_provider_responses) == 0 &&
      length(azurerm_role_assignment.deletion_evidence_api) == 0 &&
      length(azurerm_role_assignment.deletion_evidence_worker) == 0 &&
      length(azurerm_role_assignment.deletion_evidence_operator) == 0 &&
      length(azurerm_role_assignment.deletion_control_api) == 0 &&
      length(azurerm_role_assignment.deletion_control_worker) == 0 &&
      length(azurerm_role_assignment.deletion_control_operator) == 0 &&
      length(azurerm_role_assignment.deletion_provider_responses_api) == 0 &&
      length(azurerm_role_assignment.deletion_provider_responses_worker) == 0 &&
      length(azurerm_role_assignment.deletion_provider_responses_operator) == 0 &&
      length(azurerm_monitor_activity_log_alert.evidence_legal_hold) == 0
    )
    error_message = "Deletion evidence must not add storage or permissions unless explicitly enabled."
  }
}

run "deletion_evidence_requires_complete_setup" {
  command = plan

  variables {
    environment                      = "development"
    deletion_evidence_enabled        = true
    image_storage_enabled            = true
    deletion_evidence_retention_days = 365
  }

  expect_failures = [var.deletion_evidence_enabled]
}

run "deletion_evidence_uses_locked_storage_and_operator_access" {
  command = plan

  override_resource {
    target          = azurerm_storage_container.deletion_evidence[0]
    override_during = plan
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Storage/storageAccounts/exampleimages/blobServices/default/containers/deletion-evidence"
    }
  }

  override_resource {
    target          = azurerm_storage_container.deletion_control[0]
    override_during = plan
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Storage/storageAccounts/exampleimages/blobServices/default/containers/deletion-control"
    }
  }

  override_resource {
    target          = azurerm_storage_container.deletion_provider_responses[0]
    override_during = plan
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Storage/storageAccounts/exampleimages/blobServices/default/containers/deletion-provider-responses"
    }
  }

  variables {
    environment                          = "development"
    image_storage_enabled                = true
    deletion_evidence_enabled            = true
    deletion_evidence_retention_days     = 365
    deletion_evidence_operator_object_id = "00000000-0000-0000-0000-000000000099"
    iam = {
      issuer                  = "https://example.auth0.com/"
      audience                = "example-api"
      auth0_client_id         = "example-client"
      mfa_claim_namespace     = "https://example.invalid/claims/"
      allowed_client_ids      = ["example-client"]
      trusted_proxy_network   = "10.0.0.0/8"
      mfa_required            = true
      database_secret_name    = "api-db"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "api-auth"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    worker = {
      database_secret_name    = "worker-db"
      database_secret_version = "33333333333333333333333333333333"
      monitoring_enabled      = true
    }
    operations_alert = {
      action_group_id       = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Insights/actionGroups/example-ops"
      health_window_minutes = 15
      backlog_age_seconds   = 300
      failure_threshold     = 1
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "44444444444444444444444444444444"
    }
    app_images = {
      api       = "ghcr.io/example/api@sha256:${join("", [for _ in range(64) : "a"])}"
      web       = "ghcr.io/example/web@sha256:${join("", [for _ in range(64) : "b"])}"
      worker    = "ghcr.io/example/worker@sha256:${join("", [for _ in range(64) : "c"])}"
      migration = "ghcr.io/example/migration@sha256:${join("", [for _ in range(64) : "d"])}"
    }
  }

  assert {
    condition = (
      azurerm_storage_container.deletion_evidence[0].name == "deletion-evidence" &&
      azurerm_storage_container.deletion_evidence[0].container_access_type == "private" &&
      azurerm_storage_container_immutability_policy.deletion_evidence[0].locked &&
      azurerm_storage_container_immutability_policy.deletion_evidence[0].immutability_period_in_days == 365 &&
      azurerm_storage_container_immutability_policy.deletion_evidence[0].protected_append_writes_enabled &&
      azurerm_storage_container.deletion_control[0].name == "deletion-control" &&
      azurerm_storage_container.deletion_control[0].container_access_type == "private" &&
      azurerm_storage_container.deletion_control[0].id != azurerm_storage_container.deletion_evidence[0].id &&
      azurerm_storage_container_immutability_policy.deletion_control[0].locked &&
      azurerm_storage_container_immutability_policy.deletion_control[0].immutability_period_in_days == 365 &&
      azurerm_storage_container_immutability_policy.deletion_control[0].protected_append_writes_enabled &&
      azurerm_role_assignment.deletion_control_api[0].scope == azurerm_storage_container.deletion_control[0].id &&
      azurerm_role_assignment.deletion_control_api[0].role_definition_name == "Storage Blob Data Reader" &&
      azurerm_role_assignment.deletion_control_worker[0].scope == azurerm_storage_container.deletion_control[0].id &&
      azurerm_role_assignment.deletion_control_worker[0].role_definition_name == "Storage Blob Data Reader" &&
      azurerm_role_assignment.deletion_control_operator[0].scope == azurerm_storage_container.deletion_control[0].id &&
      azurerm_role_assignment.deletion_control_operator[0].role_definition_name == "Storage Blob Data Contributor" &&
      azurerm_role_assignment.deletion_control_operator[0].principal_id == var.deletion_evidence_operator_object_id &&
      azurerm_storage_container.deletion_provider_responses[0].name == "deletion-provider-responses" &&
      azurerm_storage_container.deletion_provider_responses[0].container_access_type == "private" &&
      azurerm_storage_container.deletion_provider_responses[0].id != azurerm_storage_container.deletion_control[0].id &&
      azurerm_storage_container.deletion_provider_responses[0].id != azurerm_storage_container.deletion_evidence[0].id &&
      azurerm_storage_container_immutability_policy.deletion_provider_responses[0].locked &&
      azurerm_storage_container_immutability_policy.deletion_provider_responses[0].immutability_period_in_days == 365 &&
      azurerm_storage_container_immutability_policy.deletion_provider_responses[0].protected_append_writes_enabled &&
      azurerm_role_assignment.deletion_provider_responses_api[0].scope == azurerm_storage_container.deletion_provider_responses[0].id &&
      azurerm_role_assignment.deletion_provider_responses_api[0].role_definition_name == "Storage Blob Data Reader" &&
      azurerm_role_assignment.deletion_provider_responses_worker[0].scope == azurerm_storage_container.deletion_provider_responses[0].id &&
      azurerm_role_assignment.deletion_provider_responses_worker[0].role_definition_name == "Storage Blob Data Contributor" &&
      azurerm_role_assignment.deletion_provider_responses_operator[0].scope == azurerm_storage_container.deletion_provider_responses[0].id &&
      azurerm_role_assignment.deletion_provider_responses_operator[0].role_definition_name == "Storage Blob Data Contributor" &&
      azurerm_role_assignment.deletion_provider_responses_operator[0].principal_id == var.deletion_evidence_operator_object_id &&
      length(azurerm_monitor_activity_log_alert.evidence_legal_hold) == 1 &&
      azurerm_monitor_activity_log_alert.evidence_legal_hold[0].enabled &&
      contains(azurerm_monitor_activity_log_alert.evidence_legal_hold[0].scopes, "/subscriptions/${var.subscription_id}/resourceGroups/${var.resource_group_name}") &&
      azurerm_monitor_activity_log_alert.evidence_legal_hold[0].criteria[0].category == "Administrative" &&
      azurerm_monitor_activity_log_alert.evidence_legal_hold[0].criteria[0].operation_name == "Microsoft.Storage/storageAccounts/blobServices/containers/clearLegalHold/action" &&
      azurerm_monitor_activity_log_alert.evidence_legal_hold[0].action[0].action_group_id == var.operations_alert.action_group_id &&
      azurerm_role_assignment.deletion_evidence_api[0].scope == azurerm_storage_container.deletion_evidence[0].id &&
      azurerm_role_assignment.deletion_evidence_worker[0].scope == azurerm_storage_container.deletion_evidence[0].id &&
      azurerm_role_assignment.deletion_evidence_operator[0].scope == azurerm_storage_container.deletion_evidence[0].id &&
      azurerm_role_assignment.deletion_evidence_operator[0].principal_id == var.deletion_evidence_operator_object_id
    )
    error_message = "Deletion evidence must use private, append-protected locked storage with narrowly scoped runtime access."
  }
}

run "deletion_evidence_requires_image_storage" {
  command = plan

  variables {
    environment                      = "production"
    deletion_evidence_enabled        = true
    deletion_evidence_retention_days = 365
  }

  expect_failures = [var.deletion_evidence_enabled]
}

run "deletion_evidence_requires_explicit_retention" {
  command = plan

  variables {
    environment                          = "development"
    image_storage_enabled                = true
    deletion_evidence_enabled            = true
    deletion_evidence_operator_object_id = "00000000-0000-0000-0000-000000000099"
    iam = {
      issuer                  = "https://example.auth0.com/"
      audience                = "example-api"
      auth0_client_id         = "example-client"
      mfa_claim_namespace     = "https://example.invalid/claims/"
      allowed_client_ids      = ["example-client"]
      trusted_proxy_network   = "10.0.0.0/8"
      mfa_required            = true
      database_secret_name    = "api-db"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "api-auth"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    worker = {
      database_secret_name    = "worker-db"
      database_secret_version = "33333333333333333333333333333333"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "44444444444444444444444444444444"
    }
    app_images = {
      api       = "ghcr.io/example/api@sha256:${join("", [for _ in range(64) : "a"])}"
      web       = "ghcr.io/example/web@sha256:${join("", [for _ in range(64) : "b"])}"
      worker    = "ghcr.io/example/worker@sha256:${join("", [for _ in range(64) : "c"])}"
      migration = "ghcr.io/example/migration@sha256:${join("", [for _ in range(64) : "d"])}"
    }
  }

  expect_failures = [var.deletion_evidence_retention_days]
}

run "production_deletion_evidence_rejects_90_day_retention" {
  command = plan

  variables {
    environment                      = "production"
    deletion_evidence_retention_days = 90
  }

  expect_failures = [var.deletion_evidence_retention_days]
}

run "development_deletion_evidence_rejects_119_day_retention" {
  command = plan

  variables {
    environment                      = "development"
    deletion_evidence_retention_days = 119
  }

  expect_failures = [var.deletion_evidence_retention_days]
}

run "production_deletion_evidence_accepts_120_day_retention" {
  command = plan

  variables {
    environment                      = "production"
    deletion_evidence_retention_days = 120
  }
}

run "production_image_storage_requires_blob_dns" {
  command = plan

  variables {
    environment           = "production"
    image_storage_enabled = true
  }

  expect_failures = [azurerm_private_endpoint.production]
}

run "production_image_storage_uses_private_endpoint" {
  command = plan

  variables {
    environment           = "production"
    image_storage_enabled = true
    private_dns_zone_ids = {
      sql      = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/privateDnsZones/privatelink.database.windows.net"
      vault    = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/privateDnsZones/privatelink.vaultcore.azure.net"
      registry = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/privateDnsZones/privatelink.azurecr.io"
      blob     = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/privateDnsZones/privatelink.blob.core.windows.net"
    }
  }

  assert {
    condition = (
      !azurerm_storage_account.images[0].public_network_access_enabled &&
      length(azurerm_private_endpoint.production["blob"].private_service_connection[0].subresource_names) == 1 &&
      contains(azurerm_private_endpoint.production["blob"].private_service_connection[0].subresource_names, "blob") &&
      contains(azurerm_private_endpoint.production["blob"].private_dns_zone_group[0].private_dns_zone_ids, var.private_dns_zone_ids.blob)
    )
    error_message = "Production image storage must use the blob private endpoint and linked private DNS."
  }
}

run "production_database_uses_provisioned_compute" {
  command = plan

  variables {
    environment = "production"
  }

  assert {
    condition = (
      azapi_resource.database[0].body.sku.name == "GP_Gen5_2" &&
      azapi_resource.database[0].body.properties.requestedBackupStorageRedundancy == "Geo" &&
      !can(azapi_resource.database[0].body.properties.useFreeLimit)
    )
    error_message = "Production must use provisioned compute and geo-redundant backups."
  }

  assert {
    condition = (
      !azurerm_mssql_server.database[0].public_network_access_enabled &&
      azurerm_mssql_server.database[0].minimum_tls_version == "1.2" &&
      azurerm_mssql_server.database[0].azuread_administrator[0].azuread_authentication_only &&
      !azurerm_key_vault.main[0].public_network_access_enabled &&
      azurerm_key_vault.main[0].purge_protection_enabled &&
      azurerm_key_vault.main[0].rbac_authorization_enabled &&
      azurerm_key_vault.main[0].network_acls[0].default_action == "Deny" &&
      !azurerm_container_registry.production[0].public_network_access_enabled &&
      !azurerm_container_registry.production[0].admin_enabled &&
      azurerm_container_registry.production[0].sku == "Premium" &&
      azurerm_container_registry.production[0].network_rule_bypass_option == "None" &&
      !azurerm_container_app_environment.main[0].internal_load_balancer_enabled &&
      azurerm_container_app_environment.main[0].public_network_access == "Enabled" &&
      azurerm_container_app_environment.main[0].logs_destination == "azure-monitor" &&
      !azurerm_log_analytics_workspace.main[0].local_authentication_enabled &&
      azurerm_log_analytics_workspace.main[0].retention_in_days == 90 &&
      !azurerm_application_insights.main.local_authentication_enabled &&
      azurerm_monitor_diagnostic_setting.environment[0].log_analytics_destination_type == "Dedicated" &&
      length(azurerm_private_endpoint.production) == 3 &&
      alltrue([for endpoint in azurerm_private_endpoint.production : length(endpoint.private_dns_zone_group[0].private_dns_zone_ids) == 1])
    )
    error_message = "Production SQL, vault, and registry must be private; the Container Apps environment must support the public web ingress."
  }
}

run "production_resource_group_has_monthly_cost_alerts" {
  command = plan

  variables {
    environment = "production"
  }

  assert {
    condition = (
      length(azurerm_consumption_budget_resource_group.monthly) == 1 &&
      azurerm_consumption_budget_resource_group.monthly[0].resource_group_id == "/subscriptions/${var.subscription_id}/resourceGroups/${var.resource_group_name}" &&
      azurerm_consumption_budget_resource_group.monthly[0].amount == var.cost_budget.amount &&
      azurerm_consumption_budget_resource_group.monthly[0].time_grain == "Monthly" &&
      length(azurerm_consumption_budget_resource_group.monthly[0].notification) == 4 &&
      alltrue([
        for notification in azurerm_consumption_budget_resource_group.monthly[0].notification :
        notification.enabled && contains(notification.contact_emails, "mvp-alerts@example.invalid")
      ]) &&
      contains([for notification in azurerm_consumption_budget_resource_group.monthly[0].notification : notification.threshold], 50) &&
      contains([for notification in azurerm_consumption_budget_resource_group.monthly[0].notification : notification.threshold], 80) &&
      contains([for notification in azurerm_consumption_budget_resource_group.monthly[0].notification : notification.threshold], 100) &&
      contains([for notification in azurerm_consumption_budget_resource_group.monthly[0].notification : notification.threshold_type], "Forecasted")
    )
    error_message = "Production must configure a monthly resource-group budget with actual and forecasted cost alerts."
  }
}

run "production_requires_an_explicit_cost_budget" {
  command = plan

  variables {
    environment = "production"
    cost_budget = null
  }

  expect_failures = [var.cost_budget]
}

run "production_rejects_a_nonpositive_budget" {
  command = plan

  variables {
    environment = "production"
    cost_budget = {
      amount         = 0
      start_date     = format("%s-01T00:00:00Z", formatdate("YYYY-MM", timestamp()))
      contact_emails = ["mvp-alerts@example.invalid"]
    }
  }

  expect_failures = [var.cost_budget]
}

run "production_rejects_invalid_budget_alert_emails" {
  command = plan

  variables {
    environment = "production"
    cost_budget = {
      amount         = 500
      start_date     = format("%s-01T00:00:00Z", formatdate("YYYY-MM", timestamp()))
      contact_emails = ["not-an-email"]
    }
  }

  expect_failures = [var.cost_budget]
}

run "production_rejects_nonfirst_day_budget_start" {
  command = plan

  variables {
    environment = "production"
    cost_budget = {
      amount         = 500
      start_date     = format("%s-02T00:00:00Z", formatdate("YYYY-MM", timestamp()))
      contact_emails = ["mvp-alerts@example.invalid"]
    }
  }

  expect_failures = [var.cost_budget]
}

run "development_does_not_create_a_cost_budget" {
  command = plan

  variables {
    environment = "development"
  }

  assert {
    condition     = length(azurerm_consumption_budget_resource_group.monthly) == 0
    error_message = "Development must not create production resource-group budget alerts."
  }
}

run "worker_operations_alerts_cover_health_backlog_and_delivery_failures" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
      monitoring_enabled      = true
    }
    operations_alert = {
      action_group_id       = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Insights/actionGroups/example-ops"
      health_window_minutes = 15
      backlog_age_seconds   = 300
      failure_threshold     = 1
    }
  }

  assert {
    condition = (
      length(azurerm_monitor_scheduled_query_rules_alert_v2.worker_health) == 1 &&
      azurerm_monitor_scheduled_query_rules_alert_v2.worker_health[0].window_duration == "PT15M" &&
      strcontains(azurerm_monitor_scheduled_query_rules_alert_v2.worker_health[0].criteria[0].query, "Queue ") &&
      length(azurerm_monitor_activity_log_alert.evidence_legal_hold) == 0 &&
      length(azurerm_monitor_scheduled_query_rules_alert_v2.worker_backlog) == 1 &&
      strcontains(azurerm_monitor_scheduled_query_rules_alert_v2.worker_backlog[0].criteria[0].query, "OldestDueSeconds >= 300") &&
      length(azurerm_monitor_scheduled_query_rules_alert_v2.worker_failures) == 1 &&
      strcontains(azurerm_monitor_scheduled_query_rules_alert_v2.worker_failures[0].criteria[0].query, "Invitation delivery ended with outcome DeadLettered") &&
      strcontains(azurerm_monitor_scheduled_query_rules_alert_v2.worker_failures[0].criteria[0].query, "Provider log retrieval failed") &&
      alltrue([
        for alert in [
          azurerm_monitor_scheduled_query_rules_alert_v2.worker_health[0],
          azurerm_monitor_scheduled_query_rules_alert_v2.worker_backlog[0],
          azurerm_monitor_scheduled_query_rules_alert_v2.worker_failures[0]
        ] : contains(alert.action[0].action_groups, var.operations_alert.action_group_id)
      ])
    )
    error_message = "Worker health, backlog, delivery, and provider failures must alert through the configured action group and explicit thresholds."
  }
}

run "production_worker_requires_operations_alert_configuration" {
  command = plan

  variables {
    environment = "production"
    app_images = {
      api       = "example.azurecr.io/identity-api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "example.azurecr.io/identity-web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "example.azurecr.io/identity-worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "example.azurecr.io/identity-migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
    }
  }

  expect_failures = [var.operations_alert]
}

run "reject_unknown_environment" {
  command = plan

  variables {
    environment = "staging"
  }

  expect_failures = [var.environment]
}

run "reject_unknown_resource_name_override" {
  command = plan

  variables {
    environment    = "development"
    resource_names = { typo = "example" }
  }

  expect_failures = [var.resource_names]
}

run "reject_shared_workload_identity_names" {
  command = plan

  variables {
    environment = "development"
    resource_names = {
      api    = "shared-identity"
      worker = "SHARED-IDENTITY"
    }
  }

  expect_failures = [azurerm_user_assigned_identity.runtime]
}

run "production_requires_private_dns" {
  command = plan

  variables {
    environment          = "production"
    private_dns_zone_ids = {}
  }

  expect_failures = [azurerm_private_endpoint.production]
}

run "development_workloads_keep_api_private" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }

    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
  }

  assert {
    condition = (
      !azurerm_container_app.api[0].ingress[0].external_enabled &&
      azurerm_container_app.web[0].ingress[0].external_enabled &&
      !azurerm_container_app.web[0].ingress[0].allow_insecure_connections &&
      azurerm_container_app.api[0].template[0].min_replicas == 0 &&
      azurerm_container_app.api[0].template[0].max_replicas == 10 &&
      azurerm_container_app.api[0].resource_group_name == var.resource_group_name &&
      azurerm_container_app.web[0].resource_group_name == var.resource_group_name &&
      azurerm_container_app.web[0].template[0].min_replicas == 0 &&
      azurerm_container_app.web[0].template[0].max_replicas == 10 &&
      azurerm_container_app.web[0].template[0].container[0].cpu == 0.25 &&
      azurerm_container_app.web[0].template[0].container[0].memory == "0.5Gi" &&
      one([for value in azurerm_container_app.web[0].template[0].container[0].env : value.value if value.name == "API_FORWARDED_FOR_HEADER"]) == "\"\"" &&
      !anytrue([for value in azurerm_container_app.web[0].template[0].container[0].env : value.name == "BILLING_PROXY_ENABLED" || value.name == "BILLING_API_UPSTREAM"]) &&
      contains([for value in azurerm_container_app.api[0].template[0].container[0].env : "${value.name}=${value.value}"], "Iam__Enabled=false") &&
      !anytrue([for value in azurerm_container_app.api[0].template[0].container[0].env : value.name == "ASPNETCORE_ENVIRONMENT"]) &&
      length(azurerm_role_assignment.development_registry_secret) == 2
    )
    error_message = "The web app must use HTTPS ingress, the API must remain internal, and IAM must default off."
  }
}

run "development_without_migration_resources" {
  command = plan

  variables {
    environment                         = "development"
    omit_development_migration_identity = true
    app_images = {
      api    = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web    = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
  }

  assert {
    condition = (
      !contains(keys(azurerm_user_assigned_identity.runtime), "migration") &&
      length(azapi_resource.migration_job) == 0 &&
      length(azurerm_role_assignment.migration_secret) == 0 &&
      !contains(keys(azurerm_role_assignment.development_registry_secret), "migration")
    )
    error_message = "The opt-in development configuration must not create migration resources."
  }
}

run "development_migration_without_application_workloads" {
  command = plan

  variables {
    environment                 = "development"
    development_migration_image = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    migration = {
      connection_secret_name    = "migration-database"
      connection_secret_version = "55555555555555555555555555555555"
    }
  }

  assert {
    condition = (
      length(azurerm_container_app.api) == 0 &&
      length(azurerm_container_app.web) == 0 &&
      length(azurerm_container_app.worker) == 0 &&
      keys(azurerm_role_assignment.development_registry_secret) == ["migration"] &&
      length(azurerm_role_assignment.migration_secret) == 1 &&
      azapi_resource.migration_job[0].body.properties.template.containers[0].image == var.development_migration_image &&
      azapi_resource.migration_job[0].body.properties.configuration.triggerType == "Manual" &&
      azapi_resource.migration_job[0].body.properties.configuration.replicaRetryLimit == 0
    )
    error_message = "Standalone development migration must deploy only its manual job and its secret grants."
  }
}

run "standalone_migration_image_rejects_unconfigured_job" {
  command = plan

  variables {
    environment                 = "development"
    development_migration_image = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  }
  expect_failures = [var.migration]
}

run "standalone_migration_image_rejects_production" {
  command = plan

  variables {
    environment                 = "production"
    development_migration_image = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    migration = {
      connection_secret_name    = "migration-database"
      connection_secret_version = "55555555555555555555555555555555"
    }
  }
  expect_failures = [var.development_migration_image]
}

run "standalone_migration_image_rejects_mutable_reference" {
  command = plan

  variables {
    environment                 = "development"
    development_migration_image = "ghcr.io/example/migration:latest"
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    migration = {
      connection_secret_name    = "migration-database"
      connection_secret_version = "55555555555555555555555555555555"
    }
  }
  expect_failures = [var.development_migration_image]
}

run "standalone_migration_image_rejects_application_images" {
  command = plan

  variables {
    environment                 = "development"
    development_migration_image = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    migration = {
      connection_secret_name    = "migration-database"
      connection_secret_version = "55555555555555555555555555555555"
    }
  }
  expect_failures = [var.development_migration_image]
}

run "migration_job_requires_migration_image" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api    = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web    = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    migration = {
      connection_secret_name    = "migration-database"
      connection_secret_version = "55555555555555555555555555555555"
    }
  }
  expect_failures = [var.migration]
}

run "omitting_migration_identity_rejects_job" {
  command = plan

  variables {
    environment                         = "development"
    omit_development_migration_identity = true
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    migration = {
      connection_secret_name    = "migration-database"
      connection_secret_version = "55555555555555555555555555555555"
    }
  }
  expect_failures = [var.omit_development_migration_identity]
}

run "omitting_migration_identity_rejects_production" {
  command = plan

  variables {
    environment                         = "production"
    omit_development_migration_identity = true
  }
  expect_failures = [var.omit_development_migration_identity]
}

run "development_workloads_can_use_external_environment" {
  command = plan

  variables {
    environment                            = "development"
    external_container_apps_environment_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.App/managedEnvironments/accounts"
    workload_resource_group_name           = "shared"
    billing_api_upstream                   = "billing.example.invalid:8443"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
      monitoring_enabled      = true
    }
    migration = {
      connection_secret_name    = "migration-database"
      connection_secret_version = "55555555555555555555555555555555"
    }
    security_alert = {
      action_group_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Insights/actionGroups/example"
      threshold       = 20
    }
    operations_alert = {
      action_group_id       = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Insights/actionGroups/example"
      health_window_minutes = 15
      backlog_age_seconds   = 300
      failure_threshold     = 1
    }
  }

  assert {
    condition = (
      length(azurerm_container_app_environment.main) == 0 &&
      length(azurerm_monitor_diagnostic_setting.environment) == 0 &&
      output.container_apps_environment_id == var.external_container_apps_environment_id &&
      azurerm_container_app.api[0].container_app_environment_id == var.external_container_apps_environment_id &&
      azurerm_container_app.web[0].container_app_environment_id == var.external_container_apps_environment_id &&
      azurerm_container_app.worker[0].container_app_environment_id == var.external_container_apps_environment_id &&
      azapi_resource.migration_job[0].body.properties.environmentId == var.external_container_apps_environment_id &&
      azurerm_container_app.api[0].resource_group_name == var.workload_resource_group_name &&
      azurerm_container_app.web[0].resource_group_name == var.workload_resource_group_name &&
      azurerm_container_app.worker[0].resource_group_name == var.workload_resource_group_name &&
      azapi_resource.migration_job[0].parent_id == "/subscriptions/${var.subscription_id}/resourceGroups/${var.workload_resource_group_name}" &&
      one([for value in azurerm_container_app.web[0].template[0].container[0].env : value.value if value.name == "BILLING_PROXY_ENABLED"]) == "true" &&
      one([for value in azurerm_container_app.web[0].template[0].container[0].env : value.value if value.name == "BILLING_API_UPSTREAM"]) == var.billing_api_upstream &&
      azurerm_mssql_server.database[0].resource_group_name == var.resource_group_name &&
      azurerm_key_vault.main[0].resource_group_name == var.resource_group_name &&
      alltrue([
        for alert in [
          azurerm_monitor_scheduled_query_rules_alert_v2.security_failures[0],
          azurerm_monitor_scheduled_query_rules_alert_v2.worker_health[0],
          azurerm_monitor_scheduled_query_rules_alert_v2.worker_backlog[0],
          azurerm_monitor_scheduled_query_rules_alert_v2.worker_failures[0]
        ] : strcontains(alert.criteria[0].query, base64encode(var.external_container_apps_environment_id))
      ])
    )
    error_message = "All Identity workloads and alerts must use the external environment without managing its diagnostics."
  }
}

run "billing_upstream_rejects_urls" {
  command = plan

  variables {
    environment          = "development"
    billing_api_upstream = "https://billing.example.invalid/path"
  }

  expect_failures = [var.billing_api_upstream]
}

run "billing_upstream_rejects_invalid_port" {
  command = plan

  variables {
    environment          = "development"
    billing_api_upstream = "billing.example.invalid:65536"
  }

  expect_failures = [var.billing_api_upstream]
}

run "workload_group_requires_matching_external_environment" {
  command = plan

  variables {
    environment                            = "development"
    external_container_apps_environment_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.App/managedEnvironments/accounts"
    workload_resource_group_name           = "different"
  }

  expect_failures = [var.workload_resource_group_name]
}

run "workload_group_requires_external_environment" {
  command = plan

  variables {
    environment                  = "development"
    workload_resource_group_name = "shared"
  }

  expect_failures = [var.workload_resource_group_name]
}

run "identity_mfa_opt_out_requires_explicit_development_host" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "example-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = false
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
  }

  expect_failures = [azurerm_container_app.api]
}

run "identity_development_host_is_explicit" {
  command = plan

  variables {
    environment                  = "development"
    api_development_host_enabled = true
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "example-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = false
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
  }

  assert {
    condition = (
      one([for value in azurerm_container_app.api[0].template[0].container[0].env : value.value if value.name == "ASPNETCORE_ENVIRONMENT"]) == "Development" &&
      one([for value in azurerm_container_app.api[0].template[0].container[0].env : value.value if value.name == "Iam__TenantMfaRequired"]) == "false"
    )
    error_message = "The opt-in development host must match the Identity tenant MFA configuration."
  }
}

run "production_rejects_development_api_host" {
  command = plan

  variables {
    environment                  = "production"
    api_development_host_enabled = true
  }

  expect_failures = [var.api_development_host_enabled]
}

run "external_environment_rejects_invalid_id" {
  command = plan

  variables {
    environment                            = "development"
    external_container_apps_environment_id = "/not-an-environment"
  }

  expect_failures = [var.external_container_apps_environment_id]
}

run "external_environment_rejects_other_subscription" {
  command = plan

  variables {
    environment                            = "development"
    external_container_apps_environment_id = "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/shared/providers/Microsoft.App/managedEnvironments/accounts"
  }

  expect_failures = [var.external_container_apps_environment_id]
}

run "external_environment_rejects_production" {
  command = plan

  variables {
    environment                            = "production"
    external_container_apps_environment_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/shared/providers/Microsoft.App/managedEnvironments/accounts"
  }

  expect_failures = [var.external_container_apps_environment_id]
}

run "enabled_iam_uses_versioned_secrets_and_management_probes" {
  command = plan

  variables {
    environment           = "development"
    image_storage_enabled = true
    image_uploads_enabled = true
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                      = "https://example.invalid/"
      auth0_management_issuer     = "https://tenant.example.invalid/"
      auth0_invitation_connection = "example-users"
      audience                    = "https://api.example.invalid"
      auth0_client_id             = "example-client"
      mfa_claim_namespace         = "https://claims.example.invalid/"
      allowed_client_ids          = ["example-spa"]
      trusted_proxy_network       = "10.0.0.1/32"
      mfa_required                = true
      database_secret_name        = "api-database"
      database_secret_version     = "11111111111111111111111111111111"
      auth0_secret_name           = "auth0-client"
      auth0_secret_version        = "22222222222222222222222222222222"
    }
  }

  assert {
    condition = (
      length(azurerm_role_assignment.api_secrets) == 2 &&
      !anytrue([for value in azurerm_container_app.api[0].template[0].container[0].env : value.name == "Iam__ManagedVerificationEnabled"]) &&
      !anytrue([for value in azurerm_container_app.api[0].template[0].container[0].env : value.name == "Iam__SharedRateLimitingEnabled"]) &&
      !anytrue([for value in azurerm_container_app.api[0].template[0].container[0].env : value.name == "Iam__EnterpriseSsoEnabled"]) &&
      endswith(azurerm_role_assignment.api_secrets["database"].scope, "/secrets/api-database") &&
      endswith(azurerm_role_assignment.api_secrets["auth0"].scope, "/secrets/auth0-client") &&
      one([for value in azurerm_container_app.api[0].template[0].container[0].env : value.value if value.name == "Iam__Auth0ManagementIssuer"]) == "https://tenant.example.invalid/" &&
      one([for value in azurerm_container_app.api[0].template[0].container[0].env : value.value if value.name == "Iam__Auth0InvitationConnection"]) == "example-users" &&
      one([for value in azurerm_container_app.api[0].template[0].container[0].env : value.value if value.name == "Images__Enabled"]) == "true" &&
      one([for value in azurerm_container_app.api[0].template[0].container[0].env : value.value if value.name == "Images__ServiceUri"]) == "https://${azurerm_storage_account.images[0].name}.blob.core.windows.net/" &&
      azurerm_container_app.api[0].template[0].container[0].liveness_probe[0].port == 8081 &&
      azurerm_container_app.api[0].template[0].container[0].readiness_probe[0].port == 8081
    )
    error_message = "Enabled IAM must use secret-scoped access and an isolated management port."
  }
}

run "development_tcp_tls_uses_scoped_secrets_and_verified_upstream" {
  command = plan

  variables {
    environment                  = "development"
    api_development_host_enabled = true
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "example-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      mfa_required            = false
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    development_api_tls = {
      certificate_secret_name    = "api-certificate"
      certificate_secret_version = "33333333333333333333333333333333"
      private_key_secret_name    = "api-private-key"
      private_key_secret_version = "44444444444444444444444444444444"
      trust_secret_name          = "api-trust"
      trust_secret_version       = "55555555555555555555555555555555"
    }
  }

  assert {
    condition = (
      azurerm_container_app.api[0].ingress[0].transport == "tcp" &&
      azurerm_container_app.api[0].ingress[0].target_port == 8080 &&
      azurerm_container_app.api[0].ingress[0].exposed_port == 8080 &&
      !azurerm_container_app.api[0].ingress[0].external_enabled &&
      endswith(azurerm_role_assignment.api_secrets["tls-certificate"].scope, "/secrets/api-certificate") &&
      endswith(azurerm_role_assignment.api_secrets["tls-private-key"].scope, "/secrets/api-private-key") &&
      endswith(azurerm_role_assignment.web_api_tls_trust[0].scope, "/secrets/api-trust") &&
      !anytrue([for env in azurerm_container_app.api[0].template[0].container[0].env : startswith(env.name, "Iam__TrustedProxyNetworks") || env.name == "Iam__ForwardLimit"]) &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "ASPNETCORE_URLS"]) == "https://+:8080;http://+:8081" &&
      azurerm_container_app.api[0].template[0].container[0].readiness_probe[0].transport == "HTTPS" &&
      azurerm_container_app.api[0].template[0].container[0].readiness_probe[0].port == 8080 &&
      one([for env in azurerm_container_app.web[0].template[0].container[0].env : env.value if env.name == "API_UPSTREAM"]) == "${azurerm_container_app.api[0].name}:8080" &&
      one([for env in azurerm_container_app.web[0].template[0].container[0].env : env.value if env.name == "API_UPSTREAM_CA_FILE"]) == "/tmp/identity-api-ca.pem" &&
      one(azurerm_container_app.web[0].template[0].container[0].volume_mounts).sub_path == "api-tls-trust" &&
      toset([for mount in azurerm_container_app.api[0].template[0].container[0].volume_mounts : mount.sub_path]) == toset(["tls-certificate", "tls-private-key"])
    )
    error_message = "Development TCP TLS must preserve certificate verification, isolate secret mounts, and probe the HTTPS listener."
  }
}

run "development_tcp_tls_rejects_forwarded_proxy_trust" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "example-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = true
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    development_api_tls = {
      certificate_secret_name    = "api-certificate"
      certificate_secret_version = "33333333333333333333333333333333"
      private_key_secret_name    = "api-private-key"
      private_key_secret_version = "44444444444444444444444444444444"
      trust_secret_name          = "api-trust"
      trust_secret_version       = "55555555555555555555555555555555"
    }
  }

  expect_failures = [azurerm_container_app.api]
}

run "development_tcp_tls_requires_separate_secrets" {
  command = plan

  variables {
    environment = "development"
    development_api_tls = {
      certificate_secret_name    = "shared-secret"
      certificate_secret_version = "33333333333333333333333333333333"
      private_key_secret_name    = "shared-secret"
      private_key_secret_version = "44444444444444444444444444444444"
      trust_secret_name          = "api-trust"
      trust_secret_version       = "55555555555555555555555555555555"
    }
  }

  expect_failures = [var.development_api_tls]
}

run "reject_unpinned_images" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api:latest"
      web       = "ghcr.io/example/web:latest"
      worker    = "ghcr.io/example/worker:latest"
      migration = "ghcr.io/example/migration:latest"
    }
  }

  expect_failures = [var.app_images]
}

run "production_requires_mfa" {
  command = plan

  variables {
    environment = "production"
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "example-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = false
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
  }

  expect_failures = [var.iam]
}

run "invitation_delivery_is_private_and_secret_scoped" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                      = "https://example.invalid/"
      auth0_invitation_connection = "example-users"
      audience                    = "https://api.example.invalid"
      auth0_client_id             = "example-client"
      mfa_claim_namespace         = "https://claims.example.invalid/"
      allowed_client_ids          = ["example-spa"]
      trusted_proxy_network       = "10.0.0.1/32"
      mfa_required                = true
      database_secret_name        = "api-database"
      database_secret_version     = "11111111111111111111111111111111"
      auth0_secret_name           = "auth0-client"
      auth0_secret_version        = "22222222222222222222222222222222"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
      maintenance_enabled     = true
      monitoring_enabled      = true
    }
    invitation_delivery = {
      encryption_secret_name  = "invitation-key"
      sendgrid_secret_name    = "sendgrid-key"
      sendgrid_secret_version = "44444444444444444444444444444444"
      sender_email            = "invites@example.invalid"
      sendgrid_template_id    = "d-f43daeeaef504760851f727007e0b5d0"
      acceptance_uri          = "https://web.example.invalid/invitations/accept"
    }
    managed_verification = {
      encryption_secret_name  = "invitation-key"
      auth0_client_id         = "verification-client"
      auth0_secret_name       = "verification-auth0"
      auth0_secret_version    = "66666666666666666666666666666666"
      sendgrid_secret_name    = "verification-sendgrid"
      sendgrid_secret_version = "77777777777777777777777777777777"
      sender_email            = "verify@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      spa_origin              = "https://web.example.invalid"
    }
    enterprise_sso = {
      client_id      = "sso-client"
      secret_name    = "sso-auth0"
      secret_version = "99999999999999999999999999999999"
      setup = {
        profile_id    = "sso-profile"
        spa_client_id = "example-spa"
      }
    }
    migration = {
      connection_secret_name    = "migration-database"
      connection_secret_version = "55555555555555555555555555555555"
    }
    security_alert = {
      action_group_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Insights/actionGroups/example"
      threshold       = 20
    }
  }

  assert {
    condition = (
      length(azurerm_container_app.worker[0].ingress) == 0 &&
      azurerm_container_app.worker[0].template[0].min_replicas == 1 &&
      azurerm_container_app.worker[0].template[0].max_replicas == 1 &&
      azurerm_container_app.worker[0].template[0].container[0].cpu == 0.5 &&
      azurerm_container_app.worker[0].template[0].container[0].memory == "1Gi" &&
      one([for env in azurerm_container_app.worker[0].template[0].container[0].env : env.value if env.name == "Worker__InvitationDeliveryEnabled"]) == "true" &&
      anytrue([for env in azurerm_container_app.worker[0].template[0].container[0].env : env.name == "Worker__SendGridTemplateId" && env.value == "d-f43daeeaef504760851f727007e0b5d0"]) &&
      length(azurerm_role_assignment.invitation_key) == 2 &&
      endswith(azurerm_role_assignment.invitation_key["api"].scope, "/secrets/invitation-key") &&
      endswith(azurerm_role_assignment.api_secrets["verification-auth0"].scope, "/secrets/verification-auth0") &&
      endswith(azurerm_role_assignment.api_secrets["verification-sendgrid"].scope, "/secrets/verification-sendgrid") &&
      endswith(azurerm_role_assignment.api_secrets["sso-auth0"].scope, "/secrets/sso-auth0") &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__EnterpriseSsoEnabled"]) == "true" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__EnterpriseSsoClientId"]) == "sso-client" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__EnterpriseSsoSetupEnabled"]) == "true" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__EnterpriseSsoProfileId"]) == "sso-profile" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__EnterpriseSsoSpaClientId"]) == "example-spa" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.secret_name if env.name == "Iam__EnterpriseSsoClientSecret"]) == "sso-auth0" &&
      endswith(one([for secret in azurerm_container_app.api[0].secret : secret.key_vault_secret_id if secret.name == "sso-auth0"]), "/secrets/sso-auth0/99999999999999999999999999999999") &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__ManagedVerificationEnabled"]) == "true" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__VerificationSpaOrigin"]) == "https://web.example.invalid" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__VerificationAuth0ClientId"]) == "verification-client" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__VerificationSenderEmail"]) == "verify@example.invalid" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__VerificationTemplateId"]) == "d-aabbcc" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__KeyVaultUri"]) == azurerm_key_vault.main[0].vault_uri &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__KeyVaultManagedIdentityClientId"]) == azurerm_user_assigned_identity.runtime["api"].client_id &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.secret_name if env.name == "Iam__VerificationAuth0ClientSecret"]) == "verification-auth0" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.secret_name if env.name == "Iam__VerificationSendGridApiKey"]) == "verification-sendgrid" &&
      endswith(one([for secret in azurerm_container_app.api[0].secret : secret.key_vault_secret_id if secret.name == "verification-auth0"]), "/secrets/verification-auth0/66666666666666666666666666666666") &&
      endswith(one([for secret in azurerm_container_app.api[0].secret : secret.key_vault_secret_id if secret.name == "verification-sendgrid"]), "/secrets/verification-sendgrid/77777777777777777777777777777777") &&
      length(azurerm_role_assignment.worker_secrets) == 2 &&
      length(azurerm_role_assignment.development_registry_secret) == 4 &&
      azapi_resource.migration_job[0].body.properties.configuration.triggerType == "Manual" &&
      azapi_resource.migration_job[0].body.properties.configuration.replicaRetryLimit == 0 &&
      endswith(azurerm_role_assignment.migration_secret[0].scope, "/secrets/migration-database") &&
      azurerm_monitor_scheduled_query_rules_alert_v2.security_failures[0].criteria[0].threshold == 20 &&
      strcontains(azurerm_monitor_scheduled_query_rules_alert_v2.security_failures[0].criteria[0].query, "IDENTITY_SECURITY_FAILURE authentication")
    )
    error_message = "The private worker and manual migration job must use isolated identities and secret-level grants."
  }
}

run "invitation_apis_can_remain_enabled_while_delivery_is_paused" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "example-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = true
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
    }
    invitation_delivery = {
      encryption_secret_name  = "invitation-key"
      sendgrid_secret_name    = "sendgrid-key"
      sendgrid_secret_version = "44444444444444444444444444444444"
      sender_email            = "invites@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      acceptance_uri          = "https://web.example.invalid/invitations/accept"
      delivery_enabled        = false
    }
  }

  assert {
    condition = (
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__InvitationsEnabled"]) == "true" &&
      one([for env in azurerm_container_app.worker[0].template[0].container[0].env : env.value if env.name == "Worker__InvitationDeliveryEnabled"]) == "false" &&
      azurerm_container_app.worker[0].template[0].min_replicas == 0 &&
      !contains(keys(azurerm_role_assignment.invitation_key), "worker") &&
      !contains(keys(azurerm_role_assignment.worker_secrets), "sendgrid") &&
      !anytrue([for secret in azurerm_container_app.worker[0].secret : secret.name == "sendgrid"])
    )
    error_message = "Pausing delivery must keep invitation APIs enabled without granting the worker delivery credentials."
  }
}

run "managed_verification_without_invitations_uses_api_key_access_only" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "profile-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = true
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    managed_verification = {
      encryption_secret_name  = "verification-key"
      auth0_client_id         = "verification-client"
      auth0_secret_name       = "verification-auth0"
      auth0_secret_version    = "66666666666666666666666666666666"
      sendgrid_secret_name    = "verification-sendgrid"
      sendgrid_secret_version = "77777777777777777777777777777777"
      sender_email            = "verify@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      spa_origin              = "https://web.example.invalid"
    }
  }

  assert {
    condition = (
      length(azurerm_role_assignment.invitation_key) == 1 &&
      endswith(azurerm_role_assignment.invitation_key["api"].scope, "/secrets/verification-key") &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__KeyVaultInvitationKeySecretName"]) == "verification-key" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__InvitationsEnabled"]) == "false" &&
      length(azurerm_container_app.worker) == 0
    )
    error_message = "Verification without invitations must give only the API access to its encryption key."
  }
}

run "invitation_delivery_works_without_managed_verification" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "profile-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = true
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
    }
    invitation_delivery = {
      encryption_secret_name  = "invitation-key"
      sendgrid_secret_name    = "invitation-sendgrid"
      sendgrid_secret_version = "44444444444444444444444444444444"
      sender_email            = "invites@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      acceptance_uri          = "https://web.example.invalid/invitations/accept"
    }
  }

  assert {
    condition = (
      length(azurerm_role_assignment.invitation_key) == 2 &&
      endswith(azurerm_role_assignment.invitation_key["api"].scope, "/secrets/invitation-key") &&
      endswith(azurerm_role_assignment.invitation_key["worker"].scope, "/secrets/invitation-key") &&
      !anytrue([for env in azurerm_container_app.api[0].template[0].container[0].env : env.name == "Iam__ManagedVerificationEnabled" || startswith(env.name, "Iam__Verification")]) &&
      !anytrue([for secret in azurerm_container_app.api[0].secret : startswith(secret.name, "verification-")])
    )
    error_message = "Invitation-only deployments must retain both key grants without enabling verification."
  }
}

run "managed_verification_requires_iam_and_images" {
  command = plan

  variables {
    environment = "development"
    managed_verification = {
      encryption_secret_name  = "verification-key"
      auth0_client_id         = "verification-client"
      auth0_secret_name       = "verification-auth0"
      auth0_secret_version    = "66666666666666666666666666666666"
      sendgrid_secret_name    = "verification-sendgrid"
      sendgrid_secret_version = "77777777777777777777777777777777"
      sender_email            = "verify@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      spa_origin              = "https://web.example.invalid"
    }
  }

  expect_failures = [var.managed_verification]
}

run "managed_verification_rejects_shared_provider_credentials" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "profile-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = true
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    managed_verification = {
      encryption_secret_name  = "verification-key"
      auth0_client_id         = "verification-client"
      auth0_secret_name       = "AUTH0-CLIENT"
      auth0_secret_version    = "22222222222222222222222222222222"
      sendgrid_secret_name    = "verification-sendgrid"
      sendgrid_secret_version = "77777777777777777777777777777777"
      sender_email            = "verify@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      spa_origin              = "https://web.example.invalid"
    }
  }

  expect_failures = [var.managed_verification]
}

run "production_managed_verification_requires_maintenance" {
  command = plan

  variables {
    environment = "production"
    app_images = {
      api       = "example.azurecr.io/identity-api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "example.azurecr.io/identity-web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "example.azurecr.io/identity-worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "example.azurecr.io/identity-migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "profile-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = true
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    managed_verification = {
      encryption_secret_name  = "verification-key"
      auth0_client_id         = "verification-client"
      auth0_secret_name       = "verification-auth0"
      auth0_secret_version    = "66666666666666666666666666666666"
      sendgrid_secret_name    = "verification-sendgrid"
      sendgrid_secret_version = "77777777777777777777777777777777"
      sender_email            = "verify@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      spa_origin              = "https://web.example.invalid"
    }
  }

  expect_failures = [var.managed_verification]
}

run "managed_verification_rejects_a_different_invitation_key" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "profile-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = true
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
    }
    invitation_delivery = {
      encryption_secret_name  = "invitation-key"
      sendgrid_secret_name    = "invitation-sendgrid"
      sendgrid_secret_version = "44444444444444444444444444444444"
      sender_email            = "invites@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      acceptance_uri          = "https://web.example.invalid/invitations/accept"
    }
    managed_verification = {
      encryption_secret_name  = "different-key"
      auth0_client_id         = "verification-client"
      auth0_secret_name       = "verification-auth0"
      auth0_secret_version    = "66666666666666666666666666666666"
      sendgrid_secret_name    = "verification-sendgrid"
      sendgrid_secret_version = "77777777777777777777777777777777"
      sender_email            = "verify@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      spa_origin              = "https://web.example.invalid"
    }
  }

  expect_failures = [var.managed_verification]
}

run "shared_rate_limiting_requires_iam_and_images" {
  command = plan

  variables {
    environment = "development"
    shared_rate_limiting = {
      hash_secret_name    = "rate-limit-key"
      hash_secret_version = "88888888888888888888888888888888"
    }
  }

  expect_failures = [var.shared_rate_limiting]
}

run "enterprise_sso_requires_invitations" {
  command = plan

  variables {
    environment = "development"
    enterprise_sso = {
      client_id      = "sso-client"
      secret_name    = "sso-auth0"
      secret_version = "99999999999999999999999999999999"
    }
  }

  expect_failures = [var.enterprise_sso]
}

run "enterprise_sso_guard_can_run_without_setup" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                      = "https://example.invalid/"
      auth0_invitation_connection = "example-users"
      audience                    = "https://api.example.invalid"
      auth0_client_id             = "profile-client"
      mfa_claim_namespace         = "https://claims.example.invalid/"
      allowed_client_ids          = ["example-spa"]
      trusted_proxy_network       = "10.0.0.1/32"
      mfa_required                = true
      database_secret_name        = "api-database"
      database_secret_version     = "11111111111111111111111111111111"
      auth0_secret_name           = "auth0-client"
      auth0_secret_version        = "22222222222222222222222222222222"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
    }
    invitation_delivery = {
      encryption_secret_name  = "invitation-key"
      sendgrid_secret_name    = "invitation-sendgrid"
      sendgrid_secret_version = "44444444444444444444444444444444"
      sender_email            = "invites@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      acceptance_uri          = "https://web.example.invalid/invitations/accept"
    }
    enterprise_sso = {
      client_id      = "sso-client"
      secret_name    = "sso-auth0"
      secret_version = "99999999999999999999999999999999"
    }
  }

  assert {
    condition = (
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__EnterpriseSsoEnabled"]) == "true" &&
      !anytrue([for env in azurerm_container_app.api[0].template[0].container[0].env : env.name == "Iam__EnterpriseSsoSetupEnabled"]) &&
      endswith(azurerm_role_assignment.api_secrets["sso-auth0"].scope, "/secrets/sso-auth0")
    )
    error_message = "The experimental SSO guard must not enable hosted setup implicitly."
  }
}

run "enterprise_sso_setup_requires_allowed_client" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                      = "https://example.invalid/"
      auth0_invitation_connection = "example-users"
      audience                    = "https://api.example.invalid"
      auth0_client_id             = "profile-client"
      mfa_claim_namespace         = "https://claims.example.invalid/"
      allowed_client_ids          = ["example-spa"]
      trusted_proxy_network       = "10.0.0.1/32"
      mfa_required                = true
      database_secret_name        = "api-database"
      database_secret_version     = "11111111111111111111111111111111"
      auth0_secret_name           = "auth0-client"
      auth0_secret_version        = "22222222222222222222222222222222"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
    }
    invitation_delivery = {
      encryption_secret_name  = "invitation-key"
      sendgrid_secret_name    = "invitation-sendgrid"
      sendgrid_secret_version = "44444444444444444444444444444444"
      sender_email            = "invites@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      acceptance_uri          = "https://web.example.invalid/invitations/accept"
    }
    enterprise_sso = {
      client_id      = "sso-client"
      secret_name    = "sso-auth0"
      secret_version = "99999999999999999999999999999999"
      setup = {
        profile_id    = "sso-profile"
        spa_client_id = "unapproved-client"
      }
    }
  }

  expect_failures = [var.enterprise_sso]
}

run "shared_rate_limiting_rejects_invalid_limit" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "profile-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = true
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    shared_rate_limiting = {
      hash_secret_name    = "rate-limit-key"
      hash_secret_version = "88888888888888888888888888888888"
      global_limit        = 10001
    }
  }

  expect_failures = [var.shared_rate_limiting]
}

run "worker_can_remain_idle_during_adoption" {
  command = plan

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }

    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
    }
  }

  assert {
    condition = (
      length(azurerm_container_app.worker[0].ingress) == 0 &&
      azurerm_container_app.worker[0].template[0].min_replicas == 0 &&
      azurerm_container_app.worker[0].template[0].container[0].cpu == 0.25 &&
      azurerm_container_app.worker[0].template[0].container[0].memory == "0.5Gi" &&
      length(azurerm_role_assignment.invitation_key) == 0 &&
      length(azurerm_role_assignment.worker_secrets) == 1
    )
    error_message = "An idle worker must scale to zero without invitation or SendGrid permissions."
  }
}

run "provider_logs_use_separate_identity_and_secrets" {
  command = plan

  override_resource {
    target = azurerm_user_assigned_identity.runtime["provider"]
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.ManagedIdentity/userAssignedIdentities/provider"
    }
    override_during = plan
  }

  variables {
    environment = "development"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
      monitoring_enabled      = true
      provider_logs = {
        database_secret_name    = "provider-database"
        database_secret_version = "66666666666666666666666666666666"
        auth0_secret_name       = "auth0-log"
        auth0_secret_version    = "77777777777777777777777777777777"
        issuer                  = "https://example.invalid/"
        management_issuer       = "https://tenant.example.invalid/"
        client_id               = "log-reader"
        initial_log_id          = "example-log-id"
      }
    }
  }

  assert {
    condition = (
      length(azurerm_role_assignment.worker_secrets) == 3 &&
      one([for value in azurerm_container_app.worker[0].template[0].container[0].env : value.value if value.name == "Worker__Auth0ManagementIssuer"]) == "https://tenant.example.invalid/" &&
      length(azurerm_container_app.worker[0].identity[0].identity_ids) == 2 &&
      azurerm_container_app.worker[0].template[0].min_replicas == 1
    )
    error_message = "Provider logs require separate credentials, a dedicated identity, and a running worker."
  }
}

run "production_apps_use_private_registry" {
  command = plan

  variables {
    environment = "production"
    app_images = {
      api       = "example.azurecr.io/identity-api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "example.azurecr.io/identity-web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "example.azurecr.io/identity-worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "example.azurecr.io/identity-migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    iam = {
      issuer                  = "https://example.invalid/"
      audience                = "https://api.example.invalid"
      auth0_client_id         = "profile-client"
      mfa_claim_namespace     = "https://claims.example.invalid/"
      allowed_client_ids      = ["example-spa"]
      trusted_proxy_network   = "10.0.0.1/32"
      mfa_required            = true
      database_secret_name    = "api-database"
      database_secret_version = "11111111111111111111111111111111"
      auth0_secret_name       = "auth0-client"
      auth0_secret_version    = "22222222222222222222222222222222"
    }
    managed_verification = {
      encryption_secret_name  = "verification-key"
      auth0_client_id         = "verification-client"
      auth0_secret_name       = "verification-auth0"
      auth0_secret_version    = "66666666666666666666666666666666"
      sendgrid_secret_name    = "verification-sendgrid"
      sendgrid_secret_version = "77777777777777777777777777777777"
      sender_email            = "verify@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      spa_origin              = "https://web.example.invalid"
    }
    shared_rate_limiting = {
      hash_secret_name             = "rate-limit-key"
      hash_secret_version          = "88888888888888888888888888888888"
      anonymous_limit              = 15
      authenticated_limit          = 25
      mutation_anonymous_limit     = 11
      mutation_authenticated_limit = 21
      read_anonymous_limit         = 12
      read_authenticated_limit     = 80
      global_limit                 = 900
    }
    migration = {
      connection_secret_name    = "migration-database"
      connection_secret_version = "55555555555555555555555555555555"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
      maintenance_enabled     = true
      monitoring_enabled      = true
    }
    operations_alert = {
      action_group_id       = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Insights/actionGroups/example-ops"
      health_window_minutes = 15
      backlog_age_seconds   = 300
      failure_threshold     = 1
    }
  }

  assert {
    condition = (
      !azurerm_container_app.api[0].ingress[0].external_enabled &&
      azurerm_container_app.web[0].ingress[0].external_enabled &&
      !azurerm_container_app.web[0].ingress[0].allow_insecure_connections &&
      azurerm_container_app.api[0].template[0].min_replicas == 1 &&
      azurerm_container_app.api[0].template[0].max_replicas == 4 &&
      azurerm_container_app.web[0].template[0].min_replicas == 1 &&
      azurerm_container_app.web[0].template[0].max_replicas == 4 &&
      azurerm_container_app.web[0].template[0].container[0].cpu == 0.5 &&
      azurerm_container_app.web[0].template[0].container[0].memory == "1Gi" &&
      one([for value in azurerm_container_app.web[0].template[0].container[0].env : value.value if value.name == "API_FORWARDED_FOR_HEADER"]) == "\"\"" &&
      azurerm_container_app.api[0].registry[0].server == "example.azurecr.io" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__ManagedVerificationEnabled"]) == "true" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__SharedRateLimitingEnabled"]) == "true" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__AnonymousPermitLimit"]) == "15" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__AuthenticatedPermitLimit"]) == "25" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__MutationAnonymousPermitLimit"]) == "11" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__MutationAuthenticatedPermitLimit"]) == "21" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__ReadAnonymousPermitLimit"]) == "12" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__ReadAuthenticatedPermitLimit"]) == "80" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "Iam__SharedGlobalPermitLimit"]) == "900" &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.secret_name if env.name == "Iam__SharedRateLimitHashKey"]) == "rate-limit-hash" &&
      endswith(azurerm_role_assignment.api_secrets["rate-limit-hash"].scope, "/secrets/rate-limit-key") &&
      endswith(one([for secret in azurerm_container_app.api[0].secret : secret.key_vault_secret_id if secret.name == "rate-limit-hash"]), "/secrets/rate-limit-key/88888888888888888888888888888888") &&
      one([for env in azurerm_container_app.api[0].template[0].container[0].env : env.value if env.name == "API_SECRET_REFERENCES_REVISION"]) == sha256(jsonencode({
        registry              = null
        database              = ["api-database", "11111111111111111111111111111111"]
        auth0                 = ["auth0-client", "22222222222222222222222222222222"]
        verification_auth0    = ["verification-auth0", "66666666666666666666666666666666"]
        verification_sendgrid = ["verification-sendgrid", "77777777777777777777777777777777"]
        rate_limit_hash       = ["rate-limit-key", "88888888888888888888888888888888"]
        sso_auth0             = null
      })) &&
      endswith(azurerm_role_assignment.invitation_key["api"].scope, "/secrets/verification-key") &&
      length(azurerm_role_assignment.registry_pull) == 4 &&
      azapi_resource.migration_job[0].body.properties.configuration.triggerType == "Manual"
    )
    error_message = "Production applications must use managed-identity registry access and isolate the API."
  }
}

run "mock_import_development_database" {
  command   = apply
  state_key = "adopted-database"

  variables {
    environment                         = "development"
    adopt_existing_development_database = true
    resource_names                      = { database = "example" }
  }

  assert {
    condition     = azapi_resource.adopted_database["existing"].id == local.database_resource_id
    error_message = "The mock import must retain the intended Identity database."
  }
}

run "adopted_database_repeat_plan" {
  command   = plan
  state_key = "adopted-database"

  variables {
    environment                         = "development"
    adopt_existing_development_database = true
    resource_names                      = { database = "example" }
  }

  assert {
    condition     = azapi_resource.adopted_database["existing"].body.sku.name == "example-existing-sku"
    error_message = "The adopted database must retain its existing configuration."
  }
}

run "adopted_database_cannot_retarget" {
  command   = plan
  state_key = "adopted-database"

  variables {
    environment                         = "development"
    adopt_existing_development_database = true
    database_name                       = "Other"
    resource_names                      = { database = "example" }
  }

  expect_failures = [azapi_resource.adopted_database["existing"]]
}

run "adopted_database_cannot_recreate_missing_database" {
  command   = plan
  state_key = "adopted-database"

  variables {
    environment                         = "development"
    adopt_existing_development_database = true
    resource_names                      = { database = "example" }
  }

  override_data {
    target = data.azapi_resource.database_to_adopt["existing"]
    values = {
      exists = false
    }
  }

  expect_failures = [azapi_resource.adopted_database["existing"]]
}

run "legacy_managed_database" {
  command   = apply
  state_key = "legacy-database"

  module {
    source = "./tests/fixtures/legacy_database"
  }
}

run "managed_database_state_moves_without_replacement" {
  command   = plan
  state_key = "legacy-database"

  variables {
    environment = "development"
  }

  override_resource {
    target          = azurerm_mssql_server.database[0]
    override_during = plan
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Sql/servers/example"
    }
  }

  assert {
    condition     = azapi_resource.database[0].id == run.legacy_managed_database.database_id
    error_message = "The original database state must move to the indexed address without replacement."
  }
}

run "development_worker_idle_preserves_configuration" {
  command   = apply
  state_key = "worker-capacity"

  variables {
    environment               = "development"
    development_capacity_mode = "idle"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
      maintenance_enabled     = true
      monitoring_enabled      = true
    }
  }

  assert {
    condition = (
      azurerm_container_app.worker[0].template[0].min_replicas == 0 &&
      azurerm_container_app.worker[0].template[0].max_replicas == 1 &&
      length(azurerm_container_app.worker[0].ingress) == 0 &&
      one([for value in azurerm_container_app.worker[0].template[0].container[0].env : value.value if value.name == "Worker__MaintenanceEnabled"]) == "true" &&
      one([for value in azurerm_container_app.worker[0].template[0].container[0].env : value.value if value.name == "Worker__MonitoringEnabled"]) == "true" &&
      length(azurerm_role_assignment.worker_secrets) == 1 &&
      output.development_capacity_mode == "idle"
    )
    error_message = "Idle must scale the worker to zero without removing its configured functions or credentials."
  }
}

run "development_worker_testing_restores_configured_capacity" {
  command   = apply
  state_key = "worker-capacity"

  variables {
    environment               = "development"
    development_capacity_mode = "testing"
    app_images = {
      api       = "ghcr.io/example/api@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      web       = "ghcr.io/example/web@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      worker    = "ghcr.io/example/worker@sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      migration = "ghcr.io/example/migration@sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
    }
    development_registry = {
      server                  = "ghcr.io"
      username                = "example"
      password_secret_name    = "registry-password"
      password_secret_version = "00000000000000000000000000000000"
    }
    worker = {
      database_secret_name    = "worker-database"
      database_secret_version = "33333333333333333333333333333333"
      maintenance_enabled     = true
      monitoring_enabled      = true
    }
  }

  assert {
    condition     = azurerm_container_app.worker[0].template[0].min_replicas == 1 && output.development_capacity_mode == "testing"
    error_message = "Testing must restore the configured active worker."
  }
}

run "idle_capacity_rejected_in_production" {
  command = plan

  variables {
    environment               = "production"
    development_capacity_mode = "idle"
  }

  expect_failures = [var.development_capacity_mode]
}

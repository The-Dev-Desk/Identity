resource "azurerm_storage_account" "images" {
  count                            = var.image_storage_enabled ? 1 : 0
  name                             = local.names.image_storage
  resource_group_name              = var.resource_group_name
  location                         = var.location
  account_tier                     = "Standard"
  account_replication_type         = "LRS"
  account_kind                     = "StorageV2"
  min_tls_version                  = "TLS1_2"
  https_traffic_only_enabled       = true
  allow_nested_items_to_be_public  = false
  shared_access_key_enabled        = false
  cross_tenant_replication_enabled = false
  public_network_access_enabled    = local.development

  blob_properties {
    versioning_enabled            = var.image_blob_point_in_time_restore_enabled
    change_feed_enabled           = var.image_blob_point_in_time_restore_enabled
    change_feed_retention_in_days = var.image_blob_point_in_time_restore_enabled ? 7 : null

    delete_retention_policy {
      days = 7
    }
    container_delete_retention_policy {
      days = 7
    }

    dynamic "restore_policy" {
      for_each = var.image_blob_point_in_time_restore_enabled ? [1] : []
      content {
        days = 6
      }
    }
  }

  lifecycle {
    prevent_destroy = true

    precondition {
      condition     = can(regex("^[a-z0-9]{3,24}$", local.names.image_storage))
      error_message = "The image storage account name must contain 3-24 lowercase letters and digits."
    }
  }
}

resource "azurerm_storage_container" "images" {
  count                 = var.image_storage_enabled ? 1 : 0
  name                  = "images"
  storage_account_id    = azurerm_storage_account.images[0].id
  container_access_type = "private"
}

resource "azurerm_role_assignment" "image_storage_api" {
  count                = var.image_storage_enabled ? 1 : 0
  scope                = azurerm_storage_container.images[0].id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = azurerm_user_assigned_identity.runtime["api"].principal_id
}

resource "azurerm_storage_container" "deletion_evidence" {
  count                 = var.deletion_evidence_enabled ? 1 : 0
  name                  = "deletion-evidence"
  storage_account_id    = azurerm_storage_account.images[0].id
  container_access_type = "private"

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_storage_container" "deletion_control" {
  count                 = var.deletion_evidence_enabled ? 1 : 0
  name                  = "deletion-control"
  storage_account_id    = azurerm_storage_account.images[0].id
  container_access_type = "private"

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_storage_container" "deletion_provider_responses" {
  count                 = var.deletion_evidence_enabled ? 1 : 0
  name                  = "deletion-provider-responses"
  storage_account_id    = azurerm_storage_account.images[0].id
  container_access_type = "private"

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_storage_container_immutability_policy" "deletion_evidence" {
  count = var.deletion_evidence_enabled ? 1 : 0

  storage_container_resource_manager_id = azurerm_storage_container.deletion_evidence[0].id
  immutability_period_in_days           = var.deletion_evidence_retention_days
  protected_append_writes_enabled       = true
  locked                                = true

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_storage_container_immutability_policy" "deletion_control" {
  count = var.deletion_evidence_enabled ? 1 : 0

  storage_container_resource_manager_id = azurerm_storage_container.deletion_control[0].id
  immutability_period_in_days           = var.deletion_evidence_retention_days
  protected_append_writes_enabled       = true
  locked                                = true

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_storage_container_immutability_policy" "deletion_provider_responses" {
  count = var.deletion_evidence_enabled ? 1 : 0

  storage_container_resource_manager_id = azurerm_storage_container.deletion_provider_responses[0].id
  immutability_period_in_days           = var.deletion_evidence_retention_days
  protected_append_writes_enabled       = true
  locked                                = true

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_role_assignment" "deletion_evidence_api" {
  count                = var.deletion_evidence_enabled ? 1 : 0
  scope                = azurerm_storage_container.deletion_evidence[0].id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = azurerm_user_assigned_identity.runtime["api"].principal_id
}

resource "azurerm_role_assignment" "deletion_evidence_worker" {
  count                = var.deletion_evidence_enabled ? 1 : 0
  scope                = azurerm_storage_container.deletion_evidence[0].id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = azurerm_user_assigned_identity.runtime["worker"].principal_id
}

resource "azurerm_role_assignment" "deletion_evidence_operator" {
  count                = var.deletion_evidence_enabled ? 1 : 0
  scope                = azurerm_storage_container.deletion_evidence[0].id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = var.deletion_evidence_operator_object_id
}

resource "azurerm_role_assignment" "deletion_control_api" {
  count                = var.deletion_evidence_enabled ? 1 : 0
  scope                = azurerm_storage_container.deletion_control[0].id
  role_definition_name = "Storage Blob Data Reader"
  principal_id         = azurerm_user_assigned_identity.runtime["api"].principal_id
}

resource "azurerm_role_assignment" "deletion_control_worker" {
  count                = var.deletion_evidence_enabled ? 1 : 0
  scope                = azurerm_storage_container.deletion_control[0].id
  role_definition_name = "Storage Blob Data Reader"
  principal_id         = azurerm_user_assigned_identity.runtime["worker"].principal_id
}

resource "azurerm_role_assignment" "deletion_control_operator" {
  count                = var.deletion_evidence_enabled ? 1 : 0
  scope                = azurerm_storage_container.deletion_control[0].id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = var.deletion_evidence_operator_object_id
}

resource "azurerm_role_assignment" "deletion_provider_responses_api" {
  count                = var.deletion_evidence_enabled ? 1 : 0
  scope                = azurerm_storage_container.deletion_provider_responses[0].id
  role_definition_name = "Storage Blob Data Reader"
  principal_id         = azurerm_user_assigned_identity.runtime["api"].principal_id
}

resource "azurerm_role_assignment" "deletion_provider_responses_worker" {
  count                = var.deletion_evidence_enabled ? 1 : 0
  scope                = azurerm_storage_container.deletion_provider_responses[0].id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = azurerm_user_assigned_identity.runtime["worker"].principal_id
}

resource "azurerm_role_assignment" "deletion_provider_responses_operator" {
  count                = var.deletion_evidence_enabled ? 1 : 0
  scope                = azurerm_storage_container.deletion_provider_responses[0].id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = var.deletion_evidence_operator_object_id
}

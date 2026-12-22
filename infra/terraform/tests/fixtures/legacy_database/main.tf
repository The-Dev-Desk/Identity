terraform {
  required_providers {
    azapi = {
      source  = "Azure/azapi"
      version = "~> 2.0"
    }
  }
}

resource "azapi_resource" "database" {
  type                      = "Microsoft.Sql/servers/databases@2025-01-01"
  parent_id                 = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Sql/servers/example"
  name                      = "Identity"
  location                  = "westus3"
  schema_validation_enabled = false
  body = {
    sku = {
      name     = "GP_S_Gen5_2"
      tier     = "GeneralPurpose"
      family   = "Gen5"
      capacity = 2
    }
    properties = {
      requestedBackupStorageRedundancy = "Local"
      useFreeLimit                     = true
      freeLimitExhaustionBehavior      = "AutoPause"
      autoPauseDelay                   = 60
      minCapacity                      = 0.5
      maxSizeBytes                     = 34359738368
    }
  }

  lifecycle {
    prevent_destroy = true
  }
}

output "database_id" {
  value = azapi_resource.database.id
}

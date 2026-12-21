mock_provider "azurerm" {
  mock_data "azurerm_client_config" {
    defaults = {
      tenant_id = "00000000-0000-0000-0000-000000000000"
    }
  }
}
mock_provider "azapi" {}

variables {
  environment                = "development"
  subscription_id            = "00000000-0000-0000-0000-000000000000"
  resource_group_name        = "example-rg"
  location                   = "westus3"
  company_prefix             = "example"
  unique_suffix              = "1234"
  database_name              = "Identity"
  database_admin_name        = "example-admin"
  database_admin_object_id   = "00000000-0000-0000-0000-000000000001"
  container_apps_subnet_id   = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/virtualNetworks/example/subnets/apps"
  private_endpoint_subnet_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/example/providers/Microsoft.Network/virtualNetworks/example/subnets/endpoints"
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
}

run "reject_oversized_encryption_key_name" {
  command = plan

  variables {
    managed_verification = {
      encryption_secret_name  = join("", [for i in range(128) : "a"])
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

run "reject_address_with_display_syntax" {
  command = plan

  variables {
    managed_verification = {
      encryption_secret_name  = "verification-key"
      auth0_client_id         = "verification-client"
      auth0_secret_name       = "verification-auth0"
      auth0_secret_version    = "66666666666666666666666666666666"
      sendgrid_secret_name    = "verification-sendgrid"
      sendgrid_secret_version = "77777777777777777777777777777777"
      sender_email            = "<verify@example.invalid>"
      sendgrid_template_id    = "d-aabbcc"
      spa_origin              = "https://web.example.invalid"
    }
  }

  expect_failures = [var.managed_verification]
}

run "reject_oversized_auth0_secret_name" {
  command = plan

  variables {
    managed_verification = {
      encryption_secret_name  = "verification-key"
      auth0_client_id         = "verification-client"
      auth0_secret_name       = join("", [for i in range(128) : "a"])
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

run "reject_oversized_sendgrid_secret_name" {
  command = plan

  variables {
    managed_verification = {
      encryption_secret_name  = "verification-key"
      auth0_client_id         = "verification-client"
      auth0_secret_name       = "verification-auth0"
      auth0_secret_version    = "66666666666666666666666666666666"
      sendgrid_secret_name    = join("", [for i in range(128) : "a"])
      sendgrid_secret_version = "77777777777777777777777777777777"
      sender_email            = "verify@example.invalid"
      sendgrid_template_id    = "d-aabbcc"
      spa_origin              = "https://web.example.invalid"
    }
  }

  expect_failures = [var.managed_verification]
}

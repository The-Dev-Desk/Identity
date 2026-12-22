locals {
  deploy_apps = var.app_images != null
  registry_server = local.development ? (
    var.development_registry == null ? "" : var.development_registry.server
  ) : azurerm_container_registry.production[0].login_server
  registry_secret_scope = local.development && var.development_registry != null ? (
    "${azurerm_key_vault.main.id}/secrets/${var.development_registry.password_secret_name}"
  ) : null
  registry_secret_url = local.development && var.development_registry != null ? (
    "${azurerm_key_vault.main.vault_uri}secrets/${var.development_registry.password_secret_name}/${var.development_registry.password_secret_version}"
  ) : null
  api_secret_names = merge(
    var.iam == null ? {} : {
      database = var.iam.database_secret_name
      auth0    = var.iam.auth0_secret_name
    },
    var.managed_verification == null ? {} : {
      verification-auth0    = var.managed_verification.auth0_secret_name
      verification-sendgrid = var.managed_verification.sendgrid_secret_name
    },
    var.shared_rate_limiting == null ? {} : {
      rate-limit-hash = var.shared_rate_limiting.hash_secret_name
    },
    var.enterprise_sso == null ? {} : {
      sso-auth0 = var.enterprise_sso.secret_name
    },
    var.development_api_tls == null ? {} : {
      tls-certificate = var.development_api_tls.certificate_secret_name
      tls-private-key = var.development_api_tls.private_key_secret_name
    }
  )
  api_secret_revision = sha256(jsonencode(merge({
    registry = local.development && var.development_registry != null ? [
      var.development_registry.password_secret_name, var.development_registry.password_secret_version
    ] : null
    database = var.iam == null ? null : [var.iam.database_secret_name, var.iam.database_secret_version]
    auth0    = var.iam == null ? null : [var.iam.auth0_secret_name, var.iam.auth0_secret_version]
    verification_auth0 = var.managed_verification == null ? null : [
      var.managed_verification.auth0_secret_name, var.managed_verification.auth0_secret_version
    ]
    verification_sendgrid = var.managed_verification == null ? null : [
      var.managed_verification.sendgrid_secret_name, var.managed_verification.sendgrid_secret_version
    ]
    rate_limit_hash = var.shared_rate_limiting == null ? null : [
      var.shared_rate_limiting.hash_secret_name, var.shared_rate_limiting.hash_secret_version
    ]
    sso_auth0 = var.enterprise_sso == null ? null : [var.enterprise_sso.secret_name, var.enterprise_sso.secret_version]
    }, var.development_api_tls == null ? {} : {
    tls = [
      var.development_api_tls.certificate_secret_name, var.development_api_tls.certificate_secret_version,
      var.development_api_tls.private_key_secret_name, var.development_api_tls.private_key_secret_version
    ]
  })))
}

resource "azurerm_role_assignment" "development_registry_secret" {
  for_each = local.deploy_apps && local.development && var.development_registry != null ? toset(
    concat(["api", "web"], var.worker == null ? [] : ["worker"], var.migration == null ? [] : ["migration"])
  ) : toset([])
  scope                = local.registry_secret_scope
  role_definition_name = "Key Vault Secrets User"
  principal_id         = azurerm_user_assigned_identity.runtime[each.key].principal_id
}

resource "azurerm_role_assignment" "api_secrets" {
  for_each             = local.deploy_apps ? local.api_secret_names : {}
  scope                = "${azurerm_key_vault.main.id}/secrets/${each.value}"
  role_definition_name = "Key Vault Secrets User"
  principal_id         = azurerm_user_assigned_identity.runtime["api"].principal_id
}

resource "azurerm_role_assignment" "web_api_tls_trust" {
  count                = local.deploy_apps && var.development_api_tls != null ? 1 : 0
  scope                = "${azurerm_key_vault.main.id}/secrets/${var.development_api_tls.trust_secret_name}"
  role_definition_name = "Key Vault Secrets User"
  principal_id         = azurerm_user_assigned_identity.runtime["web"].principal_id
}

resource "azurerm_container_app" "api" {
  count                        = local.deploy_apps ? 1 : 0
  name                         = local.names.api_app
  resource_group_name          = local.workload_resource_group_name
  container_app_environment_id = local.container_apps_environment_id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.runtime["api"].id]
  }

  registry {
    server               = local.registry_server
    identity             = local.development ? null : azurerm_user_assigned_identity.runtime["api"].id
    username             = local.development && var.development_registry != null ? var.development_registry.username : null
    password_secret_name = local.development ? "registry-password" : null
  }

  dynamic "secret" {
    for_each = local.development && var.development_registry != null ? [1] : []
    content {
      name                = "registry-password"
      identity            = azurerm_user_assigned_identity.runtime["api"].id
      key_vault_secret_id = local.registry_secret_url
    }
  }

  dynamic "secret" {
    for_each = merge(
      var.iam == null ? {} : {
        database = "${azurerm_key_vault.main.vault_uri}secrets/${var.iam.database_secret_name}/${var.iam.database_secret_version}"
        auth0    = "${azurerm_key_vault.main.vault_uri}secrets/${var.iam.auth0_secret_name}/${var.iam.auth0_secret_version}"
      },
      var.managed_verification == null ? {} : {
        verification-auth0    = "${azurerm_key_vault.main.vault_uri}secrets/${var.managed_verification.auth0_secret_name}/${var.managed_verification.auth0_secret_version}"
        verification-sendgrid = "${azurerm_key_vault.main.vault_uri}secrets/${var.managed_verification.sendgrid_secret_name}/${var.managed_verification.sendgrid_secret_version}"
      },
      var.shared_rate_limiting == null ? {} : {
        rate-limit-hash = "${azurerm_key_vault.main.vault_uri}secrets/${var.shared_rate_limiting.hash_secret_name}/${var.shared_rate_limiting.hash_secret_version}"
      },
      var.enterprise_sso == null ? {} : {
        sso-auth0 = "${azurerm_key_vault.main.vault_uri}secrets/${var.enterprise_sso.secret_name}/${var.enterprise_sso.secret_version}"
      },
      var.development_api_tls == null ? {} : {
        tls-certificate = "${azurerm_key_vault.main.vault_uri}secrets/${var.development_api_tls.certificate_secret_name}/${var.development_api_tls.certificate_secret_version}"
        tls-private-key = "${azurerm_key_vault.main.vault_uri}secrets/${var.development_api_tls.private_key_secret_name}/${var.development_api_tls.private_key_secret_version}"
      }
    )
    content {
      name                = secret.key
      identity            = azurerm_user_assigned_identity.runtime["api"].id
      key_vault_secret_id = secret.value
    }
  }

  ingress {
    external_enabled           = false
    allow_insecure_connections = false
    target_port                = 8080
    exposed_port               = var.development_api_tls == null ? null : 8080
    transport                  = var.development_api_tls == null ? "http" : "tcp"
    traffic_weight {
      latest_revision = true
      percentage      = 100
    }
  }

  template {
    min_replicas = local.development ? 0 : 1
    max_replicas = local.development ? 10 : 4
    dynamic "volume" {
      for_each = var.development_api_tls == null ? [] : [1]
      content {
        name         = "api-tls"
        storage_type = "Secret"
      }
    }
    container {
      name   = "api"
      image  = var.app_images.api
      cpu    = 0.5
      memory = "1Gi"

      dynamic "env" {
        for_each = merge(
          {
            ASPNETCORE_URLS = var.development_api_tls != null ? "https://+:8080;http://+:8081" : (
              var.iam == null ? "http://+:8080" : "http://+:8080;http://+:8081"
            )
            Iam__Enabled                   = tostring(var.iam != null)
            API_SECRET_REFERENCES_REVISION = local.api_secret_revision
          },
          var.api_development_host_enabled ? {
            ASPNETCORE_ENVIRONMENT = "Development"
          } : {},
          var.iam == null ? {} : {
            Health__ManagementPort       = "8081"
            Iam__Issuer                  = var.iam.issuer
            Iam__Audience                = var.iam.audience
            Iam__Auth0ClientId           = var.iam.auth0_client_id
            Iam__TenantMfaClaimNamespace = var.iam.mfa_claim_namespace
            Iam__TenantMfaRequired       = tostring(var.iam.mfa_required)
            Iam__InvitationsEnabled      = tostring(var.invitation_delivery != null)
          },
          var.iam == null ? {} : (var.iam.trusted_proxy_network == null ? {} : {
            Iam__TrustedProxyNetworks__0 = var.iam.trusted_proxy_network
            Iam__ForwardLimit            = "1"
          }),
          var.development_api_tls == null ? {} : {
            Kestrel__Certificates__Default__Path    = "/tmp/identity-api-certificate.pem"
            Kestrel__Certificates__Default__KeyPath = "/tmp/identity-api-private-key.pem"
          },
          var.deletion_evidence_enabled ? {
            DeletionEvidence__Enabled                        = "true"
            DeletionEvidence__ServiceUri                     = "https://${azurerm_storage_account.images[0].name}.blob.core.windows.net/"
            DeletionEvidence__ContainerName                  = "deletion-evidence"
            DeletionEvidence__ControlContainerName           = "deletion-control"
            DeletionEvidence__ProviderResponsesContainerName = "deletion-provider-responses"
            DeletionEvidence__ManagedIdentityClientId        = azurerm_user_assigned_identity.runtime["api"].client_id
            DeletionEvidence__MinimumRetentionDays           = tostring(var.deletion_evidence_retention_days)
          } : {},
          var.iam == null ? {} : (var.iam.auth0_management_issuer == null ? {} : {
            Iam__Auth0ManagementIssuer = var.iam.auth0_management_issuer
          }),
          var.iam == null ? {} : (var.iam.auth0_invitation_connection == null ? {} : {
            Iam__Auth0InvitationConnection = var.iam.auth0_invitation_connection
          }),
          local.api_encryption_secret_name == null ? {} : {
            Iam__KeyVaultUri                     = azurerm_key_vault.main.vault_uri
            Iam__KeyVaultManagedIdentityClientId = azurerm_user_assigned_identity.runtime["api"].client_id
            Iam__KeyVaultInvitationKeySecretName = local.api_encryption_secret_name
          },
          var.managed_verification == null ? {} : {
            Iam__ManagedVerificationEnabled = "true"
            Iam__VerificationSpaOrigin      = var.managed_verification.spa_origin
            Iam__VerificationSenderEmail    = var.managed_verification.sender_email
            Iam__VerificationTemplateId     = var.managed_verification.sendgrid_template_id
            Iam__VerificationAuth0ClientId  = var.managed_verification.auth0_client_id
          },
          var.shared_rate_limiting == null ? {} : {
            Iam__SharedRateLimitingEnabled        = "true"
            Iam__AnonymousPermitLimit             = tostring(var.shared_rate_limiting.anonymous_limit)
            Iam__AuthenticatedPermitLimit         = tostring(var.shared_rate_limiting.authenticated_limit)
            Iam__MutationAnonymousPermitLimit     = tostring(var.shared_rate_limiting.mutation_anonymous_limit)
            Iam__MutationAuthenticatedPermitLimit = tostring(var.shared_rate_limiting.mutation_authenticated_limit)
            Iam__ReadAnonymousPermitLimit         = tostring(var.shared_rate_limiting.read_anonymous_limit)
            Iam__ReadAuthenticatedPermitLimit     = tostring(var.shared_rate_limiting.read_authenticated_limit)
            Iam__SharedGlobalPermitLimit          = tostring(var.shared_rate_limiting.global_limit)
          },
          var.enterprise_sso == null ? {} : {
            Iam__EnterpriseSsoEnabled  = "true"
            Iam__EnterpriseSsoClientId = var.enterprise_sso.client_id
          },
          var.enterprise_sso == null ? {} : (var.enterprise_sso.setup == null ? {} : {
            Iam__EnterpriseSsoSetupEnabled = "true"
            Iam__EnterpriseSsoProfileId    = var.enterprise_sso.setup.profile_id
            Iam__EnterpriseSsoSpaClientId  = var.enterprise_sso.setup.spa_client_id
          }),
          var.image_uploads_enabled && var.image_storage_enabled ? {
            Images__Enabled                 = "true"
            Images__ServiceUri              = "https://${azurerm_storage_account.images[0].name}.blob.core.windows.net/"
            Images__ManagedIdentityClientId = azurerm_user_assigned_identity.runtime["api"].client_id
          } : {},
          var.iam == null ? {} : {
            for index, client_id in var.iam.allowed_client_ids : "Iam__TenantMfaAllowedClients__${index}" => client_id
          },
          var.iam == null ? {} : {
            for index, origin in var.iam.cors_origins : "Iam__CorsOrigins__${index}" => origin
          }
        )
        content {
          name  = env.key
          value = env.value
        }
      }

      dynamic "env" {
        for_each = merge(
          var.iam == null ? {} : {
            ConnectionStrings__Identity = "database"
            Iam__Auth0ClientSecret      = "auth0"
          },
          var.managed_verification == null ? {} : {
            Iam__VerificationAuth0ClientSecret = "verification-auth0"
            Iam__VerificationSendGridApiKey    = "verification-sendgrid"
          },
          var.shared_rate_limiting == null ? {} : {
            Iam__SharedRateLimitHashKey = "rate-limit-hash"
          },
          var.enterprise_sso == null ? {} : {
            Iam__EnterpriseSsoClientSecret = "sso-auth0"
          }
        )
        content {
          name        = env.key
          secret_name = env.value
        }
      }

      dynamic "volume_mounts" {
        for_each = var.development_api_tls == null ? {} : {
          tls-certificate = "/tmp/identity-api-certificate.pem"
          tls-private-key = "/tmp/identity-api-private-key.pem"
        }
        content {
          name     = "api-tls"
          path     = volume_mounts.value
          sub_path = volume_mounts.key
        }
      }

      dynamic "liveness_probe" {
        for_each = var.iam == null ? [] : [1]
        content {
          transport        = var.development_api_tls != null && var.api_development_host_enabled ? "HTTPS" : "HTTP"
          port             = var.development_api_tls != null && var.api_development_host_enabled ? 8080 : 8081
          path             = "/alive"
          initial_delay    = 10
          interval_seconds = 10
          timeout          = 5
        }
      }
      dynamic "readiness_probe" {
        for_each = var.iam == null ? [] : [1]
        content {
          transport        = var.development_api_tls != null && var.api_development_host_enabled ? "HTTPS" : "HTTP"
          port             = var.development_api_tls != null && var.api_development_host_enabled ? 8080 : 8081
          path             = "/health"
          initial_delay    = 10
          interval_seconds = 10
          timeout          = 5
        }
      }
    }
  }

  lifecycle {
    precondition {
      condition = var.iam == null ? var.development_api_tls == null : (
        (var.development_api_tls == null) == (var.iam.trusted_proxy_network != null)
      )
      error_message = "IAM requires either a trusted HTTP ingress proxy or development TCP TLS, but not both."
    }
    precondition {
      condition     = var.iam == null ? true : (var.iam.mfa_required || var.api_development_host_enabled)
      error_message = "Disabling Identity tenant MFA requires explicitly enabling the development API host."
    }
    precondition {
      condition     = !local.development || var.development_registry != null
      error_message = "Development workloads require an external registry and versioned password secret reference."
    }
    precondition {
      condition     = startswith(var.app_images.api, "${local.registry_server}/")
      error_message = "The API image must come from the configured registry."
    }
    precondition {
      condition     = !var.image_uploads_enabled || (var.image_storage_enabled && var.iam != null)
      error_message = "Image uploads require provisioned image storage and IAM."
    }
  }

  depends_on = [
    azurerm_private_endpoint.production,
    azurerm_role_assignment.development_registry_secret,
    azurerm_role_assignment.api_secrets,
    azurerm_role_assignment.invitation_key,
    azurerm_role_assignment.registry_pull,
    azurerm_role_assignment.image_storage_api
  ]
}

resource "azurerm_container_app" "web" {
  count                        = local.deploy_apps ? 1 : 0
  name                         = local.names.web_app
  resource_group_name          = local.workload_resource_group_name
  container_app_environment_id = local.container_apps_environment_id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.runtime["web"].id]
  }
  registry {
    server               = local.registry_server
    identity             = local.development ? null : azurerm_user_assigned_identity.runtime["web"].id
    username             = local.development && var.development_registry != null ? var.development_registry.username : null
    password_secret_name = local.development ? "registry-password" : null
  }
  dynamic "secret" {
    for_each = local.development && var.development_registry != null ? [1] : []
    content {
      name                = "registry-password"
      identity            = azurerm_user_assigned_identity.runtime["web"].id
      key_vault_secret_id = local.registry_secret_url
    }
  }
  dynamic "secret" {
    for_each = var.development_api_tls == null ? [] : [1]
    content {
      name                = "api-tls-trust"
      identity            = azurerm_user_assigned_identity.runtime["web"].id
      key_vault_secret_id = "${azurerm_key_vault.main.vault_uri}secrets/${var.development_api_tls.trust_secret_name}/${var.development_api_tls.trust_secret_version}"
    }
  }
  ingress {
    external_enabled           = true
    allow_insecure_connections = false
    target_port                = 8080
    transport                  = "http"
    traffic_weight {
      latest_revision = true
      percentage      = 100
    }
  }
  template {
    min_replicas = local.development ? 0 : 1
    max_replicas = local.development ? 10 : 4
    dynamic "volume" {
      for_each = var.development_api_tls == null ? [] : [1]
      content {
        name         = "api-tls-trust"
        storage_type = "Secret"
      }
    }
    container {
      name   = "web"
      image  = var.app_images.web
      cpu    = local.development ? 0.25 : 0.5
      memory = local.development ? "0.5Gi" : "1Gi"
      env {
        name  = "API_UPSTREAM"
        value = var.development_api_tls == null ? azurerm_container_app.api[0].ingress[0].fqdn : "${azurerm_container_app.api[0].name}:8080"
      }
      env {
        name  = "API_FORWARDED_FOR_HEADER"
        value = "\"\""
      }
      dynamic "env" {
        for_each = var.development_api_tls == null ? {} : {
          API_UPSTREAM_CA_FILE = "/tmp/identity-api-ca.pem"
          API_TLS_SECRET_REFERENCES_REVISION = sha256(jsonencode([
            var.development_api_tls.trust_secret_name, var.development_api_tls.trust_secret_version
          ]))
        }
        content {
          name  = env.key
          value = env.value
        }
      }
      dynamic "volume_mounts" {
        for_each = var.development_api_tls == null ? [] : [1]
        content {
          name     = "api-tls-trust"
          path     = "/tmp/identity-api-ca.pem"
          sub_path = "api-tls-trust"
        }
      }
      dynamic "env" {
        for_each = var.billing_api_upstream == null ? {} : {
          BILLING_PROXY_ENABLED = "true"
          BILLING_API_UPSTREAM  = var.billing_api_upstream
        }
        content {
          name  = env.key
          value = env.value
        }
      }
    }
  }
  lifecycle {
    precondition {
      condition     = !local.development || var.development_registry != null
      error_message = "Development workloads require an external registry and versioned password secret reference."
    }
    precondition {
      condition     = startswith(var.app_images.web, "${local.registry_server}/")
      error_message = "The web image must come from the configured registry."
    }
  }
  depends_on = [
    azurerm_private_endpoint.production,
    azurerm_role_assignment.development_registry_secret,
    azurerm_role_assignment.web_api_tls_trust,
    azurerm_role_assignment.registry_pull
  ]
}

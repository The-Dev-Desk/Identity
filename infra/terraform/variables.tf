variable "subscription_id" {
  description = "Azure subscription to manage. Supply privately, not in committed variable files."
  type        = string
}

variable "environment" {
  description = "Deployment environment. Use a separate state for each environment."
  type        = string

  validation {
    condition     = contains(["development", "production"], var.environment)
    error_message = "Environment must be development or production."
  }
}

variable "development_capacity_mode" {
  description = "Development worker capacity: testing runs configured work; idle scales the worker to zero."
  type        = string
  default     = "testing"

  validation {
    condition     = contains(["testing", "idle"], var.development_capacity_mode) && (var.environment == "development" || var.development_capacity_mode == "testing")
    error_message = "Capacity mode must be testing or idle, and idle is development-only."
  }
}

variable "database_name" {
  description = "Database name; use the existing name when adopting a database."
  type        = string
}

variable "adopt_existing_development_database" {
  description = "Import an existing development database without managing its configuration. Review ownership and the complete plan before applying."
  type        = bool
  default     = false

  validation {
    condition     = !var.adopt_existing_development_database || var.environment == "development"
    error_message = "Existing database adoption is supported only in development."
  }

  validation {
    condition = !var.adopt_existing_development_database || (
      length(trimspace(var.database_name)) > 0 &&
      var.database_name == trimspace(var.database_name) &&
      !strcontains(var.database_name, "/")
    )
    error_message = "Database adoption requires a nonempty database name without surrounding whitespace or slashes."
  }
}

variable "location" {
  description = "Azure region of the SQL server."
  type        = string
}

variable "resource_group_name" {
  description = "Name of the existing resource group."
  type        = string
}

variable "external_development_foundation" {
  description = "Optional separately managed development workspace, Key Vault, and SQL server. Their lifecycle and vault networking remain outside this root."
  type = object({
    workspace_id  = string
    key_vault_id  = string
    sql_server_id = string
  })
  default = null

  validation {
    condition = var.external_development_foundation == null ? true : (
      var.environment == "development" &&
      alltrue([
        for item in [
          { id = var.external_development_foundation.workspace_id, kind = "microsoft\\.operationalinsights/workspaces" },
          { id = var.external_development_foundation.key_vault_id, kind = "microsoft\\.keyvault/vaults" },
          { id = var.external_development_foundation.sql_server_id, kind = "microsoft\\.sql/servers" }
        ] :
        can(regex("(?i)^/subscriptions/[^/]+/resourcegroups/[^/]+/providers/${item.kind}/[^/]+$", item.id)) &&
        try(lower(split("/", item.id)[2]) == lower(var.subscription_id), false)
      ])
    )
    error_message = "The external development foundation must contain workspace, vault, and SQL server IDs in the configured subscription."
  }
}

variable "manage_external_development_sql_network_rule" {
  description = "Manage the SQL subnet rule when using an external development foundation. Set false only when another root owns the rule."
  type        = bool
  default     = true
}

variable "external_container_apps_environment_id" {
  description = "Optional separately managed Container Apps environment ID for development. Null keeps the Identity-managed environment."
  type        = string
  default     = null

  validation {
    condition = var.external_container_apps_environment_id == null ? true : (
      var.environment == "development" &&
      can(regex("(?i)^/subscriptions/[^/]+/resourcegroups/[^/]+/providers/microsoft\\.app/managedenvironments/[^/]+$", var.external_container_apps_environment_id)) &&
      try(lower(split("/", var.external_container_apps_environment_id)[2]) == lower(var.subscription_id), false)
    )
    error_message = "The external environment must be a development Container Apps environment in the configured subscription."
  }
}

variable "workload_resource_group_name" {
  description = "Optional development resource group for the API, web, worker, and migration job. Null uses resource_group_name."
  type        = string
  default     = null

  validation {
    condition = var.workload_resource_group_name == null ? true : (
      var.environment == "development" &&
      var.external_container_apps_environment_id != null &&
      can(regex("^[A-Za-z0-9_.()-]{1,90}$", var.workload_resource_group_name)) &&
      !endswith(var.workload_resource_group_name, ".") &&
      try(lower(split("/", var.external_container_apps_environment_id)[4]) == lower(var.workload_resource_group_name), false)
    )
    error_message = "The workload resource group must match the external development environment's resource group."
  }
}

variable "billing_api_upstream" {
  description = "Optional Billing API DNS hostname and port for the web proxy. Null leaves the proxy disabled."
  type        = string
  default     = null

  validation {
    condition = var.billing_api_upstream == null ? true : (
      length(split(":", var.billing_api_upstream)) <= 2 &&
      length(split(":", var.billing_api_upstream)[0]) <= 253 &&
      can(regex("^([a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\\.)+[a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?$", split(":", var.billing_api_upstream)[0])) &&
      (length(split(":", var.billing_api_upstream)) == 1 ? true : (
        can(regex("^[0-9]{1,5}$", split(":", var.billing_api_upstream)[1])) &&
        try(tonumber(split(":", var.billing_api_upstream)[1]) >= 1 && tonumber(split(":", var.billing_api_upstream)[1]) <= 65535, false)
      ))
    )
    error_message = "Billing upstream must be a DNS hostname with an optional port from 1 to 65535."
  }
}

variable "api_development_host_enabled" {
  description = "Explicitly run the Identity API in Development mode; required when development IAM tenant MFA is disabled."
  type        = bool
  default     = false

  validation {
    condition     = !var.api_development_host_enabled || var.environment == "development"
    error_message = "The API Development host is permitted only in the development environment."
  }
}

variable "development_api_tls" {
  description = "Optional development-only internal TCP TLS using separate versioned certificate, key, and web trust secrets."
  type = object({
    certificate_secret_name    = string
    certificate_secret_version = string
    private_key_secret_name    = string
    private_key_secret_version = string
    trust_secret_name          = string
    trust_secret_version       = string
  })
  default = null

  validation {
    condition = var.development_api_tls == null ? true : (
      var.environment == "development" &&
      alltrue([
        for name in [
          var.development_api_tls.certificate_secret_name,
          var.development_api_tls.private_key_secret_name,
          var.development_api_tls.trust_secret_name
        ] : can(regex("^[a-zA-Z0-9-]{1,127}$", name))
      ]) &&
      alltrue([
        for version in [
          var.development_api_tls.certificate_secret_version,
          var.development_api_tls.private_key_secret_version,
          var.development_api_tls.trust_secret_version
        ] : can(regex("^[a-fA-F0-9]{32}$", version))
      ]) &&
      length(toset([
        lower(var.development_api_tls.certificate_secret_name),
        lower(var.development_api_tls.private_key_secret_name),
        lower(var.development_api_tls.trust_secret_name)
      ])) == 3 &&
      alltrue([
        for name in [
          var.iam == null ? "" : var.iam.database_secret_name,
          var.iam == null ? "" : var.iam.auth0_secret_name,
          var.worker == null ? "" : var.worker.database_secret_name,
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.database_secret_name),
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.auth0_secret_name),
          var.invitation_delivery == null ? "" : var.invitation_delivery.encryption_secret_name,
          var.invitation_delivery == null ? "" : var.invitation_delivery.sendgrid_secret_name,
          var.managed_verification == null ? "" : var.managed_verification.auth0_secret_name,
          var.managed_verification == null ? "" : var.managed_verification.sendgrid_secret_name,
          var.enterprise_sso == null ? "" : var.enterprise_sso.secret_name,
          var.shared_rate_limiting == null ? "" : var.shared_rate_limiting.hash_secret_name,
          var.development_registry == null ? "" : var.development_registry.password_secret_name,
          var.migration == null ? "" : var.migration.connection_secret_name
          ] : !contains([
            lower(var.development_api_tls.certificate_secret_name),
            lower(var.development_api_tls.private_key_secret_name),
            lower(var.development_api_tls.trust_secret_name)
        ], lower(name))
      ])
    )
    error_message = "Development API TLS requires three distinct versioned secrets, separate from other workload secrets."
  }
}

variable "company_prefix" {
  description = "Short lowercase alphanumeric organization prefix for Azure resource names."
  type        = string

  validation {
    condition     = can(regex("^[a-z][a-z0-9]{1,7}$", var.company_prefix))
    error_message = "The company prefix must start with a lowercase letter and contain 2-8 lowercase letters or digits."
  }
}

variable "unique_suffix" {
  description = "Lowercase alphanumeric suffix to make globally scoped Azure names unique."
  type        = string

  validation {
    condition     = can(regex("^[a-z0-9]{4,8}$", var.unique_suffix))
    error_message = "The unique suffix must contain 4-8 lowercase letters or digits."
  }

  validation {
    condition     = length(var.company_prefix) + length(var.unique_suffix) <= 14
    error_message = "The company prefix and suffix must total at most 14 characters for the Key Vault name."
  }
}

variable "resource_names" {
  description = "Optional per-resource name overrides, for example when adopting existing resources."
  type        = map(string)
  default     = {}

  validation {
    condition = alltrue([
      for key, value in var.resource_names :
      contains(["workspace", "insights", "vault", "database", "environment", "registry", "image_storage", "api", "web", "worker", "provider", "migration", "api_app", "web_app", "worker_app", "migration_job", "sql_network_rule"], key) && length(trimspace(value)) > 0
    ])
    error_message = "Resource name overrides must use supported keys and nonempty names."
  }
}

variable "image_storage_enabled" {
  description = "Provision private blob storage for profile and organization images."
  type        = bool
  default     = false
}

variable "image_blob_point_in_time_restore_enabled" {
  description = "Opt in to block blob point-in-time restore after reviewing its retention, cost, and recovery limitations."
  type        = bool
  default     = false

  validation {
    condition     = !var.image_blob_point_in_time_restore_enabled || var.image_storage_enabled
    error_message = "Blob point-in-time restore requires image_storage_enabled."
  }
}

variable "deletion_evidence_enabled" {
  description = "Provision private, locked deletion and operator-controlled evidence containers when image storage is explicitly enabled."
  type        = bool
  default     = false

  validation {
    condition = !var.deletion_evidence_enabled || (
      var.image_storage_enabled && var.iam != null && var.worker != null &&
      var.deletion_evidence_operator_object_id != null &&
      can(regex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
      var.deletion_evidence_operator_object_id))
    )
    error_message = "Deletion evidence requires image storage, IAM, worker configuration, and a valid operator object ID. Enabling image storage may provision an account and private endpoint."
  }
}

variable "deletion_evidence_operator_object_id" {
  description = "Entra object ID granted scoped Blob access for explicit legal-hold operator commands; required when deletion evidence is enabled."
  type        = string
  default     = null
}

variable "deletion_evidence_retention_days" {
  description = "Explicit retention period for immutable deletion evidence; production requires at least 120 days and longer periods remain configurable."
  type        = number
  default     = null

  validation {
    condition = var.deletion_evidence_retention_days == null ? !var.deletion_evidence_enabled : (
      var.deletion_evidence_retention_days != null &&
      var.deletion_evidence_retention_days == floor(var.deletion_evidence_retention_days) &&
      var.deletion_evidence_retention_days >= 120 &&
      var.deletion_evidence_retention_days <= 2555
    )
    error_message = "Enabled deletion evidence requires an explicit retention; any configured value must be a whole number from 120 to 2555 days."
  }
}

variable "image_uploads_enabled" {
  description = "Enable API image operations after storage and the database migration are ready."
  type        = bool
  default     = false
}

variable "container_apps_subnet_id" {
  description = "Existing subnet for the Container Apps environment; development must enable SQL and Key Vault service endpoints."
  type        = string
}

variable "private_endpoint_subnet_id" {
  description = "Existing private endpoint subnet; required for production."
  type        = string
  default     = null
}

variable "private_dns_zone_ids" {
  description = "Existing linked production private DNS zone IDs, keyed by sql, vault, registry, and blob when image storage is enabled."
  type        = map(string)
  default     = {}
}

variable "database_admin_name" {
  description = "Display name of the Microsoft Entra SQL administrator."
  type        = string
}

variable "database_admin_object_id" {
  description = "Object ID of the Microsoft Entra SQL administrator."
  type        = string
}

variable "development_vault_ip_rules" {
  description = "Explicit trusted public IP addresses or CIDRs allowed to access the development vault."
  type        = set(string)
  default     = []
}

variable "app_images" {
  description = "Immutable application image references and, when needed, a migration image. Null omits workloads and plans deletion of any already managed workloads."
  type = object({
    api       = string
    web       = string
    worker    = string
    migration = optional(string)
  })
  default = null

  validation {
    condition = var.app_images == null ? true : alltrue([
      for image in values(var.app_images) : image == null ? true : can(regex("^[a-zA-Z0-9.-]+(/[a-z0-9._-]+)+@sha256:[a-f0-9]{64}$", image))
    ])
    error_message = "Application images must be immutable references ending in a lowercase SHA-256 digest."
  }

}

variable "development_migration_image" {
  description = "Immutable migration image for a development migration job without application workloads. Null keeps the normal app_images migration image."
  type        = string
  default     = null

  validation {
    condition = var.development_migration_image == null ? true : (
      var.environment == "development" &&
      var.app_images == null &&
      can(regex("^[a-zA-Z0-9.-]+(/[a-z0-9._-]+)+@sha256:[a-f0-9]{64}$", var.development_migration_image))
    )
    error_message = "A standalone migration image requires development, a migration configuration, no application images, and an immutable SHA-256 reference."
  }
}

variable "worker" {
  description = "Optional worker configuration. Set all processing flags false to keep it idle."
  type = object({
    database_secret_name    = string
    database_secret_version = string
    maintenance_enabled     = optional(bool, false)
    monitoring_enabled      = optional(bool, false)
    provider_logs = optional(object({
      database_secret_name    = string
      database_secret_version = string
      auth0_secret_name       = string
      auth0_secret_version    = string
      issuer                  = string
      management_issuer       = optional(string)
      client_id               = string
      initial_log_id          = string
    }))
  })
  default = null

  validation {
    condition = var.worker == null ? true : (
      var.app_images != null &&
      can(regex("^[a-zA-Z0-9-]+$", var.worker.database_secret_name)) &&
      can(regex("^[a-fA-F0-9]{32}$", var.worker.database_secret_version)) &&
      (var.iam == null ? true : (
        lower(var.worker.database_secret_name) != lower(var.iam.database_secret_name) &&
        lower(var.worker.database_secret_name) != lower(var.iam.auth0_secret_name)
      )) &&
      (var.development_registry == null ? true : lower(var.worker.database_secret_name) != lower(var.development_registry.password_secret_name)) &&
      (var.worker.provider_logs == null ? true : (
        can(regex("^[a-zA-Z0-9-]+$", var.worker.provider_logs.database_secret_name)) &&
        can(regex("^[a-fA-F0-9]{32}$", var.worker.provider_logs.database_secret_version)) &&
        can(regex("^[a-zA-Z0-9-]+$", var.worker.provider_logs.auth0_secret_name)) &&
        can(regex("^[a-fA-F0-9]{32}$", var.worker.provider_logs.auth0_secret_version)) &&
        can(regex("^https://[a-zA-Z0-9.-]+(:[0-9]{1,5})?/$", var.worker.provider_logs.issuer)) &&
        (var.worker.provider_logs.management_issuer == null ? true : (
          can(regex("^https://[a-zA-Z0-9.-]+(:[0-9]{1,5})?/$", var.worker.provider_logs.management_issuer))
        )) &&
        length(trimspace(var.worker.provider_logs.client_id)) > 0 &&
        length(trimspace(var.worker.provider_logs.initial_log_id)) > 0 &&
        !contains([
          lower(var.worker.database_secret_name),
          var.iam == null ? "" : lower(var.iam.database_secret_name),
          var.iam == null ? "" : lower(var.iam.auth0_secret_name),
          var.development_registry == null ? "" : lower(var.development_registry.password_secret_name)
        ], lower(var.worker.provider_logs.database_secret_name)) &&
        !contains([
          lower(var.worker.database_secret_name),
          lower(var.worker.provider_logs.database_secret_name),
          var.iam == null ? "" : lower(var.iam.database_secret_name),
          var.iam == null ? "" : lower(var.iam.auth0_secret_name),
          var.development_registry == null ? "" : lower(var.development_registry.password_secret_name)
        ], lower(var.worker.provider_logs.auth0_secret_name))
      ))
    )
    error_message = "The worker requires images and its own distinct, versioned database connection secret."
  }
}

variable "invitation_delivery" {
  description = "Optional invitation configuration. Null disables invitations; delivery can be paused independently."
  type = object({
    encryption_secret_name  = string
    sendgrid_secret_name    = string
    sendgrid_secret_version = string
    sender_email            = string
    sendgrid_template_id    = string
    acceptance_uri          = string
    delivery_enabled        = optional(bool, true)
  })
  default = null

  validation {
    condition = var.invitation_delivery == null ? true : (
      var.iam != null &&
      var.worker != null &&
      var.app_images != null &&
      can(regex("^[a-zA-Z0-9-]+$", var.invitation_delivery.encryption_secret_name)) &&
      can(regex("^[a-zA-Z0-9-]+$", var.invitation_delivery.sendgrid_secret_name)) &&
      can(regex("^[a-fA-F0-9]{32}$", var.invitation_delivery.sendgrid_secret_version)) &&
      can(regex("^[^@\\s]+@[^@\\s]+$", var.invitation_delivery.sender_email)) &&
      can(regex("^d-[a-fA-F0-9]{1,126}$", var.invitation_delivery.sendgrid_template_id)) &&
      can(regex("^https://[a-zA-Z0-9.-]+(:[0-9]{1,5})?(/[^?#]*)?$", var.invitation_delivery.acceptance_uri)) &&
      length(toset([
        for name in [
          var.worker == null ? "" : var.worker.database_secret_name,
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.database_secret_name),
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.auth0_secret_name),
          var.invitation_delivery.encryption_secret_name,
          var.invitation_delivery.sendgrid_secret_name,
          var.iam == null ? "" : var.iam.database_secret_name,
          var.iam == null ? "" : var.iam.auth0_secret_name,
          var.development_registry == null ? "" : var.development_registry.password_secret_name
        ] : lower(name) if name != ""
      ])) == 5 + (var.development_registry == null ? 0 : 1) + (var.worker == null ? 0 : (var.worker.provider_logs == null ? 0 : 2))
    )
    error_message = "Invitation delivery requires IAM, images, distinct secret names and versions, a sender, a SendGrid dynamic template ID, and an HTTPS acceptance URL."
  }
}

variable "enterprise_sso" {
  description = "Optional experimental SSO isolation and ticket recovery; setup remains off unless its settings are provided."
  type = object({
    client_id      = string
    secret_name    = string
    secret_version = string
    setup = optional(object({
      profile_id    = string
      spa_client_id = string
    }))
  })
  default = null

  validation {
    condition = var.enterprise_sso == null ? true : (
      var.iam != null &&
      var.invitation_delivery != null &&
      var.app_images != null &&
      (var.iam == null ? false : (
        var.iam.auth0_invitation_connection != null &&
        var.enterprise_sso.client_id != var.iam.auth0_client_id
      )) &&
      length(trimspace(var.enterprise_sso.client_id)) > 0 &&
      can(regex("^[a-zA-Z0-9-]{1,127}$", var.enterprise_sso.secret_name)) &&
      can(regex("^[a-fA-F0-9]{32}$", var.enterprise_sso.secret_version)) &&
      (var.enterprise_sso.setup == null ? true : (
        length(trimspace(var.enterprise_sso.setup.profile_id)) > 0 &&
        (var.iam == null ? false : contains(var.iam.allowed_client_ids, var.enterprise_sso.setup.spa_client_id))
      )) &&
      (var.managed_verification == null ? true : var.enterprise_sso.client_id != var.managed_verification.auth0_client_id) &&
      (var.worker == null ? true : (var.worker.provider_logs == null ? true : (
        var.enterprise_sso.client_id != var.worker.provider_logs.client_id
      ))) &&
      !contains([
        for name in [
          var.iam == null ? "" : var.iam.database_secret_name,
          var.iam == null ? "" : var.iam.auth0_secret_name,
          var.worker == null ? "" : var.worker.database_secret_name,
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.database_secret_name),
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.auth0_secret_name),
          var.invitation_delivery == null ? "" : var.invitation_delivery.encryption_secret_name,
          var.invitation_delivery == null ? "" : var.invitation_delivery.sendgrid_secret_name,
          var.managed_verification == null ? "" : var.managed_verification.encryption_secret_name,
          var.managed_verification == null ? "" : var.managed_verification.auth0_secret_name,
          var.managed_verification == null ? "" : var.managed_verification.sendgrid_secret_name,
          var.shared_rate_limiting == null ? "" : var.shared_rate_limiting.hash_secret_name,
          var.development_registry == null ? "" : var.development_registry.password_secret_name,
          var.migration == null ? "" : var.migration.connection_secret_name
        ] : lower(name)
      ], lower(var.enterprise_sso.secret_name))
    )
    error_message = "Enterprise SSO requires IAM, invitations, an Auth0 database connection, a distinct versioned management credential, and an allowed SPA client for setup."
  }
}

variable "shared_rate_limiting" {
  description = "Optional shared SQL rate limiter and versioned Key Vault hash-key reference. Null leaves per-replica limits in place."
  type = object({
    hash_secret_name             = string
    hash_secret_version          = string
    anonymous_limit              = optional(number, 10)
    authenticated_limit          = optional(number, 20)
    mutation_anonymous_limit     = optional(number, 10)
    mutation_authenticated_limit = optional(number, 20)
    read_anonymous_limit         = optional(number, 10)
    read_authenticated_limit     = optional(number, 120)
    global_limit                 = optional(number, 1000)
  })
  default = null

  validation {
    condition = var.shared_rate_limiting == null ? true : (
      var.iam != null &&
      var.app_images != null &&
      can(regex("^[a-zA-Z0-9-]{1,127}$", var.shared_rate_limiting.hash_secret_name)) &&
      can(regex("^[a-fA-F0-9]{32}$", var.shared_rate_limiting.hash_secret_version)) &&
      alltrue([
        for limit in [
          var.shared_rate_limiting.anonymous_limit,
          var.shared_rate_limiting.authenticated_limit,
          var.shared_rate_limiting.mutation_anonymous_limit,
          var.shared_rate_limiting.mutation_authenticated_limit,
          var.shared_rate_limiting.read_anonymous_limit,
          var.shared_rate_limiting.read_authenticated_limit,
          var.shared_rate_limiting.global_limit
        ] : limit >= 1 && limit <= 10000 && floor(limit) == limit
      ]) &&
      !contains([
        for name in [
          var.iam == null ? "" : var.iam.database_secret_name,
          var.iam == null ? "" : var.iam.auth0_secret_name,
          var.worker == null ? "" : var.worker.database_secret_name,
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.database_secret_name),
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.auth0_secret_name),
          var.invitation_delivery == null ? "" : var.invitation_delivery.encryption_secret_name,
          var.invitation_delivery == null ? "" : var.invitation_delivery.sendgrid_secret_name,
          var.managed_verification == null ? "" : var.managed_verification.encryption_secret_name,
          var.managed_verification == null ? "" : var.managed_verification.auth0_secret_name,
          var.managed_verification == null ? "" : var.managed_verification.sendgrid_secret_name,
          var.development_registry == null ? "" : var.development_registry.password_secret_name,
          var.migration == null ? "" : var.migration.connection_secret_name
        ] : lower(name)
      ], lower(var.shared_rate_limiting.hash_secret_name))
    )
    error_message = "Shared rate limiting requires IAM, images, a distinct versioned hash-key secret, and whole-number limits from 1 to 10000."
  }
}

variable "managed_verification" {
  description = "Optional managed verification configuration using existing Key Vault secrets. Null leaves the flow disabled."
  type = object({
    encryption_secret_name  = string
    auth0_client_id         = string
    auth0_secret_name       = string
    auth0_secret_version    = string
    sendgrid_secret_name    = string
    sendgrid_secret_version = string
    sender_email            = string
    sendgrid_template_id    = string
    spa_origin              = string
  })
  default = null

  validation {
    condition = var.managed_verification == null ? true : (
      var.iam != null &&
      var.app_images != null &&
      (var.environment != "production" ? true : (
        var.worker == null ? false : var.worker.maintenance_enabled
      )) &&
      can(regex("^[a-zA-Z0-9-]{1,127}$", var.managed_verification.encryption_secret_name)) &&
      can(regex("^[a-zA-Z0-9-]{1,127}$", var.managed_verification.auth0_secret_name)) &&
      can(regex("^[a-fA-F0-9]{32}$", var.managed_verification.auth0_secret_version)) &&
      can(regex("^[a-zA-Z0-9-]{1,127}$", var.managed_verification.sendgrid_secret_name)) &&
      can(regex("^[a-fA-F0-9]{32}$", var.managed_verification.sendgrid_secret_version)) &&
      length(trimspace(var.managed_verification.auth0_client_id)) > 0 &&
      (var.iam == null ? false : var.managed_verification.auth0_client_id != var.iam.auth0_client_id) &&
      (var.worker == null ? true : (var.worker.provider_logs == null ? true : (
        var.managed_verification.auth0_client_id != var.worker.provider_logs.client_id
      ))) &&
      can(regex("^[^@\\s<>]+@[^@\\s<>]+$", var.managed_verification.sender_email)) &&
      length(var.managed_verification.sender_email) <= 320 &&
      can(regex("^d-[a-fA-F0-9]{1,126}$", var.managed_verification.sendgrid_template_id)) &&
      can(regex("^https://[a-zA-Z0-9]([a-zA-Z0-9.-]*[a-zA-Z0-9])?(:[0-9]{1,5})?/?$", var.managed_verification.spa_origin)) &&
      try(tonumber(regex(":([0-9]+)", var.managed_verification.spa_origin)[0]), 443) <= 65535 &&
      (var.invitation_delivery == null ? true : (
        lower(var.managed_verification.encryption_secret_name) == lower(var.invitation_delivery.encryption_secret_name)
      )) &&
      length(toset([
        for name in [
          var.managed_verification.encryption_secret_name,
          var.managed_verification.auth0_secret_name,
          var.managed_verification.sendgrid_secret_name,
          var.iam == null ? "" : var.iam.database_secret_name,
          var.iam == null ? "" : var.iam.auth0_secret_name,
          var.worker == null ? "" : var.worker.database_secret_name,
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.database_secret_name),
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.auth0_secret_name),
          var.invitation_delivery == null ? "" : var.invitation_delivery.sendgrid_secret_name,
          var.development_registry == null ? "" : var.development_registry.password_secret_name,
          var.migration == null ? "" : var.migration.connection_secret_name
        ] : lower(name) if name != ""
      ])) == 3 + (var.iam == null ? 0 : 2) +
      (var.worker == null ? 0 : 1 + (var.worker.provider_logs == null ? 0 : 2)) +
      (var.invitation_delivery == null ? 0 : 1) +
      (var.development_registry == null ? 0 : 1) + (var.migration == null ? 0 : 1)
    )
    error_message = "Managed verification requires IAM, images, production worker maintenance, a distinct ticket client and secret-scoped credentials, a valid HTTPS SPA origin, and the same encryption key as invitations when enabled."
  }
}

variable "development_registry" {
  description = "External development registry and a versioned Key Vault secret containing its password. Secret values are never inputs."
  type = object({
    server                  = string
    username                = string
    password_secret_name    = string
    password_secret_version = string
  })
  default = null

  validation {
    condition = var.development_registry == null ? true : (
      can(regex("^[a-zA-Z0-9.-]+$", var.development_registry.server)) &&
      length(trimspace(var.development_registry.username)) > 0 &&
      can(regex("^[a-zA-Z0-9-]+$", var.development_registry.password_secret_name)) &&
      can(regex("^[a-fA-F0-9]{32}$", var.development_registry.password_secret_version))
    )
    error_message = "The development registry requires a hostname, username, secret name, and explicit 32-character secret version."
  }

}

variable "iam" {
  description = "Optional API identity configuration. HTTP ingress requires a trusted proxy; development TCP TLS uses no forwarded-header trust."
  type = object({
    issuer                      = string
    auth0_management_issuer     = optional(string)
    auth0_invitation_connection = optional(string)
    audience                    = string
    auth0_client_id             = string
    mfa_claim_namespace         = string
    allowed_client_ids          = list(string)
    cors_origins                = optional(list(string), [])
    trusted_proxy_network       = optional(string)
    mfa_required                = bool
    database_secret_name        = string
    database_secret_version     = string
    auth0_secret_name           = string
    auth0_secret_version        = string
  })
  default = null

  validation {
    condition = var.iam == null ? true : (
      can(regex("^https://[a-zA-Z0-9.-]+(:[0-9]{1,5})?/$", var.iam.issuer)) &&
      length(var.iam.issuer) <= 512 &&
      (var.iam.auth0_management_issuer == null ? true : (
        can(regex("^https://[a-zA-Z0-9.-]+(:[0-9]{1,5})?/$", var.iam.auth0_management_issuer)) &&
        length(var.iam.auth0_management_issuer) <= 512
      )) &&
      (var.iam.auth0_invitation_connection == null ? true : length(trimspace(var.iam.auth0_invitation_connection)) > 0) &&
      length(trimspace(var.iam.audience)) > 0 &&
      length(trimspace(var.iam.auth0_client_id)) > 0 &&
      can(regex("^https://[a-zA-Z0-9.-]+(:[0-9]{1,5})?(/[^?#]*)?/$", var.iam.mfa_claim_namespace)) &&
      length(var.iam.mfa_claim_namespace) <= 400 &&
      length(var.iam.allowed_client_ids) > 0 && length(var.iam.allowed_client_ids) <= 32 &&
      alltrue([for id in var.iam.allowed_client_ids : length(trimspace(id)) > 0 && length(id) <= 256]) &&
      length(var.iam.cors_origins) <= 32 &&
      length(distinct(var.iam.cors_origins)) == length(var.iam.cors_origins) &&
      alltrue([for origin in var.iam.cors_origins : can(regex("^https://[a-z0-9.-]+(:[0-9]{1,5})?$", origin))]) &&
      (var.iam.trusted_proxy_network == null ? true : (
        can(cidrhost(var.iam.trusted_proxy_network, 0)) &&
        !endswith(var.iam.trusted_proxy_network, "/0")
      )) &&
      can(regex("^[a-zA-Z0-9-]+$", var.iam.database_secret_name)) &&
      can(regex("^[a-fA-F0-9]{32}$", var.iam.database_secret_version)) &&
      can(regex("^[a-zA-Z0-9-]+$", var.iam.auth0_secret_name)) &&
      can(regex("^[a-fA-F0-9]{32}$", var.iam.auth0_secret_version)) &&
      lower(var.iam.database_secret_name) != lower(var.iam.auth0_secret_name) &&
      (var.development_registry == null ? true : (
        lower(var.iam.database_secret_name) != lower(var.development_registry.password_secret_name) &&
        lower(var.iam.auth0_secret_name) != lower(var.development_registry.password_secret_name)
      )) &&
      (var.environment != "production" || var.iam.mfa_required)
    )
    error_message = "IAM requires valid provider settings, a specific trusted proxy CIDR, distinct versioned secret references, and MFA in production."
  }
}

variable "migration" {
  description = "Optional dedicated migration job secret reference. Migrations run only when explicitly started."
  type = object({
    connection_secret_name    = string
    connection_secret_version = string
  })
  default = null

  validation {
    condition = var.migration == null ? var.development_migration_image == null : (
      (var.app_images == null ? var.development_migration_image != null : var.app_images.migration != null) &&
      (var.environment != "development" || var.development_registry != null) &&
      can(regex("^[a-zA-Z0-9-]+$", var.migration.connection_secret_name)) &&
      can(regex("^[a-fA-F0-9]{32}$", var.migration.connection_secret_version)) &&
      !contains([
        for name in [
          var.iam == null ? "" : var.iam.database_secret_name,
          var.iam == null ? "" : var.iam.auth0_secret_name,
          var.worker == null ? "" : var.worker.database_secret_name,
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.database_secret_name),
          var.worker == null ? "" : (var.worker.provider_logs == null ? "" : var.worker.provider_logs.auth0_secret_name),
          var.invitation_delivery == null ? "" : var.invitation_delivery.encryption_secret_name,
          var.invitation_delivery == null ? "" : var.invitation_delivery.sendgrid_secret_name,
          var.development_registry == null ? "" : var.development_registry.password_secret_name
        ] : lower(name)
      ], lower(var.migration.connection_secret_name))
    )
    error_message = "Migration requires an image and a distinct, versioned database connection secret."
  }
}

variable "omit_development_migration_identity" {
  description = "For a new development deployment with no migration job, omit the otherwise managed migration identity. Review existing identity state before enabling."
  type        = bool
  default     = false

  validation {
    condition     = !var.omit_development_migration_identity || (var.environment == "development" && var.migration == null)
    error_message = "Omitting the migration identity is supported only in development when no migration job is configured."
  }
}

variable "security_alert" {
  description = "Optional existing Azure Monitor action group and failure threshold for the API security alert."
  type = object({
    action_group_id = string
    threshold       = optional(number, 20)
  })
  default = null

  validation {
    condition = var.security_alert == null ? true : (
      var.app_images != null &&
      can(regex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.Insights/actionGroups/[^/]+$", var.security_alert.action_group_id)) &&
      var.security_alert.threshold >= 1 &&
      floor(var.security_alert.threshold) == var.security_alert.threshold
    )
    error_message = "The alert requires application images, an existing action group resource ID, and a positive integer threshold."
  }
}

variable "operations_alert" {
  description = "Existing action group and explicit worker health and queue alert thresholds."
  type = object({
    action_group_id       = string
    health_window_minutes = number
    backlog_age_seconds   = number
    failure_threshold     = number
  })
  default = null

  validation {
    condition = var.operations_alert == null ? (
      var.environment != "production" || var.app_images == null || var.worker == null
      ) : (
      var.app_images != null &&
      var.worker != null &&
      var.worker.monitoring_enabled &&
      can(regex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.Insights/actionGroups/[^/]+$", var.operations_alert.action_group_id)) &&
      var.operations_alert.health_window_minutes >= 5 &&
      var.operations_alert.health_window_minutes <= 120 &&
      floor(var.operations_alert.health_window_minutes) == var.operations_alert.health_window_minutes &&
      var.operations_alert.backlog_age_seconds >= 1 &&
      floor(var.operations_alert.backlog_age_seconds) == var.operations_alert.backlog_age_seconds &&
      var.operations_alert.failure_threshold >= 1 &&
      floor(var.operations_alert.failure_threshold) == var.operations_alert.failure_threshold
    )
    error_message = "Worker operations alerts require application images, a worker with monitoring enabled, an existing action group, a 5-120 minute whole-number health window, and positive whole-number backlog and failure thresholds."
  }
}

variable "cost_budget" {
  description = "Required production monthly resource-group budget, start date, and alert recipients."
  type = object({
    amount         = number
    start_date     = string
    contact_emails = set(string)
  })
  default = null

  validation {
    condition = var.environment != "production" ? true : (
      var.cost_budget == null ? false : (
        var.cost_budget.amount > 0 &&
        length(var.cost_budget.contact_emails) > 0 &&
        alltrue([for email in var.cost_budget.contact_emails : can(regex("^[^\\s@]+@[^\\s@]+\\.[^\\s@]+$", email))]) &&
        can(regex("^[0-9]{4}-(0[1-9]|1[0-2])-01T00:00:00Z$", var.cost_budget.start_date)) &&
        try(
          timecmp(var.cost_budget.start_date, "2017-06-01T00:00:00Z") >= 0 &&
          (
            tonumber(formatdate("YYYY", var.cost_budget.start_date)) * 12 +
            tonumber(formatdate("MM", var.cost_budget.start_date))
            ) >= (
            tonumber(formatdate("YYYY", timestamp())) * 12 +
            tonumber(formatdate("MM", timestamp()))
          ) &&
          (
            tonumber(formatdate("YYYY", var.cost_budget.start_date)) * 12 +
            tonumber(formatdate("MM", var.cost_budget.start_date))
            ) <= (
            tonumber(formatdate("YYYY", timeadd(timestamp(), "8784h"))) * 12 +
            tonumber(formatdate("MM", timeadd(timestamp(), "8784h")))
          ),
          false
        )
      )
    )
    error_message = "Production requires a positive monthly budget, valid alert emails, and a first-of-month UTC start date within the next 12 months."
  }
}

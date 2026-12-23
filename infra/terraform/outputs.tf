output "container_apps_environment_id" {
  description = "Container Apps environment resource ID."
  value       = local.container_apps_environment_id
}

output "development_capacity_mode" {
  description = "Selected development worker capacity mode."
  value       = local.development ? var.development_capacity_mode : null
}

output "vault_uri" {
  description = "Key Vault URI. Provision secret values separately."
  value       = local.key_vault_uri
}

output "database_fqdn" {
  description = "Azure SQL server hostname."
  value       = local.sql_server_fqdn
}

output "registry_server" {
  description = "Container registry hostname used by workloads."
  value       = local.registry_server
}

output "runtime_identity_client_ids" {
  description = "Client IDs of the dedicated workload identities."
  value       = { for name, identity in azurerm_user_assigned_identity.runtime : name => identity.client_id }
}

output "web_url" {
  description = "HTTPS URL of the web application, when deployed."
  value       = local.deploy_apps ? "https://${azurerm_container_app.web[0].ingress[0].fqdn}" : null
}

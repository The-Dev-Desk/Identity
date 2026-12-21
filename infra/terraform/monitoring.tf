resource "azurerm_monitor_activity_log_alert" "evidence_legal_hold" {
  count               = var.deletion_evidence_enabled && var.operations_alert != null ? 1 : 0
  name                = "${local.resource_prefix}-evidence-legal-hold"
  resource_group_name = var.resource_group_name
  location            = "global"
  scopes              = ["/subscriptions/${var.subscription_id}/resourceGroups/${var.resource_group_name}"]
  description         = "A container legal hold was cleared or a clear was attempted in the resource group."
  enabled             = true

  criteria {
    category       = "Administrative"
    operation_name = "Microsoft.Storage/storageAccounts/blobServices/containers/clearLegalHold/action"
  }

  action {
    action_group_id = var.operations_alert.action_group_id
  }
}

resource "azurerm_monitor_scheduled_query_rules_alert_v2" "security_failures" {
  count                   = local.deploy_apps && var.security_alert != null ? 1 : 0
  name                    = "${local.resource_prefix}-security-failures"
  resource_group_name     = var.resource_group_name
  location                = var.location
  evaluation_frequency    = "PT1M"
  window_duration         = "PT5M"
  scopes                  = [azurerm_log_analytics_workspace.main.id]
  severity                = 2
  enabled                 = true
  auto_mitigation_enabled = true
  skip_query_validation   = false
  display_name            = "Identity API security failures"
  description             = "Authentication, forbidden response, or inaccessible tenant failure threshold reached."

  criteria {
    query                   = <<-KQL
      ContainerAppConsoleLogs
      | where _ResourceId =~ base64_decode_tostring('${base64encode(azurerm_container_app_environment.main.id)}')
      | where ContainerAppName == base64_decode_tostring('${base64encode(local.names.api_app)}')
      | extend Lines = split(Log, '\n')
      | mv-expand Line = Lines to typeof(string)
      | where trim(' +', trim_end('\r', Line)) in ('IDENTITY_SECURITY_FAILURE authentication', 'IDENTITY_SECURITY_FAILURE forbidden', 'IDENTITY_SECURITY_FAILURE tenant_inaccessible')
    KQL
    time_aggregation_method = "Count"
    operator                = "GreaterThanOrEqual"
    threshold               = var.security_alert.threshold

    failing_periods {
      minimum_failing_periods_to_trigger_alert = 1
      number_of_evaluation_periods             = 1
    }
  }

  action {
    action_groups = [var.security_alert.action_group_id]
  }
}

resource "azurerm_monitor_scheduled_query_rules_alert_v2" "worker_health" {
  count                   = var.worker == null ? 0 : (local.deploy_apps && var.worker.monitoring_enabled && var.operations_alert != null ? 1 : 0)
  name                    = "${local.resource_prefix}-worker-health"
  resource_group_name     = var.resource_group_name
  location                = var.location
  evaluation_frequency    = "PT5M"
  window_duration         = "PT${var.operations_alert.health_window_minutes}M"
  scopes                  = [azurerm_log_analytics_workspace.main.id]
  severity                = 2
  enabled                 = true
  auto_mitigation_enabled = true
  skip_query_validation   = false
  display_name            = "Identity worker health heartbeat missing"
  description             = "No operational queue-health record was emitted by the configured worker within the explicitly configured health window."

  criteria {
    query                   = <<-KQL
        ContainerAppConsoleLogs
        | where _ResourceId =~ base64_decode_tostring('${base64encode(azurerm_container_app_environment.main.id)}')
        | where ContainerAppName == base64_decode_tostring('${base64encode(local.names.worker_app)}')
        | where TimeGenerated > ago(${var.operations_alert.health_window_minutes}m)
        | where Log contains "Queue " and Log contains " oldest due "
      KQL
    time_aggregation_method = "Count"
    operator                = "LessThan"
    threshold               = 1

    failing_periods {
      minimum_failing_periods_to_trigger_alert = 1
      number_of_evaluation_periods             = 1
    }
  }
  action {
    action_groups = [var.operations_alert.action_group_id]
  }
}

resource "azurerm_monitor_scheduled_query_rules_alert_v2" "worker_backlog" {
  count                   = var.worker == null ? 0 : (local.deploy_apps && var.worker.monitoring_enabled && var.operations_alert != null ? 1 : 0)
  name                    = "${local.resource_prefix}-worker-backlog"
  resource_group_name     = var.resource_group_name
  location                = var.location
  evaluation_frequency    = "PT5M"
  window_duration         = "PT15M"
  scopes                  = [azurerm_log_analytics_workspace.main.id]
  severity                = 2
  enabled                 = true
  auto_mitigation_enabled = true
  skip_query_validation   = false
  display_name            = "Identity worker queue backlog"
  description             = "A monitored queue has dead-lettered work or work older than the explicitly configured age threshold."

  criteria {
    query                   = <<-KQL
        ContainerAppConsoleLogs
        | where _ResourceId =~ base64_decode_tostring('${base64encode(azurerm_container_app_environment.main.id)}')
        | where ContainerAppName == base64_decode_tostring('${base64encode(local.names.worker_app)}')
        | where TimeGenerated > ago(15m)
        | where Log contains "Queue " and Log contains " dead-lettered, oldest due "
        | extend DeadLettered = toint(extract(@"has ([0-9]+) due, ([0-9]+) dead-lettered, oldest due ([0-9.]+) seconds", 2, Log))
        | extend OldestDueSeconds = todouble(extract(@"has ([0-9]+) due, ([0-9]+) dead-lettered, oldest due ([0-9.]+) seconds", 3, Log))
        | where DeadLettered > 0 or OldestDueSeconds >= ${var.operations_alert.backlog_age_seconds}
      KQL
    time_aggregation_method = "Count"
    operator                = "GreaterThanOrEqual"
    threshold               = var.operations_alert.failure_threshold

    failing_periods {
      minimum_failing_periods_to_trigger_alert = 1
      number_of_evaluation_periods             = 1
    }
  }
  action {
    action_groups = [var.operations_alert.action_group_id]
  }
}

resource "azurerm_monitor_scheduled_query_rules_alert_v2" "worker_failures" {
  count                   = local.deploy_apps && var.worker != null && var.operations_alert != null ? 1 : 0
  name                    = "${local.resource_prefix}-worker-failures"
  resource_group_name     = var.resource_group_name
  location                = var.location
  evaluation_frequency    = "PT5M"
  window_duration         = "PT15M"
  scopes                  = [azurerm_log_analytics_workspace.main.id]
  severity                = 2
  enabled                 = true
  auto_mitigation_enabled = true
  skip_query_validation   = false
  display_name            = "Identity worker delivery or provider failure"
  description             = "Invitation delivery, provider-log polling, or worker operational checks reported a failure."

  criteria {
    query                   = <<-KQL
        ContainerAppConsoleLogs
        | where _ResourceId =~ base64_decode_tostring('${base64encode(azurerm_container_app_environment.main.id)}')
        | where ContainerAppName == base64_decode_tostring('${base64encode(local.names.worker_app)}')
        | where TimeGenerated > ago(15m)
        | where Log contains "Invitation delivery database operation failed"
            or Log contains "Invitation delivery database operation timed out"
            or Log contains "Invitation delivery ended with outcome RetryScheduled"
            or Log contains "Invitation delivery ended with outcome DeadLettered"
            or Log contains "Invitation delivery ended with outcome LeaseLostAfterSend"
            or Log contains "Provider log retrieval failed"
            or Log contains "Provider log database operation failed"
            or Log contains "Provider log database operation timed out"
            or Log contains "Provider log checkpoint has not been committed"
            or Log contains "Provider log checkpoint timestamp is"
            or Log contains "Provider log checkpoint changed during retrieval"
            or Log contains "Oldest event in the provider log page is"
            or Log contains "persisted provider log checkpoint is invalid"
            or Log contains "Operational monitoring check" and Log contains "failed"
            or Log contains "Audit storage health check failed"
      KQL
    time_aggregation_method = "Count"
    operator                = "GreaterThanOrEqual"
    threshold               = var.operations_alert.failure_threshold

    failing_periods {
      minimum_failing_periods_to_trigger_alert = 1
      number_of_evaluation_periods             = 1
    }
  }
  action {
    action_groups = [var.operations_alert.action_group_id]
  }
}

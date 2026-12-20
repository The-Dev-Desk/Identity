locals {
  cost_budget_notifications = [
    { threshold = 50, threshold_type = "Actual" },
    { threshold = 80, threshold_type = "Actual" },
    { threshold = 100, threshold_type = "Actual" },
    { threshold = 100, threshold_type = "Forecasted" }
  ]
}

resource "azurerm_consumption_budget_resource_group" "monthly" {
  count = local.development || var.cost_budget == null ? 0 : 1

  name              = "${local.resource_prefix}-monthly-budget"
  resource_group_id = "/subscriptions/${var.subscription_id}/resourceGroups/${var.resource_group_name}"
  amount            = var.cost_budget.amount
  time_grain        = "Monthly"

  time_period {
    start_date = var.cost_budget.start_date
  }

  dynamic "notification" {
    for_each = local.cost_budget_notifications
    content {
      enabled        = true
      threshold      = notification.value.threshold
      threshold_type = notification.value.threshold_type
      operator       = "GreaterThan"
      contact_emails = sort(tolist(var.cost_budget.contact_emails))
    }
  }
}

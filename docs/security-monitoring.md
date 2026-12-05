# Security monitoring

The Users database records successful profile updates and picture replacements in the existing `AdministratorAudit` table alongside administrator bootstrap and role changes. A profile event records the action, time, public account ID and actor ID. It uses a fixed reason and omits submitted addresses, image contents and credentials. The mutation and its audit record commit together. Restrict table access to the Users service database role and approved audit readers. Azure Monitor collects application diagnostics separately.

## Enable Azure Monitor

Use a Log Analytics workspace and an Azure Monitor action group approved for this environment. Enabling collection and alerts can incur charges. The existing demo deployment leaves monitoring optional. Configure the environment to send console and system logs to Azure Monitor, then deploy the diagnostic setting and alert rules.

```sh
az containerapp env update --name "$ACA_ENVIRONMENT" --resource-group "$RESOURCE_GROUP" --logs-destination azure-monitor
az deployment group create --resource-group "$RESOURCE_GROUP" --template-file deploy/azure/security-monitoring.bicep \
  --parameters environmentName="$ACA_ENVIRONMENT" workspaceResourceId="$LOG_WORKSPACE_ID" actionGroupResourceId="$ACTION_GROUP_ID"
```

Use Azure resource IDs for the workspace and action group. The template sends resource-specific logs to `ContainerAppConsoleLogs` and `ContainerAppSystemLogs`. It alerts on 25 or more credential and bearer-token rejections or five or more Users request failures in a five-minute window. Consult the action group for routing and responders. Configure restrictions on log and audit readers and set retention at the workspace to your operational requirement.

In a test environment, confirm a deliberately invalid credential produces a redacted warning. For Supabase sign-in, find the warning in the frontend container logs. For built-in sign-in, check the Users container logs. Use the action group's test notification to verify delivery. Use a lower temporary threshold when exercising the alert end to end in a test environment.

[Azure Container Apps logging](https://learn.microsoft.com/en-us/azure/container-apps/log-options) and [Azure Monitor alert templates](https://learn.microsoft.com/en-us/azure/azure-resource-manager/bicep/scenarios-monitoring).

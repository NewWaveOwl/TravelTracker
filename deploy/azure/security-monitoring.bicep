param location string = resourceGroup().location
param environmentName string
param workspaceResourceId string
param actionGroupResourceId string

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' existing = {
  name: environmentName
}

resource diagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'traveltracker-central-logs'
  scope: environment
  properties: {
    workspaceId: workspaceResourceId
    logAnalyticsDestinationType: 'Dedicated'
    logs: [
      { category: 'ContainerAppConsoleLogs', enabled: true }
      { category: 'ContainerAppSystemLogs', enabled: true }
    ]
  }
}

var signals = [
  {
    name: 'authentication-rejections'
    description: 'TravelTracker is rejecting an unusual volume of credential submissions or bearer tokens.'
    query: 'Log contains "Sign-in refused" or Log contains "Bearer token rejected" or Log contains "Bearer validation failed"'
    threshold: 25
    severity: 2
  }
  {
    name: 'users-service-failures'
    description: 'The TravelTracker Users API is repeatedly failing to process requests.'
    query: 'Log contains "Users request failed"'
    threshold: 5
    severity: 1
  }
]

resource rules 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = [for signal in signals: {
  name: '${environmentName}-${signal.name}'
  location: location
  kind: 'LogAlert'
  properties: {
    description: signal.description
    enabled: true
    severity: signal.severity
    scopes: [workspaceResourceId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT5M'
    autoMitigate: true
    // A newly connected workspace may not have created the resource-specific table yet.
    skipQueryValidation: true
    criteria: {
      allOf: [{
        query: 'ContainerAppConsoleLogs | where _ResourceId =~ "${environment.id}" | where ${signal.query}'
        timeAggregation: 'Count'
        operator: 'GreaterThanOrEqual'
        threshold: signal.threshold
        failingPeriods: { numberOfEvaluationPeriods: 1, minFailingPeriodsToAlert: 1 }
      }]
    }
    actions: { actionGroups: [actionGroupResourceId] }
  }
}]

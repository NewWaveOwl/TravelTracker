using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Dotnet;
using Azure.Provisioning.AppContainers;

internal static class CloudDeployment
{
    /**
     * Publishes the seven applications into the existing Standard Container Apps environment.
     * @param builder The AppHost running in publish mode.
     * @param apps Frontend and API projects keyed by their stable logical names.
     */
    public static void Configure(IDistributedApplicationBuilder builder,
        IReadOnlyDictionary<string, IResourceBuilder<DotnetProjectResource>> apps)
    {
        var registry = builder.AddAzureContainerRegistry("registry")
            .PublishAsExisting(builder.AddParameter("registry-name"), null);
        var pullIdentity = builder.AddAzureUserAssignedIdentity("image-pull")
            .PublishAsExisting("traveltracker-image-pull", null);
        var environment = builder.AddAzureContainerAppEnvironment("aca")
            .PublishAsExisting("traveltracker-standard", null)
            .WithAzureContainerRegistry(registry)
            .WithAcrPullIdentity(pullIdentity);

        var provider = builder.AddParameter("supabase-url");
        var publishableKey = builder.AddParameter("supabase-publishable-key", secret: true);
        var serviceEmail = builder.AddParameter("service-email");
        var servicePassword = builder.AddParameter("service-password", secret: true);
        var serviceToken = builder.AddParameter("users-token", secret: true);
        var credentialVersion = builder.AddParameter("credential-version");
        var serviceSubject = builder.AddParameter("service-subject");
        var certificate = builder.AddParameter("database-certificate", secret: true);
        var routingUrl = builder.AddParameter("routing-url");

        ReferenceExpression InternalOrigin(string name) =>
            ReferenceExpression.Create($"https://traveltracker-{name}.internal.{environment.GetOutput("AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN")}");

        foreach (var (name, project) in apps)
        {
            var frontend = name == "frontend";
            var configName = char.ToUpperInvariant(name[0]) + name[1..];
            var secrets = new Dictionary<string, (string EnvironmentKey, IResourceBuilder<ParameterResource> Parameter)>
            {
                ["publishable-key"] = ("Supabase__PublishableKey", publishableKey)
            };

            project.WithHttpEndpoint(targetPort: 8080, name: "http");
            if (frontend) project.WithExternalHttpEndpoints();
            project.WithEnvironment("ASPNETCORE_HTTP_PORTS", "8080")
                .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Production")
                .WithEnvironment("DOTNET_ENVIRONMENT", "Production")
                .WithEnvironment("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true")
                .WithEnvironment("AllowedHosts", "*")
                .WithEnvironment("Supabase__Url", provider);

            if (frontend)
            {
                project.WithEnvironment("Authentication__Provider", "Supabase")
                    .WithEnvironment("Services__Routing", routingUrl);
                foreach (var service in apps.Keys.Where(key => key != "frontend"))
                    project.WithEnvironment($"Services__{char.ToUpperInvariant(service[0]) + service[1..]}", InternalOrigin(service));
            }
            else
            {
                secrets["database"] = ($"ConnectionStrings__{configName}", builder.AddParameter($"{name}-connection", secret: true));
                project.WithEnvironment("Database__ApplyMigrations", "false")
                    .WithEnvironment("Database__SeedExamples", "false")
                    .WithEnvironment("Authentication__Bearer__Provider", "Supabase")
                    .WithEnvironment("Authentication__Bearer__Authority", ReferenceExpression.Create($"{provider}/auth/v1"))
                    .WithEnvironment("Authentication__Bearer__Issuer", ReferenceExpression.Create($"{provider}/auth/v1"))
                    .WithEnvironment("Authentication__Bearer__Audience", "authenticated")
                    .WithEnvironment("Authentication__Bearer__ScopeClaimType", "scope")
                    .WithEnvironment("Authentication__Bearer__ValidAlgorithms__0", "ES256")
                    .WithEnvironment("Authentication__Bearer__ValidAlgorithms__1", "RS256");
                if (name == "users")
                    project.WithEnvironment("UsersAccess__AllowedServiceSubjects__0", serviceSubject);
                else
                {
                    project.WithEnvironment("Supabase__ServiceEmail", serviceEmail)
                        .WithEnvironment("Deployment__ServiceCredentialVersion", credentialVersion);
                    secrets["service-password"] = ("Supabase__ServicePassword", servicePassword);
                    secrets["users-token"] = (name == "trips" ? "TripReferences__UsersServiceAccessToken" : "Users__ServiceAccessToken", serviceToken);
                    if (name == "trips")
                    {
                        foreach (var reference in new[] { "Users", "Attractions", "Accommodations", "Transport" })
                            project.WithEnvironment($"TripReferences__{reference}BaseUrl", InternalOrigin(reference.ToLowerInvariant()));
                        project.WithEnvironment("TripReferences__Timeout", "00:00:30");
                    }
                    else
                        project.WithEnvironment("Users__InternalBaseUrl", InternalOrigin("users"));
                }
            }

            project.PublishAsAzureContainerApp((infra, app) =>
            {
                app.Name = $"traveltracker-{name}";
                app.WorkloadProfileName = "Consumption";
                app.Configuration.ActiveRevisionsMode = ContainerAppActiveRevisionsMode.Single;
                app.Configuration.Ingress.External = frontend;
                app.Configuration.Ingress.AllowInsecure = false;
                app.Configuration.Ingress.TargetPort = 8080;
                if (frontend)
                    app.Configuration.Ingress.StickySessionsAffinity = StickySessionAffinity.Sticky;
                app.Template.Scale.MinReplicas = frontend ? 0 : 1;
                app.Template.Scale.MaxReplicas = 1;

                var container = app.Template.Containers[0].Value!;
                // Retain the secret names referenced by the current and rollback revisions.
                foreach (var (secretName, binding) in secrets)
                {
                    app.Configuration.Secrets.Add(new ContainerAppWritableSecret
                    {
                        Name = secretName, Value = binding.Parameter.AsProvisioningParameter(infra)
                    });
                    container.Env.Add(new ContainerAppEnvironmentVariable { Name = binding.EnvironmentKey, SecretRef = secretName });
                }
                container.Resources.Cpu = 0.25;
                container.Resources.Memory = "0.5Gi";
                container.Probes.Clear();
                container.Probes.Add(new ContainerAppProbe
                {
                    ProbeType = ContainerAppProbeType.Startup,
                    TcpSocket = { Port = 8080 },
                    InitialDelaySeconds = 5, PeriodSeconds = 5, FailureThreshold = 60
                });
                container.Probes.Add(new ContainerAppProbe
                {
                    ProbeType = ContainerAppProbeType.Readiness,
                    HttpGet = { Path = "/ready", Port = 8080,
                        HttpHeaders = { new ContainerAppHttpHeaderInfo { Name = "X-Forwarded-Proto", Value = "https" } } },
                    PeriodSeconds = 10, FailureThreshold = 3
                });

                if (!frontend)
                {
                    const string certName = "database-certificate";
                    app.Configuration.Secrets.Add(new ContainerAppWritableSecret
                    {
                        Name = certName, Value = certificate.AsProvisioningParameter(infra)
                    });
                    app.Template.Volumes.Add(new ContainerAppVolume
                    {
                        Name = certName, StorageType = ContainerAppStorageType.Secret,
                        Secrets = { new SecretVolumeItem { SecretRef = certName, Path = "supabase.crt" } }
                    });
                    container.VolumeMounts.Add(new ContainerAppVolumeMount { VolumeName = certName, MountPath = "/app/certs" });
                }
            });
        }
    }
}

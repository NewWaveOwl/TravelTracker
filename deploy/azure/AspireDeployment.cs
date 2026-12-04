using System.Diagnostics;
using Npgsql;

/** Prepares the existing Azure demo for an Aspire deployment using verified runtime credentials. */
internal static class AspireDeployment
{
    /** Checks all schemas and the dedicated service identity before handing credentials to the Aspire child process. */
    public static async Task<int> RunAsync(LaunchConfig config, string subscription, string group, string location, string registry,
        Uri routing, IEnumerable<string> services, Func<string, string> readSecret, bool checkOnly, Action markAzureCutover)
    {
        var deploy = new ProcessStartInfo("aspire") { UseShellExecute = false };
        foreach (var argument in new[] { "deploy", "--environment", "Production", "--non-interactive" })
            deploy.ArgumentList.Add(argument);
        var variables = deploy.Environment;
        variables["Azure__SubscriptionId"] = subscription;
        variables["Azure__ResourceGroup"] = group;
        variables["Azure__Location"] = location;
        variables["Azure__AllowResourceGroupCreation"] = "false";
        variables["Parameters__registry-name"] = registry;
        variables["Parameters__routing-url"] = routing.AbsoluteUri.TrimEnd('/');
        variables["Parameters__database-certificate"] = await File.ReadAllTextAsync(config.RootCertificate);
        var password = Environment.GetEnvironmentVariable("TRAVELTRACKER_DEPLOY_DATABASE_PASSWORD") ?? readSecret("Supabase PostgreSQL DATABASE password");
        foreach (var service in services)
        {
            var connection = new NpgsqlConnectionStringBuilder
            {
                Host = config.PoolerHost, Port = 5432, Username = config.DatabaseUser, Password = password,
                Database = "traveltracker_" + service.ToLowerInvariant(), SslMode = SslMode.VerifyFull,
                RootCertificate = config.RootCertificate, MaxPoolSize = 5
            };
            await VerifyMigrationsAsync(service, connection.ConnectionString);
            connection.RootCertificate = "/app/certs/supabase.crt";
            variables[$"Parameters__{service.ToLowerInvariant()}-connection"] = connection.ConnectionString;
        }

        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        var session = await ServiceSessionVerifier.SignInAsync(http, config.SupabaseUrl, config.PublishableKey, config.ServiceEmail,
            prompt => Environment.GetEnvironmentVariable("TRAVELTRACKER_DEPLOY_SERVICE_PASSWORD") ?? readSecret(prompt));
        variables["Parameters__supabase-url"] = config.SupabaseUrl.TrimEnd('/');
        variables["Parameters__supabase-publishable-key"] = config.PublishableKey;
        variables["Parameters__service-email"] = config.ServiceEmail;
        variables["Parameters__service-password"] = session.Password;
        variables["Parameters__service-subject"] = session.Subject;
        variables["Parameters__users-token"] = session.Token;
        variables["Parameters__credential-version"] = Guid.NewGuid().ToString("N");
        Console.WriteLine("Six database migration histories and the dedicated service identity verified.");
        if (checkOnly) return 0;
        markAzureCutover();
        using var process = Process.Start(deploy) ?? throw new InvalidOperationException("Could not start the Aspire CLI.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    /**
     * Checks the owning database against the current image and the Users rollback contract.
     * @param service The service that owns the database.
     * @param connectionString The verified-TLS runtime connection with a locally available root certificate.
     * @return Completion when the release can safely use this database.
     */
    internal static async Task VerifyMigrationsAsync(string service, string connectionString)
    {
        var directory = Path.Combine("src", $"TravelTracker.{service}.Data", "Migrations");
        var expected = ReleaseMigrations.Read(directory);
        if (expected.Count == 0) throw new InvalidOperationException($"Missing {service} migration definitions.");
        var applied = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var query = new NpgsqlCommand("""SELECT "MigrationId" FROM public."__EFMigrationsHistory" """, connection);
            await using (var rows = await query.ExecuteReaderAsync())
            {
                while (await rows.ReadAsync()) applied.Add(rows.GetString(0));
            }
            if (service != "Users" && expected.SetEquals(applied)) return;

            // Production keeps the legacy Users columns during the rollback window.
            const string deferred = "20261120022021_UsernameAsLogin";
            if (service == "Users" && applied.Contains(deferred))
                throw new InvalidOperationException("The current Users rollback image requires the legacy email columns. UsernameAsLogin must remain pending for this cutover.");
            if (service == "Users" && expected.Contains(deferred) &&
                applied.SetEquals(expected.Where(id => id != deferred)))
            {
                var sql = await File.ReadAllTextAsync(Path.Combine("deploy", "azure", "sql", "verify-users-compatibility.sql"));
                await using var verify = new NpgsqlCommand(sql, connection);
                if (await verify.ExecuteScalarAsync() is not true)
                    throw new InvalidOperationException("Users compatibility schema does not satisfy the release and rollback models.");

                verify.CommandText = await File.ReadAllTextAsync(Path.Combine("deploy", "azure", "sql", "verify-users-security.sql"));
                if (await verify.ExecuteScalarAsync() is not true)
                    throw new InvalidOperationException("Users security schema does not match the release. Check the LoginThrottle table, keys and expiry index, RecoveryCodeDigest, and LastAdministratorOtpStep.");
                return;
            }
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or IOException)
        {
            throw new InvalidOperationException($"Could not verify {service} migration history using verified TLS and the runtime role.");
        }
        throw new InvalidOperationException($"{service} migration history differs from the release. Missing: {string.Join(", ", expected.Except(applied))}. Resolve schema compatibility before deploying.");
    }
}

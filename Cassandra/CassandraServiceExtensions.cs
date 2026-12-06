using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Cassandra;
using Coflnet.Core.Security;
using System.Net.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Coflnet.Cassandra;

public static class CassandraServiceExtensions
{
    public static void AddCassandra(this IServiceCollection services)
    {
        foreach (var sectionName in new[] { "CASSANDRA", "OLD_CASSANDRA" })
            services.AddKeyedSingleton<PemTlsOptions>(sectionName, (p, _) =>
                PemTlsOptions.FromConfiguration(p.GetRequiredService<IConfiguration>().GetSection(sectionName).GetSection("TLS")));
        services.AddSingleton(p =>
        {
            return ConstructSessionFromSettingsSection(p, "CASSANDRA");
        });
        services.AddSingleton(p =>
        {
            return new OldSession(ConstructSessionFromSettingsSection(p, "OLD_CASSANDRA"));
        });
    }

    private static ISession ConstructSessionFromSettingsSection(IServiceProvider p, string sectionName)
    {
        var Configuration = p.GetRequiredService<IConfiguration>();
        var section = Configuration.GetSection(sectionName);
        Console.WriteLine($"Connecting to {sectionName}...");
        var keyspace = section["KEYSPACE"];
        var builder = Cluster.Builder().AddContactPoints(section["HOSTS"]?.Split(","))
            .WithLoadBalancingPolicy(new TokenAwarePolicy(new DCAwareRoundRobinPolicy()))
            .WithCredentials(section["USER"], section["PASSWORD"])
            .WithDefaultKeyspace(keyspace);
        
        if (keyspace == null)
            throw new InvalidOperationException($"{sectionName}:KEYSPACE must be set to a keyspace name.");
        if (Regex.IsMatch(keyspace, @"[^a-zA-Z0-9_]"))
            throw new InvalidOperationException($"{sectionName}:KEYSPACE must only contain alphanumeric characters and underscores. See https://cassandra.apache.org/doc/stable/cassandra/cql/ddl.html#common-definitions");
        Console.WriteLine("Connecting to servers " + section["HOSTS"]);
        Console.WriteLine("Using keyspace " + keyspace);
        Console.WriteLine("Using replication class " + section["REPLICATION_CLASS"]);
        Console.WriteLine("Using replication factor " + section["REPLICATION_FACTOR"]);
        Console.WriteLine("Using user " + section["USER"]);
        AddSpeculativeExecution(builder, section, sectionName);
        var certificatePaths = section["X509Certificate_PATHS"];
        Console.WriteLine("Using certificate paths " + certificatePaths);
        var validationCertificatePath = section["X509Certificate_VALIDATION_PATH"];
        if (section.GetSection("TLS").Exists())
        {
            var pem = p.GetRequiredKeyedService<PemTlsOptions>(sectionName);
            var sslOptions = pem.CreateCassandraSslOptions(section["TLS:SERVER_NAME"]);
            builder.WithSSL(sslOptions);
        }
        else if (!string.IsNullOrEmpty(certificatePaths))
        {
            var password = section["X509Certificate_PASSWORD"]
                ?? throw new InvalidOperationException($"{sectionName}:X509Certificate_PASSWORD must be set if {sectionName}:X509Certificate_PATHS is set.");
            CustomRootCaCertificateValidator? certificateValidator = null;
            if (!string.IsNullOrEmpty(validationCertificatePath))
                certificateValidator = new CustomRootCaCertificateValidator(new X509Certificate2(validationCertificatePath, password));
            var sslOptions = new SSLOptions(
                // TLSv1.2 is required as of October 9, 2019.
                // See: https://www.instaclustr.com/removing-support-for-outdated-encryption-mechanisms/
                SslProtocols.Tls12,
                false,
                // Custom validator avoids need to trust the CA system-wide.
                (sender, certificate, chain, errors) => certificate != null && chain != null && (certificateValidator?.Validate(certificate, chain, errors) ?? errors == SslPolicyErrors.None)
            ).SetCertificateCollection(new(certificatePaths.Split(',').Select(p => new X509Certificate2(p, password)).ToArray()));
            builder.WithSSL(sslOptions);
        }
        var cluster = builder.Build();
        // connect without default key namespace
        var session = cluster.Connect(null);
        var defaultKeyspace = cluster.Configuration.ClientOptions.DefaultKeyspace;
        try
        {
            session.CreateKeyspaceIfNotExists(defaultKeyspace, new Dictionary<string, string>()
                    {
                        {"class", section["REPLICATION_CLASS"] ?? "NetworkTopologyStrategy"},
                        {"replication_factor", section["REPLICATION_FACTOR"] ?? "3"}
                    });
            session.ChangeKeyspace(defaultKeyspace);
            Console.WriteLine("Created cassandra keyspace");
        }
        catch (UnauthorizedException)
        {
            Console.WriteLine("User unauthorized to create keyspace, trying to switch it");
        }
        catch (Exception e)
        {
            Console.WriteLine("Error creating keyspace: " + e);
        }
        finally
        {
            session.ChangeKeyspace(defaultKeyspace);
        }
        return session;
    }

    /// <summary>
    /// Opt-in: only statements marked idempotent (<c>SetIdempotence(true)</c>) are speculated,
    /// the default idempotence is left unchanged.
    /// </summary>
    private static void AddSpeculativeExecution(Builder builder, IConfigurationSection section, string sectionName)
    {
        var settings = SpeculativeExecutionConfiguration.Read(section, sectionName);
        if (settings == null)
            return;
        Console.WriteLine($"Using speculative execution for idempotent statements after {settings.DelayMs} ms, up to {settings.MaxExecutions} extra");
        builder.WithSpeculativeExecutionPolicy(settings.ToPolicy());
    }
}
/// <summary>
/// For migrating to another database this DI container wraps the secondary (old) <see cref="ISession"/>
/// </summary>
public class OldSession
{
    public ISession Session { get; }

    public OldSession(ISession session)
    {
        Session = session;
    }
}
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace SqlObserver.Server;

internal static class PersistentDataProtection
{
    internal static void AddSqlObserverDataProtection(this IServiceCollection services, IConfiguration configuration)
    {
        var protection = services.AddDataProtection();
        IConfigurationSection section = configuration.GetSection("SqlObserver:DataProtection");
        if (!section.Exists()) return;

        static string PathFor(IConfigurationSection settings, string key)
        {
            if (settings[key] is not { Length: > 0 } path || !Path.IsPathFullyQualified(path))
                throw new InvalidOperationException($"An absolute SqlObserver:DataProtection:{key} path is required.");
            return path;
        }

        // Open certificate files on every process start; retained historical certificates can
        // unwrap older ring keys during an operator-controlled wrapping certificate rotation.
        static X509Certificate2 Load(IConfigurationSection settings) =>
            X509Certificate2.CreateFromPemFile(PathFor(settings, "CertificateFile"), PathFor(settings, "PrivateKeyFile"));

        var directory = new DirectoryInfo(PathFor(section, "KeyRingDirectory"));
        var current = Load(section);
        var historical = section.GetSection("PreviousCertificates").GetChildren().Select(Load).Prepend(current).ToArray();
        protection.SetApplicationName("SqlObserver.Server")
            .PersistKeysToFileSystem(directory)
            .ProtectKeysWithCertificate(current)
            .UnprotectKeysWithAnyCertificate(historical);
    }
}

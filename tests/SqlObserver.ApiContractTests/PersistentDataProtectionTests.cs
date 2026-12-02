using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SqlObserver.Server;

namespace SqlObserver.ApiContractTests;

public sealed class PersistentDataProtectionTests
{
    [Fact]
    public void RecreatedServerOpensExistingKeysWhileRotatingWrappingCertificate()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("sqlobserver-test-ring-");
        try
        {
            (string cert, string key) CreateTestCertificate(string name)
            {
                using RSA rsa = RSA.Create(2048);
                var request = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                string cert = Path.Combine(directory.FullName, name + ".crt");
                string key = Path.Combine(directory.FullName, name + ".key");
                File.WriteAllText(cert, certificate.ExportCertificatePem());
                File.WriteAllText(key, rsa.ExportPkcs8PrivateKeyPem());
                return (cert, key);
            }

            ServiceProvider Container((string cert, string key) active, (string cert, string key)? previous = null)
            {
                var settings = new Dictionary<string, string?>
                {
                    ["SqlObserver:DataProtection:KeyRingDirectory"] = directory.FullName,
                    ["SqlObserver:DataProtection:CertificateFile"] = active.cert,
                    ["SqlObserver:DataProtection:PrivateKeyFile"] = active.key,
                };
                if (previous.HasValue)
                {
                    settings["SqlObserver:DataProtection:PreviousCertificates:0:CertificateFile"] = previous.Value.cert;
                    settings["SqlObserver:DataProtection:PreviousCertificates:0:PrivateKeyFile"] = previous.Value.key;
                }
                var services = new ServiceCollection();
                services.AddSqlObserverDataProtection(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
                return services.BuildServiceProvider();
            }

            var first = CreateTestCertificate("first");
            string protectedTicket;
            using (ServiceProvider server = Container(first))
            {
                protectedTicket = server.GetRequiredService<IDataProtectionProvider>().CreateProtector("contract-ticket").Protect("session");
            }
            string ringFile = Assert.Single(Directory.EnumerateFiles(directory.FullName, "key-*.xml"));
            var xml = XDocument.Load(ringFile);
            Assert.Contains(xml.Descendants(), e => e.Name.LocalName == "EncryptedData");
            Assert.DoesNotContain(xml.Descendants(), e => e.Name.LocalName == "masterKey");
            var second = CreateTestCertificate("second");
            using ServiceProvider restarted = Container(second, first);
            Assert.Equal("session", restarted.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("contract-ticket").Unprotect(protectedTicket));
        }
        finally { directory.Delete(recursive: true); }
    }
}

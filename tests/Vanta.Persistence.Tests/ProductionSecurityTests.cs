using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Vanta.Persistence;

namespace Vanta.Persistence.Tests;

public sealed class ProductionSecurityTests
{
    [Theory]
    [InlineData("")]
    [InlineData(";SSL Mode=Disable")]
    [InlineData(";SSL Mode=Require")]
    [InlineData(";SSL Mode=VerifyCA")]
    public void ManagementRejectsConnectionsWithoutServerIdentityVerification(string options)
    {
        Assert.Throws<InvalidOperationException>(() => DatabaseConnections.OpenManagement(
            "Host=127.0.0.1;Database=fixture;Username=fixture" + options, false, Guid.NewGuid().ToString()));
    }

    [Fact]
    public void ManagementRequiresRecoveryGenerationInProduction()
    {
        Assert.Throws<InvalidOperationException>(() => DatabaseConnections.OpenManagement(
            "Host=127.0.0.1;SSL Mode=VerifyFull;Database=fixture;Username=fixture", false, null));
    }

    [Fact]
    public async Task KeyRingEncryptsItsKeysAndSurvivesAWebRestart()
    {
        var directory = Directory.CreateTempSubdirectory("vanta-keyring-");
        var pfx = Path.Combine(directory.FullName, "key-certificate.pfx");
        var keyRing = directory.CreateSubdirectory("ring");
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Vanta test key encryption", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        try
        {
            await File.WriteAllBytesAsync(pfx, certificate.Export(X509ContentType.Pfx));
            string[] args =
            [
                "--environment=Production", "--GitHubLogin:ClientId=fixture", "--GitHubLogin:ClientSecret=fixture",
                "--ConnectionStrings:Management=Host=127.0.0.1;SSL Mode=VerifyFull;Database=fixture;Username=fixture",
                $"--Vanta:RecoveryGeneration={Guid.NewGuid():D}",
                $"--Vanta:DataProtection:KeyDirectory={keyRing.FullName}",
                $"--Vanta:DataProtection:CertificatePath={pfx}"
            ];
            string payload;
            await using (var app = Vanta.Web.Program.Build(args))
                payload = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Protect("approved");
            var document = XDocument.Load(Assert.Single(keyRing.GetFiles("key-*.xml")).FullName);
            Assert.Contains(document.Descendants(), element => element.Name.LocalName == "EncryptedData");
            Assert.DoesNotContain(document.Descendants(), element => element.Name.LocalName == "masterKey");
            await using var restarted = Vanta.Web.Program.Build(args);
            Assert.Equal("approved",
                restarted.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture").Unprotect(payload));
        }
        finally
        {
            foreach (var file in keyRing.GetFiles()) file.Delete();
            keyRing.Delete();
            File.Delete(pfx);
            directory.Delete();
        }
    }
}

#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace MessagingService.Tests.General;

public sealed class CertificateRotationTests
{
    [Fact]
    public async Task Renewed_pfx_is_used_for_new_connections_and_invalid_files_are_ignored()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            CancellationToken cancellationToken = TestContext.Current.CancellationToken;
            using RSA rootKey = RSA.Create(2048);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var rootRequest = new CertificateRequest("CN=Messaging test root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            using X509Certificate2 root = rootRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
            using X509Certificate2 original = CreateServerCertificate(root, now.AddMinutes(30));
            using X509Certificate2 renewed = CreateServerCertificate(root, now.AddHours(4));
            const string password = "test-only-password";
            string path = Path.Combine(directory, "server.pfx");
            WritePfx(path, password, original, root);

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
            {
                ["ServiceOptions:KestrelOptions:Path"] = path,
                ["ServiceOptions:KestrelOptions:Password"] = password,
                ["ServiceOptions:KestrelOptions:ReloadEnabled"] = null
            });
            MessagingService.Program.ConfigureCertificateDefaults(builder);
            await using WebApplication app = builder.Build();
            app.Urls.Add("https://127.0.0.1:0");
            app.MapGet("/", () => "ready");
            await app.StartAsync(cancellationToken);
            string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

            using HttpClient existing = CreateClient(root, out Func<string?> existingThumbprint, out Func<int> handshakes);
            (await existing.GetStringAsync(address, cancellationToken)).ShouldBe("ready");
            existingThumbprint().ShouldBe(original.Thumbprint);

            File.WriteAllText(path, "incomplete");
            // Allow the shared background service to attempt a reload.
            await Task.Delay(TimeSpan.FromSeconds(6), cancellationToken);
            using (HttpClient probe = CreateClient(root, out Func<string?> thumbprint, out _))
            {
                (await probe.GetStringAsync(address, cancellationToken)).ShouldBe("ready");
                thumbprint().ShouldBe(original.Thumbprint);
            }

            string temporary = path + ".new";
            WritePfx(temporary, password, renewed, root);
            File.Move(temporary, path, overwrite: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            bool rotated = false;
            while (!rotated && !timeout.IsCancellationRequested)
            {
                using HttpClient probe = CreateClient(root, out Func<string?> thumbprint, out _);
                (await probe.GetStringAsync(address, timeout.Token)).ShouldBe("ready");
                rotated = thumbprint() == renewed.Thumbprint;
                if (!rotated)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);
                }
            }

            rotated.ShouldBeTrue();
            (await existing.GetStringAsync(address, cancellationToken)).ShouldBe("ready");
            handshakes().ShouldBe(1);
            await app.StopAsync(cancellationToken);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static X509Certificate2 CreateServerCertificate(X509Certificate2 root, DateTimeOffset expires)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.Create(root, DateTimeOffset.UtcNow.AddMinutes(-5), expires, RandomNumberGenerator.GetBytes(16));
        return certificate.CopyWithPrivateKey(key);
    }

    private static void WritePfx(string path, string password, X509Certificate2 leaf, X509Certificate2 root)
    {
        using X509Certificate2 publicRoot = X509CertificateLoader.LoadCertificate(root.RawData);
        var certificates = new X509Certificate2Collection { leaf, publicRoot };
        File.WriteAllBytes(path, certificates.Export(X509ContentType.Pkcs12, password)!);
    }

    private static HttpClient CreateClient(X509Certificate2 root, out Func<string?> thumbprint, out Func<int> handshakes)
    {
        string? captured = null;
        int count = 0;
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true
        };
        policy.CustomTrustStore.Add(root);
        var handler = new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 1 };
        handler.SslOptions.CertificateChainPolicy = policy;
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            captured = certificate?.GetCertHashString();
            Interlocked.Increment(ref count);
            return errors == SslPolicyErrors.None;
        };
        thumbprint = () => captured;
        handshakes = () => count;
        return new HttpClient(handler);
    }
}

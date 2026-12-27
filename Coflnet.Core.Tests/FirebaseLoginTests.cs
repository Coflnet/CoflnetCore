using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Coflnet.Auth;
using FirebaseAdmin;
using FirebaseAdmin.Auth;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;

namespace Coflnet.Core.Tests;

/// <summary>
/// Google is replaced everywhere: Firebase reads its certificates from <see cref="FakeGoogleCertificates"/>,
/// any other outgoing request ends at a local proxy that only counts it.
/// </summary>
[NonParallelizable]
public class FirebaseLoginTests
{
    private const string ProjectId = "coflnet-test";
    private const string KeyId = "test-key";

    private X509Certificate2 certificate = null!;
    private FirebaseApp firebase = null!;
    private TcpListener proxy = null!;
    private IWebProxy originalProxy = null!;
    private WebApplication app = null!;
    private HttpClient client = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        certificate = CreateCertificate();
        firebase = FirebaseApp.Create(new AppOptions
        {
            Credential = GoogleCredential.FromAccessToken("unused"),
            ProjectId = ProjectId,
            HttpClientFactory = new FakeGoogleCertificates(certificate.ExportCertificatePem())
        });
        proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        originalProxy = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://{proxy.LocalEndpoint}");
        app = await StartApp();
        client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(20) };
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        client.Dispose();
        await app.DisposeAsync();
        HttpClient.DefaultProxy = originalProxy;
        proxy.Dispose();
        firebase.Delete();
        certificate.Dispose();
    }

    [Test]
    [CancelAfter(20_000)]
    public async Task GoogleAccessTokenIsRefusedWithoutAskingGoogle(CancellationToken timeout)
    {
        var login = client.PostAsJsonAsync("/api/auth/firebase", new { authToken = "ya29.token-of-another-app" }, timeout);
        var outgoing = proxy.AcceptTcpClientAsync(timeout).AsTask();

        Assert.That(await Task.WhenAny(login, outgoing), Is.SameAs(login), "the token was sent to another server");
        Assert.That((await login).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [TestCase("null", HttpStatusCode.BadRequest)]
    [TestCase("{}", HttpStatusCode.BadRequest)]
    [TestCase("""{"authToken":null}""", HttpStatusCode.BadRequest)]
    [TestCase("""{"authToken":""}""", HttpStatusCode.BadRequest)]
    [TestCase("""{"authToken":" "}""", HttpStatusCode.BadRequest)]
    [TestCase("""{"authToken":"ey"}""", HttpStatusCode.Unauthorized)]
    [TestCase("""{"authToken":"ey.a.b"}""", HttpStatusCode.Unauthorized)]
    [TestCase("""{"authToken":"!.!.!"}""", HttpStatusCode.Unauthorized)]
    [TestCase("""{"authToken":"bnVsbA.bnVsbA.bnVsbA"}""", HttpStatusCode.Unauthorized)]
    public async Task UnusableTokenIsAClientError(string body, HttpStatusCode expected)
    {
        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/auth/firebase", content);

        Assert.That(response.StatusCode, Is.EqualTo(expected));
    }

    [TestCase("{}", "{}")]
    [TestCase("[]", "[]")]
    [TestCase("""{"alg":"RS256","kid":"test-key"}""", """{"aud":["coflnet-test"]}""")]
    [TestCase("""{"alg":"RS256","kid":"test-key"}""", """{"exp":"soon"}""")]
    [TestCase("""{"alg":"RS256","kid":"test-key"}""", """{"exp":99999999999999999999999}""")]
    [TestCase("""{"alg":"RS256","kid":["test-key"]}""", """{"sub":{}}""")]
    public async Task OddlyShapedTokenIsAClientError(string header, string payload)
    {
        var token = $"{Base64UrlEncoder.Encode(header)}.{Base64UrlEncoder.Encode(payload)}.c2ln";

        using var response = await client.PostAsJsonAsync("/api/auth/firebase", new { authToken = token });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task IdTokenOfTheConfiguredProjectIsAccepted()
    {
        var subject = await AuthExtensions.VerifyFirebaseIdToken(FirebaseAuth.DefaultInstance, IdToken(ProjectId));

        Assert.That(subject, Is.EqualTo("firebase-user"));
    }

    [Test]
    public async Task IdTokenOfAnotherProjectIsRefused()
    {
        using var response = await client.PostAsJsonAsync("/api/auth/firebase", new { authToken = IdToken("another-project") });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [TestCase("!")]
    [TestCase("a")]
    [TestCase("")]
    [TestCase("c2ln")]
    public async Task IdTokenWithAnotherSignatureIsRefused(string signature)
    {
        var token = IdToken(ProjectId);
        var changed = token[..(token.LastIndexOf('.') + 1)] + signature;

        using var response = await client.PostAsJsonAsync("/api/auth/firebase", new { authToken = changed });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task ExpiredIdTokenIsRefused()
    {
        using var response = await client.PostAsJsonAsync("/api/auth/firebase", new { authToken = IdToken(ProjectId, TimeSpan.FromHours(-1)) });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    private static async Task<WebApplication> StartApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["jwt:issuer"] = "https://test.local";
        builder.Configuration["jwt:secret"] = "test-only-secret-that-is-long-enough-for-hs256";
        builder.AddCoflAuthService();
        // Needs no database: a refused login must never reach the user table.
        builder.Services.Replace(ServiceDescriptor.Singleton((AuthService)RuntimeHelpers.GetUninitializedObject(typeof(AuthService))));
        var app = builder.Build();
        app.UseCoflAuthService();
        await app.StartAsync();
        return app;
    }

    private string IdToken(string project, TimeSpan age = default)
    {
        var key = new X509SecurityKey(certificate) { KeyId = KeyId };
        var now = DateTime.UtcNow + age;
        var token = new JwtSecurityToken(
            $"https://securetoken.google.com/{project}",
            project,
            [
                new Claim("sub", "firebase-user"),
                new Claim("iat", EpochTime.GetIntDate(now.AddMinutes(-1)).ToString(), ClaimValueTypes.Integer64)
            ],
            expires: now.AddMinutes(10),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
        token.Header["kid"] = KeyId;
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private sealed class FakeGoogleCertificates(string pem) : Google.Apis.Http.HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => new Handler(pem);

        private sealed class Handler(string pem) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage
                {
                    RequestMessage = request,
                    Content = JsonContent.Create(new Dictionary<string, string> { [KeyId] = pem })
                });
        }
    }
}

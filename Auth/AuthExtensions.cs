using Microsoft.IdentityModel.Tokens;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using FirebaseAdmin.Auth;
using Microsoft.AspNetCore.Mvc;
using Coflnet.Core;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Coflnet.Auth;

public static class AuthExtensions
{
    public static IServiceCollection AddCoflAuthService(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<AuthService>();
        // from config
        var issuer = builder.Configuration["jwt:issuer"] ?? throw new InvalidOperationException("jwt:issuer is missing in the configuration.");
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(builder.Configuration["jwt:secret"] ?? throw new InvalidOperationException("jwt:secret is missing in the configuration.")));
        // override default claim mapping to not remab "sub" to "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier"
        JsonWebTokenHandler.DefaultInboundClaimTypeMap.Clear();
        builder.Services
            .AddAuthorization()
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = issuer,
                    ValidAudience = issuer,
                    IssuerSigningKey = key
                };

                options.Events = new JwtBearerEvents
                {
                    OnChallenge = c =>
                    {
                        var logger = c.HttpContext.RequestServices.GetRequiredService<ILogger<AuthService>>();
                        logger.LogError("authentication challenge {error}", c.Error);
                        return Task.CompletedTask;
                    },
                    OnAuthenticationFailed = context =>
                    {
                        if (context.Exception.GetType() == typeof(SecurityTokenExpiredException))
                        {
                            context.Response.Headers.Append(new("Token-Expired", "true"));
                        }
                        else
                        {
                            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<AuthService>>();
                            logger.LogError(context.Exception, "authentication issue");
                        }
                        return Task.CompletedTask;
                    }
                };
            });

        builder.Services.AddEndpointsApiExplorer();
        return builder.Services;
    }

    public static void UseCoflAuthService(this WebApplication app)
    {
        app.MapPost("/api/auth/firebase", ([FromBody] TokenContainer? request) => LoginWithFirebase(app.Services, request))
        .WithName("LoginFirebase")
        .WithDisplayName("Login with Firebase")
        .WithTags("Auth")
        .WithOpenApi(op =>
        {
            op.OperationId = "LoginFirebase";
            return op;
        })
        .Produces<TokenContainer>(StatusCodes.Status200OK); // Define 200 OK with a response model

        app.UseAuthentication();
        app.UseAuthorization();
    }

    private static async Task<IResult> LoginWithFirebase(IServiceProvider services, TokenContainer? request)
    {
        if (string.IsNullOrWhiteSpace(request?.AuthToken))
            return Results.BadRequest();

        var firebase = FirebaseAuth.DefaultInstance ?? throw new ApiException("firebase_not_initialized", "Firebase admin not initialized, make sure to do that in Program.cs");
        var externalUserId = await VerifyFirebaseIdToken(firebase, request.AuthToken);
        if (externalUserId == null)
            return Results.Unauthorized();

        var authService = services.GetRequiredService<AuthService>();
        var userId = await GetOrCreateUserId(authService, externalUserId);
        return Results.Ok(new TokenContainer { AuthToken = authService.CreateTokenFor(userId) });
    }

    /// <summary>
    /// Returns the Firebase user id, or null if the token is not a valid ID token of the configured project.
    /// Google access tokens are refused: nothing in them proves which app they were issued for.
    /// </summary>
    internal static async Task<string?> VerifyFirebaseIdToken(FirebaseAuth firebase, string idToken)
    {
        if (!IsReadableJwt(idToken))
            return null;

        try
        {
            return (await firebase.VerifyIdTokenAsync(idToken)).Subject;
        }
        catch (Exception e) when (IsInvalidToken(e))
        {
            return null;
        }
    }

    /// <summary>The Firebase SDK crashes on a header or payload that is not a JSON object.</summary>
    private static bool IsReadableJwt(string token)
    {
        try
        {
            _ = new JsonWebToken(token);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsInvalidToken(Exception exception) => exception switch
    {
        // Google being unreachable says nothing about the token
        FirebaseAuthException e => e.AuthErrorCode != AuthErrorCode.CertificateFetchFailed,
        // a claim has another type than the Firebase SDK expects
        JsonException => true,
        // the signature is not base64
        FormatException => true,
        _ => false
    };

    private static async Task<Guid> GetOrCreateUserId(AuthService authService, string externalUserId)
    {
        var user = await authService.GetUser(externalUserId);
        if (user == null)
            return await authService.CreateUser(externalUserId, null, null, null);

        await authService.UpdateUserLastSeenAt(user);
        return user.Id;
    }

    public static Guid GetUserId(this ControllerBase controller)
    {
        return Guid.Parse(controller.User.Claims.FirstOrDefault(c => c.Type == "sub")?.Value ?? throw new ApiException("missing_user_id", "User id not found in claims"));
    }
}

public class TokenContainer
{
    public string AuthToken { get; set; }
}

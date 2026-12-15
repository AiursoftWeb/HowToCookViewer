using System.Security.Claims;
using Aiursoft.HowToCookViewer.Services.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Aiursoft.HowToCookViewer.Tests;

[TestClass]
public class OidcSaveTokensTests
{
    [TestMethod]
    public void OidcOptionsDoNotPersistUpstreamTokensInExternalCookie()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppSettings:AuthProvider"] = "OIDC",
                ["AppSettings:OIDC:Authority"] = "https://idp.example.com",
                ["AppSettings:OIDC:ClientId"] = "test-client",
                ["AppSettings:OIDC:ClientSecret"] = "test-secret"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddTemplateAuth(configuration);

        using var provider = services.BuildServiceProvider();
        var oidcOptions = provider
            .GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(OpenIdConnectDefaults.AuthenticationScheme);

        Assert.IsFalse(oidcOptions.SaveTokens,
            "OIDC must not persist unused upstream tokens into Identity.External cookies.");
        Assert.AreEqual(IdentityConstants.ExternalScheme, oidcOptions.SignInScheme);

        var externalCookieOptions = provider
            .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ExternalScheme);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "callback-subject"),
            new Claim("preferred_username", "callback-user"),
            new Claim("email", "callback-user@example.com")
        ], OpenIdConnectDefaults.AuthenticationScheme));

        var withoutTokens = externalCookieOptions.TicketDataFormat.Protect(
            new AuthenticationTicket(principal, new AuthenticationProperties(), IdentityConstants.ExternalScheme));
        var propsWithTokens = new AuthenticationProperties();
        propsWithTokens.StoreTokens(
        [
            new AuthenticationToken { Name = "id_token", Value = new string('a', 3000) },
            new AuthenticationToken { Name = "access_token", Value = new string('b', 3000) }
        ]);
        var withTokens = externalCookieOptions.TicketDataFormat.Protect(
            new AuthenticationTicket(principal, propsWithTokens, IdentityConstants.ExternalScheme));

        Assert.IsTrue(withoutTokens.Length < 2048,
            $"Expected compact external cookie without upstream tokens, got {withoutTokens.Length} bytes.");
        Assert.IsTrue(withTokens.Length > 4096,
            $"Expected saved upstream tokens to exceed single-cookie chunk size, got {withTokens.Length} bytes.");
    }
}

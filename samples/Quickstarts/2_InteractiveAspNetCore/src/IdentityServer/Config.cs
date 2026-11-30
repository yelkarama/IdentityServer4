using IdentityServer4.Models;
using System.Collections.Generic;
using System.Linq;

namespace IdentityServer
{
    public static class Config
    {
        // The list instance is stable: InMemoryClientStore captures it at startup
        // and queries it per request, so Refresh() mutates it in place for hot
        // reload. ponytail: a request racing Refresh() can throw; fine for a
        // local test IdP.
        private static readonly List<Client> _clients = BuildClients();

        public static IEnumerable<Client> Clients => _clients;

        public static void Refresh()
        {
            var fresh = BuildClients();
            foreach (var existing in _clients.ToList())
            {
                var match = fresh.FirstOrDefault(f => f.ClientId == existing.ClientId);
                if (match == null)
                {
                    _clients.Remove(existing);
                }
                else
                {
                    existing.RedirectUris = match.RedirectUris;
                    existing.PostLogoutRedirectUris = match.PostLogoutRedirectUris;
                }
            }
            foreach (var c in fresh)
            {
                if (!_clients.Any(x => x.ClientId == c.ClientId))
                    _clients.Add(c);
            }
        }

        public static IEnumerable<IdentityResource> IdentityResources =>
            new IdentityResource[]
            {
                new IdentityResources.OpenId(),
                new IdentityResources.Profile(),
                // Add email scope
                new IdentityResources.Email(),
                // Custom profile scope with OSCAR-specific claims
                new IdentityResource("oscar_profile", "OSCAR User Profile", new[] {
                    "accountNt",
                    "provider_no",
                    "role"
                })
            };

        public static IEnumerable<ApiScope> ApiScopes =>
            new ApiScope[]
            {
                // Define API scope that includes user claims
                new ApiScope("api1", "My API", new[] {
                    "name",
                    "email",
                    "given_name",
                    "family_name",
                    "accountNt",
                    "provider_no"
                })
            };

        private static List<Client> BuildClients()
        {
            return new List<Client>
            {
                // OSCAR EMR Client Configuration
                // Matches what OidcFilter.java expects
                new Client
                {
                    ClientId = "EMR-client",
                    ClientName = "OSCAR EMR",

                    // Authorization Code Flow with PKCE
                    AllowedGrantTypes = GrantTypes.Code,
                    RequirePkce = true,
                    RequireClientSecret = false,  // Public client

                    // Redirect URIs - OSCAR expects /oauth2/callback.
                    // Overridable via idp.ini [redirect_uris].
                    RedirectUris = IdpConfig.Current.RedirectUris.Count > 0
                        ? IdpConfig.Current.RedirectUris.ToList()
                        : new List<string>
                        {
                            "http://localhost:8070/oscar/oauth2/callback",
                            "http://localhost:8080/oscar/oauth2/callback",
                            "http://localhost:18080/oscar/oauth2/callback",
                            "http://localhost:18080/Ontario/oauth2/callback",
                            "http://localhost:8080/Ontario/oauth2/callback",
                            // nginx proxied URLs
                            "http://localhost/oscar/oauth2/callback",
                            "http://localhost/Ontario/oauth2/callback",
                            "http://127.0.0.1/oscar/oauth2/callback",
                            "http://localhost:8090/oscar/oauth2/callback",
                            "http://localhost:8088/oscar/oauth2/callback",
                            "http://localhost:8800/oscar/oauth2/callback"
                        },

                    // Post-logout redirect URIs.
                    // Overridable via idp.ini [post_logout_redirect_uris].
                    PostLogoutRedirectUris = IdpConfig.Current.PostLogoutRedirectUris.Count > 0
                        ? IdpConfig.Current.PostLogoutRedirectUris.ToList()
                        : new List<string>
                        {
                            "http://localhost:8070/oscar/index.jsp",
                            "http://localhost:8080/oscar/index.jsp",
                            "http://localhost:8080/Ontario/index.jsp",
                            // nginx proxied URLs
                            "http://localhost/oscar/index.jsp",
                            "http://localhost/Ontario/index.jsp",
                            "http://127.0.0.1/oscar/index.jsp",
                            "http://localhost:8090/oscar/index.jsp",
                            "http://localhost:8088/oscar/index.jsp",
                            "http://localhost:8800/oscar/index.jsp"
                        },

                    // OSCAR requires these scopes
                    AllowedScopes = {
                        "openid",           // Required
                        "profile",          // For name claims
                        "email",            // For email claim
                        "offline_access",   // For refresh tokens (REQUIRED!)
                        "oscar_profile",    // OSCAR-specific claims (accountNt, provider_no)
                        "api1"              // API scope with user claims
                    },

                    // Enable refresh tokens (CRITICAL!)
                    AllowOfflineAccess = true,

                    // Token settings - MIMIC PRODUCTION
                    // Set short for testing race conditions
                    AccessTokenLifetime = 10,  // 10 seconds (production: 120 = 2 minutes)

                    // CRITICAL: Set access token type to JWT (not at+jwt reference token)
                    AccessTokenType = AccessTokenType.Jwt,

                    // ROTATING REFRESH TOKENS (matches production IDP)
                    RefreshTokenUsage = TokenUsage.OneTimeOnly,  // CRITICAL: Single-use tokens
                    RefreshTokenExpiration = TokenExpiration.Sliding,
                    SlidingRefreshTokenLifetime = 28800,  // 8 hours
                    AbsoluteRefreshTokenLifetime = 86400,  // 24 hours

                    // Update token on refresh (for testing rotation)
                    UpdateAccessTokenClaimsOnRefresh = true,

                    // CRITICAL: Include user claims in access token (not just ID token)
                    // OSCAR validates access token and requires "name" claim (line 866)
                    AlwaysSendClientClaims = true,
                    AlwaysIncludeUserClaimsInIdToken = true,  // Include in ID token

                    // Include standard profile claims in access token
                    // This ensures "name", "given_name", "family_name", "email" are present
                    IncludeJwtId = true,
                }
            };
        }
    }
}

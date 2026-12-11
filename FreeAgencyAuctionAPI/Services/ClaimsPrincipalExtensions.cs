using System.Security.Claims;

namespace FreeAgencyAuctionAPI.Services
{
    public static class ClaimsPrincipalExtensions
    {
        /// <summary>
        /// Auth0 user id (e.g. "google-oauth2|123", "auth0|abc") from the validated JWT.
        /// JwtBearer maps "sub" to ClaimTypes.NameIdentifier by default, so check both.
        /// Returns null when the caller is not authenticated.
        /// </summary>
        public static string GetAuth0Sub(this ClaimsPrincipal principal)
        {
            if (principal?.Identity?.IsAuthenticated != true) return null;
            var sub = principal.FindFirst("sub")?.Value
                      ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return string.IsNullOrWhiteSpace(sub) ? null : sub;
        }
    }
}

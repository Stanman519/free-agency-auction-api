using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace FreeAgencyAuctionAPI.Services
{
    public class Auth0UserInfo
    {
        [JsonPropertyName("sub")] public string Sub { get; set; }
        [JsonPropertyName("email")] public string Email { get; set; }
        [JsonPropertyName("email_verified")] public bool? EmailVerified { get; set; }
    }

    public interface IAuth0UserInfoClient
    {
        /// <summary>
        /// Calls Auth0 /userinfo with the given access token. A non-null result proves the token is
        /// live and belongs to <see cref="Auth0UserInfo.Sub"/>. Returns null if the token is invalid.
        /// </summary>
        Task<Auth0UserInfo> GetAsync(string accessToken);
    }

    public class Auth0UserInfoClient : IAuth0UserInfoClient
    {
        private readonly HttpClient _http;
        private readonly ILogger<Auth0UserInfoClient> _logger;

        public Auth0UserInfoClient(HttpClient http, ILogger<Auth0UserInfoClient> logger)
        {
            _http = http;
            _logger = logger;
        }

        public async Task<Auth0UserInfo> GetAsync(string accessToken)
        {
            if (string.IsNullOrWhiteSpace(accessToken)) return null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "userinfo");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var res = await _http.SendAsync(req);
                if (!res.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Auth0 /userinfo returned {Status}", (int)res.StatusCode);
                    return null;
                }
                var info = await res.Content.ReadFromJsonAsync<Auth0UserInfo>();
                return string.IsNullOrEmpty(info?.Sub) ? null : info;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Auth0 /userinfo call failed");
                return null;
            }
        }
    }
}

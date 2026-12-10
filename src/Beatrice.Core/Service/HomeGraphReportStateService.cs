using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Beatrice.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Beatrice.Service
{
    public interface IHomeGraphReportStateService
    {
        bool IsConfigured { get; }

        Task ReportStateAsync(
            string requestId,
            string agentUserId,
            IDictionary<string, Dictionary<string, object>> deviceStates,
            CancellationToken cancellationToken = default);
    }

    public class HomeGraphReportStateService : IHomeGraphReportStateService
    {
        private const string ReportStateEndpoint = "https://homegraph.googleapis.com/v1/devices:reportStateAndNotification";
        private const string DefaultTokenEndpoint = "https://oauth2.googleapis.com/token";
        private const string HomeGraphScope = "https://www.googleapis.com/auth/homegraph";

        private static readonly HttpClient _httpClient = new HttpClient();

        private readonly ILogger<HomeGraphReportStateService> _logger;
        private readonly string _clientEmail;
        private readonly string _privateKeyPem;
        private readonly string _tokenUri;
        private readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);

        private string _cachedAccessToken;
        private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

        public bool IsConfigured { get; }

        public HomeGraphReportStateService(
            IOptions<HomeGraphConfiguration> options,
            ILogger<HomeGraphReportStateService> logger)
        {
            _logger = logger;

            var keyPath = options?.Value?.ServiceAccountKeyPath;
            if (string.IsNullOrWhiteSpace(keyPath))
            {
                _logger.LogInformation("HomeGraph Report State is not configured (Beatrice:HomeGraph:ServiceAccountKeyPath is empty). Proactive Report State calls will be skipped.");
                IsConfigured = false;
                return;
            }

            if (!File.Exists(keyPath))
            {
                _logger.LogWarning("HomeGraph service account key file not found at '{KeyPath}'. Proactive Report State calls will be skipped.", keyPath);
                IsConfigured = false;
                return;
            }

            try
            {
                var json = File.ReadAllText(keyPath);
                using (var doc = JsonDocument.Parse(json))
                {
                    var root = doc.RootElement;
                    _clientEmail = root.TryGetProperty("client_email", out var emailProp) ? emailProp.GetString() : null;
                    _privateKeyPem = root.TryGetProperty("private_key", out var keyProp) ? keyProp.GetString() : null;
                    _tokenUri = root.TryGetProperty("token_uri", out var uriProp) && !string.IsNullOrWhiteSpace(uriProp.GetString())
                        ? uriProp.GetString()
                        : DefaultTokenEndpoint;
                }

                if (string.IsNullOrWhiteSpace(_clientEmail) || string.IsNullOrWhiteSpace(_privateKeyPem))
                {
                    _logger.LogWarning("HomeGraph service account key file '{KeyPath}' is missing client_email or private_key. Proactive Report State calls will be skipped.", keyPath);
                    IsConfigured = false;
                    return;
                }

                IsConfigured = true;
                _logger.LogInformation("HomeGraph Report State initialized for service account '{ClientEmail}'.", _clientEmail);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load HomeGraph service account key file '{KeyPath}'. Proactive Report State calls will be skipped.", keyPath);
                IsConfigured = false;
            }
        }

        public async Task ReportStateAsync(
            string requestId,
            string agentUserId,
            IDictionary<string, Dictionary<string, object>> deviceStates,
            CancellationToken cancellationToken = default)
        {
            if (!IsConfigured || deviceStates == null || deviceStates.Count == 0)
            {
                return;
            }

            try
            {
                var accessToken = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(accessToken))
                {
                    return;
                }

                var payload = new Dictionary<string, object>
                {
                    { "requestId", requestId ?? Guid.NewGuid().ToString() },
                    { "agentUserId", agentUserId },
                    {
                        "payload", new Dictionary<string, object>
                        {
                            {
                                "devices", new Dictionary<string, object>
                                {
                                    { "states", deviceStates }
                                }
                            }
                        }
                    }
                };

                var bodyJson = JsonSerializer.Serialize(payload);
                using (var request = new HttpRequestMessage(HttpMethod.Post, ReportStateEndpoint))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                    request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

                    using (var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                            _logger.LogWarning(
                                "HomeGraph Report State failed: StatusCode={StatusCode}; RequestId={RequestId}; Body={Body}",
                                (int)response.StatusCode,
                                requestId,
                                errorBody);
                        }
                        else
                        {
                            _logger.LogInformation(
                                "HomeGraph Report State succeeded: RequestId={RequestId}; DeviceCount={DeviceCount}",
                                requestId,
                                deviceStates.Count);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending HomeGraph Report State for RequestId={RequestId}", requestId);
            }
        }

        private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(_cachedAccessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _cachedAccessToken;
            }

            await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!string.IsNullOrEmpty(_cachedAccessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
                {
                    return _cachedAccessToken;
                }

                var jwt = CreateSignedJwt();
                var formContent = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"),
                    new KeyValuePair<string, string>("assertion", jwt)
                });

                using (var response = await _httpClient.PostAsync(_tokenUri, formContent, cancellationToken).ConfigureAwait(false))
                {
                    var responseJson = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        _logger.LogWarning(
                            "Failed to obtain HomeGraph OAuth2 access token: StatusCode={StatusCode}; Body={Body}",
                            (int)response.StatusCode,
                            responseJson);
                        return null;
                    }

                    using (var doc = JsonDocument.Parse(responseJson))
                    {
                        var root = doc.RootElement;
                        var token = root.TryGetProperty("access_token", out var tokenProp) ? tokenProp.GetString() : null;
                        var expiresIn = root.TryGetProperty("expires_in", out var expProp) ? expProp.GetInt32() : 3600;

                        if (string.IsNullOrEmpty(token))
                        {
                            _logger.LogWarning("HomeGraph OAuth2 token response did not contain access_token.");
                            return null;
                        }

                        _cachedAccessToken = token;
                        _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));
                        return _cachedAccessToken;
                    }
                }
            }
            finally
            {
                _tokenLock.Release();
            }
        }

        private string CreateSignedJwt()
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var headerJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                { "alg", "RS256" },
                { "typ", "JWT" }
            });
            var claimJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                { "iss", _clientEmail },
                { "scope", HomeGraphScope },
                { "aud", _tokenUri },
                { "iat", now },
                { "exp", now + 3600 }
            });

            var encodedHeader = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
            var encodedClaim = Base64UrlEncode(Encoding.UTF8.GetBytes(claimJson));
            var unsignedToken = $"{encodedHeader}.{encodedClaim}";

            using (var rsa = RSA.Create())
            {
                rsa.ImportFromPem(_privateKeyPem.AsSpan());
                var signature = rsa.SignData(
                    Encoding.UTF8.GetBytes(unsignedToken),
                    HashAlgorithmName.SHA256,
                    RSASignaturePadding.Pkcs1);
                return $"{unsignedToken}.{Base64UrlEncode(signature)}";
            }
        }

        private static string Base64UrlEncode(byte[] input)
        {
            return Convert.ToBase64String(input)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }
    }
}

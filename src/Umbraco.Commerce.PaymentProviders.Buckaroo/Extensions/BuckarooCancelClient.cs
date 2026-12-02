using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BuckarooSdk.Connection;
using Umbraco.Commerce.PaymentProviders.Buckaroo.Webhooks;

namespace Umbraco.Commerce.PaymentProviders.Buckaroo.Extensions
{
    /// <summary>
    /// Cancels a Buckaroo transaction with GET /json/Transaction/Cancel/{transactionKey}, signed with Buckaroo's
    /// HMAC authorization scheme.
    /// </summary>
    internal sealed class BuckarooCancelClient
    {
        private const string LiveHost = "checkout.buckaroo.nl";
        private const string TestHost = "testcheckout.buckaroo.nl";

        // One client for every call, so sockets are reused. Settable so the unit tests can install a guard that
        // blocks real requests.
        internal static HttpClient DefaultHttpClient { get; set; } = new() { Timeout = TimeSpan.FromSeconds(30) };

        private readonly HttpClient _httpClient;
        private readonly SignatureCalculationService _signatureService = new();

        public BuckarooCancelClient()
            : this(DefaultHttpClient)
        {
        }

        // The HTTP client is a seam so specs can answer the request without reaching Buckaroo.
        internal BuckarooCancelClient(HttpClient httpClient)
        {
            _httpClient = httpClient;
        }

        /// <summary>
        /// Returns whether Buckaroo cancelled the transaction. False means Buckaroo answered that it was not
        /// cancelled. Every other failure is thrown.
        /// </summary>
        public async Task<bool> CancelAsync(BuckarooSettingsBase settings, string transactionKey, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ValidateTransactionKey(transactionKey);

            BuckarooApiCredentials credentials = settings.GetApiCredentials();
            if (string.IsNullOrWhiteSpace(credentials.SecretKey) || string.IsNullOrWhiteSpace(credentials.WebsiteKey))
            {
                throw new BuckarooInvalidSettingsException();
            }

            // The key comes from an order property, so it is escaped as a single path segment.
            Uri uri = new($"https://{(credentials.IsLive ? LiveHost : TestHost)}/json/Transaction/Cancel/{Uri.EscapeDataString(transactionKey)}");
            string signedUri = EncodeUriForSignature(uri);

            using HttpRequestMessage request = new(HttpMethod.Get, uri);
            string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            string nonce = Guid.NewGuid().ToString("N");
            string authorization = _signatureService.CalculateSignature([], "GET", timestamp, nonce, signedUri, credentials.WebsiteKey, credentials.SecretKey);
            request.Headers.Authorization = new AuthenticationHeaderValue("hmac", authorization);

            using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            VerifyResponseSignature(response, body, signedUri, credentials.SecretKey);

            return ParseIsCanceled(body);
        }

        // The key comes from an order property, so it is checked before it is sent.
        internal static void ValidateTransactionKey(string transactionKey)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(transactionKey);
            if (transactionKey is "." or "..")
            {
                throw new ArgumentException("Transaction key is not valid.", nameof(transactionKey));
            }
        }

        // Buckaroo signs the URL-encoded, lower-case host, path and query without the scheme.
        private static string EncodeUriForSignature(Uri uri)
        {
#pragma warning disable CA1308 // Buckaroo asks for a lower-case string
            return WebUtility.UrlEncode(uri.Authority + uri.PathAndQuery).ToLowerInvariant();
#pragma warning restore CA1308
        }

        // Buckaroo signs its answers with the same scheme, so an answer that does not verify is not trusted.
        private void VerifyResponseSignature(HttpResponseMessage response, byte[] body, string signedUri, string secretKey)
        {
            if (!response.Headers.TryGetValues("Authorization", out IEnumerable<string>? values)
                || values.FirstOrDefault() is not string header
                || header.Split(':', ' ').Length < 5
                || !_signatureService.VerifySignature(body, "GET", signedUri, secretKey, header))
            {
                throw new InvalidOperationException("Buckaroo's cancel response could not be verified.");
            }
        }

        // Documented response: { "Key": "...", "IsCanceled": true|false }.
        internal static bool ParseIsCanceled(byte[] body)
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in root.EnumerateObject())
                {
                    if (string.Equals(property.Name, "IsCanceled", StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        return property.Value.GetBoolean();
                    }
                }
            }

            throw new InvalidOperationException("Buckaroo's cancel response did not say whether the transaction was cancelled.");
        }
    }
}

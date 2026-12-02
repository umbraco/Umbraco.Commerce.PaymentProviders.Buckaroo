using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BuckarooSdk.DataTypes.RequestBases;
using BuckarooSdk.DataTypes.Response;
using BuckarooSdk.Logging;
using BuckarooSdk.Transaction.Cancel;

namespace Umbraco.Commerce.PaymentProviders.Buckaroo.Extensions
{
    internal sealed class BuckarooCancelClient : IBuckarooCancelClient
    {
        private readonly Func<ConfiguredCancelTransaction, RequestResponse?> _execute;

        public BuckarooCancelClient()
            : this(request => request.Execute())
        {
        }

        // The execute step is a seam so specs can run the client without the SDK sending anything.
        internal BuckarooCancelClient(Func<ConfiguredCancelTransaction, RequestResponse?> execute)
        {
            _execute = execute;
        }

        public async Task<BuckarooCancelResult> CancelAsync(BuckarooSettingsBase settings, string transactionKey, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            cancellationToken.ThrowIfCancellationRequested();

            using RawResponseLogger logger = new();
            ConfiguredCancelTransaction request = PrepareRequest(settings, transactionKey, logger);

            // The SDK only has a blocking Execute with no cancellation token. It runs on a pool thread, and
            // WaitAsync lets the caller stop waiting when the token is cancelled. The SDK call itself is not
            // interrupted: it finishes or times out in the background and its result is dropped.
            // The SDK swallows transport and HTTP failures and returns null.
            RequestResponse? response = await Task.Run(() => _execute(request), cancellationToken)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            if (response is null)
            {
                throw new InvalidOperationException("Buckaroo did not return a usable response to the cancel request.");
            }

            return ParseOutcome(logger.RawResponse, transactionKey);
        }

        internal static ConfiguredCancelTransaction PrepareRequest(BuckarooSettingsBase settings, string transactionKey, ILogger? logger = null)
        {
            ValidateTransactionKey(transactionKey);

            return BuckarooClientHelper.GetAuthenticatedRequest(settings, logger)
                .CancelTransactionRequest()
                .CancelMultiple(new CancelTransactionBase(transactionKey));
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

        // The SDK's response type has no IsCanceled, so it is read from the raw JSON body.
        // Accepts IsCanceled at the top level, or on the matching item of a Transactions list.
        internal static BuckarooCancelResult ParseOutcome(string? rawResponse, string transactionKey)
        {
            if (string.IsNullOrWhiteSpace(rawResponse))
            {
                throw new InvalidOperationException("Buckaroo's cancel response could not be read.");
            }

            using JsonDocument document = JsonDocument.Parse(rawResponse);
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetBool(root, "IsCanceled", out bool isCanceled))
                {
                    return ToResult(isCanceled, GetStatusDetail(root));
                }

                if (TryGetProperty(root, "Transactions", out JsonElement transactions) && transactions.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in transactions.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object
                            && TryGetProperty(item, "Key", out JsonElement key)
                            && key.ValueKind == JsonValueKind.String
                            && string.Equals(key.GetString(), transactionKey, StringComparison.OrdinalIgnoreCase)
                            && TryGetBool(item, "IsCanceled", out bool itemCanceled))
                        {
                            return ToResult(itemCanceled, GetStatusDetail(item) ?? GetStatusDetail(root));
                        }
                    }
                }
            }

            throw new InvalidOperationException("Buckaroo's cancel response did not say whether the transaction was cancelled.");
        }

        private static BuckarooCancelResult ToResult(bool isCanceled, string? statusDetail)
            => new(isCanceled ? BuckarooCancelOutcome.Cancelled : BuckarooCancelOutcome.NotCancellable, statusDetail);

        // "Status": { "Code": { "Code": 490, "Description": "..." } } when Buckaroo sends one.
        private static string? GetStatusDetail(JsonElement element)
        {
            if (TryGetProperty(element, "Status", out JsonElement status) && status.ValueKind == JsonValueKind.Object
                && TryGetProperty(status, "Code", out JsonElement code) && code.ValueKind == JsonValueKind.Object)
            {
                string? number = TryGetProperty(code, "Code", out JsonElement n) && n.ValueKind == JsonValueKind.Number ? n.GetRawText() : null;
                string? description = TryGetProperty(code, "Description", out JsonElement d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                string detail = $"{number} {description}".Trim();
                return detail.Length == 0 ? null : detail;
            }

            return null;
        }

        private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        private static bool TryGetBool(JsonElement element, string name, out bool value)
        {
            value = false;
            if (TryGetProperty(element, name, out JsonElement property) && property.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                value = property.GetBoolean();
                return true;
            }

            return false;
        }

        // Keeps the raw response body, which the SDK passes to its logger but does not return.
        private sealed class RawResponseLogger : ILogger
        {
            public string? RawResponse { get; private set; }

            public void HandleRawResponse(string response) => RawResponse = response;

            public string GetRawResponse() => RawResponse ?? string.Empty;

            public void AddProcessLogging(string processLog)
            {
            }

            public void AddErrorLogging(string errorLog)
            {
            }

            public void AddWarningLogging(string warning)
            {
            }

            public string GetProcessLog() => string.Empty;

            public string GetErrorLog() => string.Empty;

            public string GetWarningLog() => string.Empty;

            public string GetFullLog() => string.Empty;

            public string GetRawRequest() => string.Empty;

            public void HandleRawRequest(string request)
            {
            }

            public void Dispose()
            {
            }
        }
    }
}

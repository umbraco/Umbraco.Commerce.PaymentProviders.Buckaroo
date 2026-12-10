using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BuckarooSdk.Connection;
using BuckarooSdk.DataTypes;
using BuckarooSdk.DataTypes.RequestBases;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.Primitives;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.Api;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.PaymentProviders;
using Umbraco.Commerce.PaymentProviders.Buckaroo.Extensions;
using Umbraco.Commerce.PaymentProviders.Buckaroo.Webhooks;
using Umbraco.Commerce.PaymentProviders.Buckaroo.Webhooks.Exceptions;

namespace Umbraco.Commerce.PaymentProviders.Buckaroo
{
    [PaymentProvider("buckaroo-onetime-payment")]
    public class BuckarooOneTimePaymentProvider : BuckarooPaymentProviderBase<BuckarooOneTimePaymentProvider, BuckarooOneTimeSettings>
    {
        private readonly IHttpContextAccessor _httpContextAccessor;

        public BuckarooOneTimePaymentProvider(
            UmbracoCommerceContext ctx,
            ILogger<BuckarooOneTimePaymentProvider> logger,
            IHttpContextAccessor httpContextAccessor)
            : base(ctx, logger)
        {
            _httpContextAccessor = httpContextAccessor;
            StartTransactionAsync = CreateTransactionAsync;
        }

        public override bool CanFetchPaymentStatus => true;
        public override bool CanCapturePayments => false;
        public override bool CanCancelPayments => true;
        public override bool CanRefundPayments => false;

        // Don't finalize at continue as we will finalize async via webhook
        public override bool FinalizeAtContinueUrl => false;

        public override IEnumerable<TransactionMetaDataDefinition> TransactionMetaDataDefinitions =>
        [
            new("buckarooSessionId"),
            new("buckarooCustomerId"),
            new("buckarooPaymentIntentId"),
            new("buckarooSubscriptionId"),
            new("buckarooChargeId"),
            new("buckarooCardCountry"),
            new(PaymentMethodMetaDataKey),
            new(TransactionKeyMetaDataKey),
        ];

        internal const string PaymentMethodMetaDataKey = "buckarooPaymentMethod";

        // The key Buckaroo returns when the payment is started. Core stores it server-side on the order.
        internal const string TransactionKeyMetaDataKey = "buckarooTransactionKey";

        // Seams for specs, so they can run without reaching Buckaroo.
        internal BuckarooCancelClient CancelClient { get; set; } = new();

        internal Func<PaymentProviderContext<BuckarooOneTimeSettings>, Task<BuckarooSdk.DataTypes.Response.RequestResponse>> StartTransactionAsync { get; set; }

        public override async Task<PaymentFormResult> GenerateFormAsync(PaymentProviderContext<BuckarooOneTimeSettings> context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);

            // A transaction left over from an earlier attempt would otherwise stay payable. Failing to close it
            // must not stop the new payment, but a cancelled caller is not a failure to swallow.
            try
            {
                await CloseStoredTransactionAsync(context, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The detail carries the stored key, so it goes to Debug as plain arguments.
                Logger.Warn("Buckaroo - failed to close the previous transaction for order {OrderNumber} before creating a new one", context.Order.OrderNumber);
                Logger.Debug("Buckaroo - transaction {TransactionKey} for order {OrderNumber} could not be closed: {Error}", context.Order.Properties[TransactionKeyMetaDataKey]?.Value ?? string.Empty, context.Order.OrderNumber, ex);
            }

            BuckarooSdk.DataTypes.Response.RequestResponse response = await StartTransactionAsync(context).ConfigureAwait(false);

            return CreateFormResult(response);
        }

        private async Task<BuckarooSdk.DataTypes.Response.RequestResponse> CreateTransactionAsync(PaymentProviderContext<BuckarooOneTimeSettings> context)
        {
            OrderReadOnly order = context.Order;
            CurrencyReadOnly currency = await Context.Services.CurrencyService.GetCurrencyAsync(order.CurrencyId);
            string currencyCode = currency.Code.ToUpperInvariant();
            var data = new TransactionBase
            {
                AmountDebit = order.TransactionAmount.Value,
                Currency = currencyCode,
                Description = order.OrderNumber,
                Invoice = order.OrderNumber,
                Order = order.OrderNumber,
                ReturnUrl = context.Urls.ContinueUrl,
                ReturnUrlCancel = context.Urls.CancelUrl,
                ReturnUrlError = context.Urls.ErrorUrl,
                ReturnUrlReject = context.Urls.CancelUrl,
                StartRecurrent = false,
                ClientIp = new IpAddress
                {
                    // TODO: need to test on a remote server. IP on localhost always be "::1"
                    Address = _httpContextAccessor.HttpContext.Connection.RemoteIpAddress.ToString(),
                    Type = InternetProtocolVersion.IPv4, // TODO: How about IPv6?
                },
                ClientUserAgent = _httpContextAccessor.HttpContext.Request.Headers["User-Agent"],
                ContinueOnIncomplete = ContinueOnIncomplete.RedirectToHTML,
                PushUrl = context.Urls.CallbackUrl,
            };

            return await BuckarooClientHelper
                .GetAuthenticatedRequest(context.Settings)
                .TransactionRequest()
                .SetBasicFields(data)
                .NoServiceSelected()
                .Pay()
                .ExecuteAsync()
                .ConfigureAwait(false);
        }

        internal static PaymentFormResult CreateFormResult(BuckarooSdk.DataTypes.Response.RequestResponse response)
        {
            Dictionary<string, string> metaData = [];
            if (!string.IsNullOrWhiteSpace(response.Key))
            {
                metaData.Add(TransactionKeyMetaDataKey, response.Key);
            }

            return new PaymentFormResult
            {
                Form = new PaymentForm(response.RequiredAction.RedirectURL),
                MetaData = metaData,
            };
        }

        public override async Task CloseOpenPaymentAsync(PaymentProviderContext<BuckarooOneTimeSettings> context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);

            // Failures are not caught here: the caller decides what to do with them.
            await CloseStoredTransactionAsync(context, cancellationToken).ConfigureAwait(false);
        }

        // Cancels the transaction stored on the order, if any. Buckaroo answering that it was not cancelled
        // means there is nothing to close. Every other failure is thrown.
        private async Task CloseStoredTransactionAsync(PaymentProviderContext<BuckarooOneTimeSettings> context, CancellationToken cancellationToken)
        {
            string? transactionKey = context.Order.Properties[TransactionKeyMetaDataKey]?.Value;
            if (string.IsNullOrWhiteSpace(transactionKey))
            {
                Logger.Debug("Buckaroo order {OrderNumber} has no transaction to close", context.Order.OrderNumber);
                return;
            }

            Logger.Debug("Buckaroo - closing transaction {TransactionKey} for order {OrderNumber}", transactionKey, context.Order.OrderNumber);

            bool cancelled = await CancelClient.CancelAsync(context.Settings, transactionKey, cancellationToken).ConfigureAwait(false);
            if (!cancelled)
            {
                Logger.Info("Buckaroo reported the transaction for order {OrderNumber} as not cancelled, so there was nothing to close", context.Order.OrderNumber);
            }
        }

        public override async Task<CallbackResult> ProcessCallbackAsync(PaymentProviderContext<BuckarooOneTimeSettings> context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);

            try
            {
                BuckarooWebhookTransaction buckarooEvent = await ParseWebhookDataAsync(context, cancellationToken).ConfigureAwait(false);
                Dictionary<string, string> metaData = CreatePaymentMethodMetaData(buckarooEvent.ServiceCode);
                if (!buckarooEvent.IsSuccess)
                {
                    return CallbackResult.Ok(
                        new TransactionInfo
                        {
                            TransactionId = buckarooEvent.Key,
                            PaymentStatus = buckarooEvent.Status.Code.Code.ToPaymentStatus(),
                        },
                        metaData);
                }

                TransactionInfo transactionInfo = new()
                {
                    TransactionId = buckarooEvent.Key,
                    PaymentStatus = buckarooEvent.Status.Code.Code.ToPaymentStatus(),
                    AmountAuthorized = buckarooEvent.AmountDebit ?? buckarooEvent.AmountCredit ?? 0,
                };

                return CallbackResult.Ok(transactionInfo, metaData);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Buckaroo - ProcessCallbackAsync. OrderNumber: {OrderNumber}, CartNumber: {CartNumber}", context.Order.OrderNumber, context.Order.CartNumber);
            }

            return CallbackResult.BadRequest();
        }

        internal static Dictionary<string, string> CreatePaymentMethodMetaData(string? serviceCode)
        {
            Dictionary<string, string> metaData = [];
            if (!string.IsNullOrWhiteSpace(serviceCode))
            {
                metaData.Add(PaymentMethodMetaDataKey, serviceCode);
            }

            return metaData;
        }

        private async Task<BuckarooWebhookTransaction> ParseWebhookDataAsync(PaymentProviderContext<BuckarooOneTimeSettings> context, CancellationToken cancellationToken)
        {
            Logger.Info("Begin parsing buckaroo callback data.");

            HttpRequest request = context.HttpContext.Request;
            request.Headers.TryGetValue("Authorization", out StringValues header);
            string?[] authorizationHeaders = header.ToArray();
            if (authorizationHeaders == null || string.IsNullOrEmpty(authorizationHeaders.FirstOrDefault()))
            {
                throw new BuckarooWebhookInvalidAuthorizationHeaderException(context.Order.OrderNumber, context.Order.CartNumber, request.GetDisplayUrl());
            }

            if (request.Body == null)
            {
                throw new BuckarooWebhookEmptyBodyException(context.Order.OrderNumber, context.Order.CartNumber, request.GetDisplayUrl());
            }

            string encodedUri = BuckarooWebhookHelper.GetEncodedWebhookUri(context.Settings.WebhookHostnameOverwrite, request.Host.Host, request.GetEncodedPathAndQuery());

            byte[] requestBody = await request.Body.ToByteArrayAsync(cancellationToken).ConfigureAwait(false);
            BuckarooApiCredentials apiCredentials = context.Settings.GetApiCredentials();

            SignatureCalculationService signatureService = new();
            bool signatureVerified = signatureService.VerifySignature(requestBody, request.Method.ToUpperInvariant(), encodedUri, apiCredentials.SecretKey, authorizationHeaders.First());
            if (!signatureVerified)
            {
                throw new BuckarooWebhookInvalidSignatureException(context.Order.OrderNumber, context.Order.CartNumber, encodedUri);
            }

            return BuckarooWebhookHelper.ParseDataFromBytes(requestBody);
        }

        public override Task<ApiResult> FetchPaymentStatusAsync(PaymentProviderContext<BuckarooOneTimeSettings> context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);
            try
            {
                BuckarooOneTimeSettings settings = context.Settings;
                OrderReadOnly order = context.Order;
                BuckarooSdk.DataTypes.Response.StatusRequest.TransactionStatus status = BuckarooClientHelper
                    .GetAuthenticatedRequest(context.Settings)
                    .TransactionStatusRequest()
                    .Status(order.TransactionInfo.TransactionId)
                    .GetSingleStatus();

                return Task.FromResult(new ApiResult
                {
                    TransactionInfo = new TransactionInfoUpdate
                    {
                        TransactionId = order.TransactionInfo.TransactionId,
                        PaymentStatus = status.Status.Code.Code.ToPaymentStatus(),
                    },
                    MetaData = CreatePaymentMethodMetaData(status.ServiceCode),
                });
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Buckaroo - FetchPaymentStatus");
            }

            return Task.FromResult(ApiResult.Empty);
        }

        public override Task<ApiResult> CancelPaymentAsync(PaymentProviderContext<BuckarooOneTimeSettings> context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);

            try
            {
                OrderReadOnly order = context.Order;
                if (order.TransactionInfo.PaymentStatus == PaymentStatus.Authorized) // This condition is always false?
                {
                    BuckarooSdk.DataTypes.Response.RequestResponse response = BuckarooClientHelper.GetAuthenticatedRequest(context.Settings)
                        .CancelTransactionRequest()
                        .CancelMultiple(new CancelTransactionBase(order.TransactionInfo.TransactionId))
                        .Execute();

                    return Task.FromResult(new ApiResult
                    {
                        TransactionInfo = new TransactionInfoUpdate
                        {
                            TransactionId = response.PaymentKey,
                            PaymentStatus = PaymentStatus.Cancelled,
                        },
                    });
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Buckaroo - CancelPayment");
            }

            return Task.FromResult(ApiResult.Empty);
        }
    }
}

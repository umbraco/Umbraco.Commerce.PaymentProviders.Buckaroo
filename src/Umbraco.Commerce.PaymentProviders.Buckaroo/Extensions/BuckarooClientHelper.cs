using System.Globalization;
using BuckarooSdk;
using BuckarooSdk.Base;
using BuckarooSdk.Logging;
using Umbraco.Commerce.PaymentProviders.Buckaroo.Webhooks;

namespace Umbraco.Commerce.PaymentProviders.Buckaroo.Extensions
{
    internal class BuckarooClientHelper
    {
        /// <summary>
        /// Get a new instance of <see cref="AuthenticatedRequest"/> each time it is called.
        /// </summary>
        /// <param name="settings"></param>
        /// <param name="logger">An SDK logger to receive the request and response logging. Defaults to the SDK's own.</param>
        /// <exception cref="BuckarooInvalidSettingsException"></exception>
        /// <returns></returns>
        public static AuthenticatedRequest GetAuthenticatedRequest(BuckarooSettingsBase settings, ILogger? logger = null)
        {
            BuckarooApiCredentials credentials = settings.GetApiCredentials();
            if (string.IsNullOrWhiteSpace(credentials.SecretKey) || string.IsNullOrWhiteSpace(credentials.WebsiteKey))
            {
                throw new BuckarooInvalidSettingsException();
            }

            return (logger is null ? new SdkClient() : new SdkClient(() => logger))
                .CreateRequest()
                .Authenticate(credentials.WebsiteKey, credentials.SecretKey, credentials.IsLive, CultureInfo.CurrentCulture);
        }
    }
}

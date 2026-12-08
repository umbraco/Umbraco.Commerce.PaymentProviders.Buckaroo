using System.Net.Http;
using Umbraco.Commerce.PaymentProviders.Buckaroo.Extensions;

namespace Umbraco.Commerce.PaymentProviders.Buckaroo.UnitTests
{
    // Makes sure no spec in this project can reach a real host: the cancel client's default HTTP client is
    // replaced by one whose handler never forwards a request. Specs that need an answer build the client
    // with their own fake handler.
    internal static class NoNetworkGuard
    {
#pragma warning disable CA2255 // ModuleInitializer is the only way to install the guard before any spec runs
        [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
        internal static void Install() => BuckarooCancelClient.DefaultHttpClient = new HttpClient(new Handler());

        private sealed class Handler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new InvalidOperationException($"A spec tried to call {request.RequestUri} without a fake handler");
        }
    }
}

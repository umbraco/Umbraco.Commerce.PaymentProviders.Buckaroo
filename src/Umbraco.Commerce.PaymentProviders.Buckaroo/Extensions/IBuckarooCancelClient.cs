using System.Threading;
using System.Threading.Tasks;

namespace Umbraco.Commerce.PaymentProviders.Buckaroo.Extensions
{
    internal interface IBuckarooCancelClient
    {
        /// <summary>
        /// Cancels a Buckaroo transaction. Returns <see cref="BuckarooCancelOutcome.NotCancellable"/> when Buckaroo
        /// answers that it was not cancelled. Any other failure is thrown.
        /// </summary>
        Task<BuckarooCancelResult> CancelAsync(BuckarooSettingsBase settings, string transactionKey, CancellationToken cancellationToken);
    }
}

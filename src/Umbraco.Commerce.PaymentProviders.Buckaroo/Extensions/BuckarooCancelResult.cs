namespace Umbraco.Commerce.PaymentProviders.Buckaroo.Extensions
{
    /// <summary>
    /// The answer to a cancel request. <paramref name="StatusDetail"/> is Buckaroo's status code and
    /// description when the response carried one, for logging.
    /// </summary>
    internal readonly record struct BuckarooCancelResult(BuckarooCancelOutcome Outcome, string? StatusDetail = null);
}
